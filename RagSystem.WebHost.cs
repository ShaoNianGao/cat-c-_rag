#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Bridge;

namespace RagSystem.Web
{
    #region 1. 调用结果与透传结果

    /// <summary>
    /// 一次 action 调用的结果。
    /// 功能描述：把 cat_rag 的 { type, action, request_id, message, data } 响应解析成 Web 服务可直接使用的结构；
    /// Web 服务只依赖这一个类型，因此进程内直连与远程 HTTP 两种后端可以共用同一套路由代码。
    /// </summary>
    public sealed class RagWebCallResult
    {
        /// <summary>消息类型：response / error / progress。</summary>
        public string Type { get; init; } = "error";

        /// <summary>对应的 action。</summary>
        public string Action { get; init; } = "";

        /// <summary>消息文本。</summary>
        public string Message { get; init; } = "";

        /// <summary>业务数据；可能为 null。</summary>
        public JsonNode? Data { get; init; }

        /// <summary>原始响应 JSON。</summary>
        public string Raw { get; init; } = "";

        /// <summary>是否成功（type=response）。</summary>
        public bool Ok => string.Equals(Type, "response", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 解析响应 JSON。
        /// 功能描述：无法解析时返回 type=error 的结果，原始文本保留在 Raw 中；data 节点做深拷贝，避免挂到别的对象上时冲突。
        /// </summary>
        /// <param name="raw">响应 JSON。</param>
        /// <param name="action">请求的 action（解析失败时用于回填）。</param>
        /// <returns>调用结果。</returns>
        public static RagWebCallResult Parse(string raw, string action)
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonObject obj)
                {
                    return new RagWebCallResult
                    {
                        Type = obj["type"]?.GetValue<string>() ?? "error",
                        Action = obj["action"]?.GetValue<string>() ?? action,
                        Message = obj["message"]?.GetValue<string>() ?? "",
                        Data = obj["data"]?.DeepClone(),
                        Raw = raw,
                    };
                }
            }
            catch (Exception)
            {
                // 落到下面的错误结果
            }

            return new RagWebCallResult
            {
                Type = "error",
                Action = action,
                Message = $"RAG 响应不是合法 JSON：{raw[..Math.Min(200, raw.Length)]}",
                Data = null,
                Raw = raw,
            };
        }

        /// <summary>
        /// 构造一个错误结果。
        /// 功能描述：调用后端抛异常时使用，保证 Web 层永远拿到结构化结果。
        /// </summary>
        /// <param name="action">请求的 action。</param>
        /// <param name="message">错误描述。</param>
        /// <returns>错误结果。</returns>
        public static RagWebCallResult Error(string action, string message) => new()
        {
            Type = "error",
            Action = action,
            Message = message,
            Data = null,
            Raw = string.Empty,
        };
    }

    /// <summary>
    /// 远程透传响应。
    /// 功能描述：远程模式下把图片、导出、整库 ZIP、文档等请求原样转发给远程 RAG 库，这里保存转发回来的响应。
    /// </summary>
    public sealed class RagWebProxyResult
    {
        /// <summary>HTTP 状态码。</summary>
        public int Status { get; init; }

        /// <summary>内容类型。</summary>
        public string ContentType { get; init; } = "application/octet-stream";

        /// <summary>响应体字节。</summary>
        public byte[] Body { get; init; } = Array.Empty<byte>();

        /// <summary>附件文件名；为空表示普通响应。</summary>
        public string? FileName { get; init; }
    }

    #endregion

    #region 2. Web 服务后端接口

    /// <summary>
    /// RAG Web 服务的后端接口。
    /// 功能描述：Web 服务负责 HTTP 协议层（监听、路由、来源校验、读写响应），真正的 RAG 调用交给后端：
    /// 进程内直连（<see cref="LocalRagWebBackend"/>）或宿主自己的客户端（可转发到远程 RAG 库）。
    /// 这样同一份 Web 服务代码既能给独立程序用，也能给 Dream EDA 用，不会出现两份实现。
    /// </summary>
    public interface IRagWebBackend
    {
        /// <summary>服务名（写入 /api/status 的 server 字段）。</summary>
        string ServerName { get; }

        /// <summary>服务版本号（写入 /api/status 的 version 字段）。</summary>
        string Version { get; }

        /// <summary>MCP 端点；没有 MCP 服务时为 null。</summary>
        string? McpEndpoint { get; }

        /// <summary>后端是否正在运行（写入 /api/status 的 rag.running）。</summary>
        bool IsRunning { get; }

        /// <summary>调用方式：local 或 remote。</summary>
        string Mode { get; }

        /// <summary>调用方式的中文描述。</summary>
        string Description { get; }

        /// <summary>是否为远程模式（远程模式下二进制/文件类接口直接透传给远程 RAG 库）。</summary>
        bool IsRemote { get; }

        /// <summary>本地 RAG 库是否已初始化（决定日志与数据目录是否展示）。</summary>
        bool LocalInitialized { get; }

        /// <summary>RAG 数据根目录；未初始化时为 null。</summary>
        string? DataRoot { get; }

        /// <summary>默认知识库 ID。</summary>
        string? DefaultKnowledgeBase { get; }

        /// <summary>RAG 内部日志文件路径。</summary>
        string? LogFile { get; }

        /// <summary>
        /// 以 JSON 文本调用一个 action。
        /// 功能描述：请求与响应都是 { action, request_id, data } / { type, action, request_id, message, data }。
        /// </summary>
        /// <param name="requestJson">请求 JSON。</param>
        /// <param name="origin">调用来源描述（写日志用）。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>响应 JSON。</returns>
        Task<string> InvokeJsonAsync(string requestJson, string origin, CancellationToken ct);

        /// <summary>
        /// 把一个 GET 请求透传给远程 RAG 库。
        /// 功能描述：仅远程模式调用；本地后端实现为抛异常即可。
        /// </summary>
        /// <param name="pathAndQuery">相对路径（含查询串）。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>透传响应。</returns>
        Task<RagWebProxyResult> ProxyGetAsync(string pathAndQuery, CancellationToken ct);

        /// <summary>
        /// 把一个二进制 POST 请求透传给远程 RAG 库。
        /// 功能描述：仅远程模式调用（上传 ZIP 覆盖知识库）；本地后端实现为抛异常即可。
        /// </summary>
        /// <param name="pathAndQuery">相对路径（含查询串）。</param>
        /// <param name="body">请求体字节。</param>
        /// <param name="contentType">请求内容类型。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>透传响应。</returns>
        Task<RagWebProxyResult> ProxyPostBytesAsync(string pathAndQuery, byte[] body, string contentType, CancellationToken ct);

        /// <summary>
        /// 以 action + 参数对象调用。
        /// 功能描述：默认实现——组装请求 JSON、调用 <see cref="InvokeJsonAsync"/> 并解析响应；
        /// 任何异常都转成 type=error 的结果而不是抛出。后端一般不需要重写。
        /// </summary>
        /// <param name="action">action 名称。</param>
        /// <param name="data">参数对象；可为空。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>调用结果。</returns>
        async Task<RagWebCallResult> CallAsync(string action, JsonObject? data, CancellationToken ct)
        {
            var request = new JsonObject
            {
                ["action"] = action,
                ["request_id"] = Guid.NewGuid().ToString("N")[..12],
                ["data"] = data ?? new JsonObject(),
            };

            string raw;
            try
            {
                raw = await InvokeJsonAsync(request.ToJsonString(), "in-process", ct);
            }
            catch (Exception ex)
            {
                return RagWebCallResult.Error(action, $"RAG 调用失败：{ex.Message}");
            }

            return RagWebCallResult.Parse(raw, action);
        }
    }

    #endregion

    #region 3. 进程内直连后端

    /// <summary>
    /// 进程内直连的 Web 后端。
    /// 功能描述：独立程序与测试使用——所有 action 都交给 <see cref="RagBridge"/> 在本进程内执行，不经过任何网络。
    /// </summary>
    public sealed class LocalRagWebBackend : IRagWebBackend
    {
        /// <summary>
        /// 构造本地后端。
        /// 功能描述：只保存展示用的元信息；真正的 RAG 状态从 <see cref="RagBridge"/> 读取。
        /// </summary>
        /// <param name="serverName">服务名。</param>
        /// <param name="version">服务版本号。</param>
        /// <param name="defaultKnowledgeBase">默认知识库 ID。</param>
        /// <param name="logFile">RAG 内部日志文件路径。</param>
        /// <param name="mcpEndpoint">MCP 端点；独立程序没有 MCP 时传 null。</param>
        public LocalRagWebBackend(
            string serverName = "cat-rag",
            string version = "1.1.1",
            string? defaultKnowledgeBase = null,
            string? logFile = null,
            string? mcpEndpoint = null)
        {
            ServerName = serverName;
            Version = version;
            DefaultKnowledgeBase = defaultKnowledgeBase;
            LogFile = logFile;
            McpEndpoint = mcpEndpoint;
        }

        /// <summary>服务名。</summary>
        public string ServerName { get; }

        /// <summary>服务版本号。</summary>
        public string Version { get; }

        /// <summary>MCP 端点；独立程序恒为 null。</summary>
        public string? McpEndpoint { get; }

        /// <summary>后端是否正在运行（等价于 RAG 库是否已初始化）。</summary>
        public bool IsRunning => RagBridge.IsInitialized;

        /// <summary>调用方式：local。</summary>
        public string Mode => "local";

        /// <summary>调用方式的中文描述。</summary>
        public string Description => "进程内直连（local）";

        /// <summary>本地后端恒为非远程。</summary>
        public bool IsRemote => false;

        /// <summary>本地 RAG 库是否已初始化。</summary>
        public bool LocalInitialized => RagBridge.IsInitialized;

        /// <summary>RAG 数据根目录；未初始化时为 null。</summary>
        public string? DataRoot => RagBridge.IsInitialized ? RagBridge.DataRoot : null;

        /// <summary>默认知识库 ID。</summary>
        public string? DefaultKnowledgeBase { get; }

        /// <summary>RAG 内部日志文件路径。</summary>
        public string? LogFile { get; }

        /// <summary>
        /// 以 JSON 文本调用一个 action。
        /// 功能描述：直接转发给 <see cref="RagBridge.InvokeJsonAsync"/>。
        /// </summary>
        /// <param name="requestJson">请求 JSON。</param>
        /// <param name="origin">调用来源描述。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>响应 JSON。</returns>
        public Task<string> InvokeJsonAsync(string requestJson, string origin, CancellationToken ct)
            => RagBridge.InvokeJsonAsync(requestJson, origin, ct);

        /// <summary>
        /// 透传 GET（本地后端不支持）。
        /// 功能描述：本地后端不会走远程透传，调用即抛异常。
        /// </summary>
        /// <param name="pathAndQuery">相对路径（含查询串）。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>不会返回。</returns>
        /// <exception cref="NotSupportedException">始终抛出。</exception>
        public Task<RagWebProxyResult> ProxyGetAsync(string pathAndQuery, CancellationToken ct)
            => throw new NotSupportedException("本地后端不支持远程透传");

        /// <summary>
        /// 透传二进制 POST（本地后端不支持）。
        /// 功能描述：本地后端不会走远程透传，调用即抛异常。
        /// </summary>
        /// <param name="pathAndQuery">相对路径（含查询串）。</param>
        /// <param name="body">请求体字节。</param>
        /// <param name="contentType">请求内容类型。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>不会返回。</returns>
        /// <exception cref="NotSupportedException">始终抛出。</exception>
        public Task<RagWebProxyResult> ProxyPostBytesAsync(string pathAndQuery, byte[] body, string contentType, CancellationToken ct)
            => throw new NotSupportedException("本地后端不支持远程透传");
    }

    #endregion

    #region 4. Web 服务

    /// <summary>
    /// RAG Web 服务。
    /// 功能描述：cat_rag 自带的 HTTP 服务，独立程序与 Dream EDA 共用同一份实现，承担三件事：
    /// 1) 提供 AKARI 风格的 RAG 管理页面（内嵌在 cat_rag 程序集中的 webui.html，无密码登录）；
    /// 2) 提供与 cat_rag 原接口一致的 JSON 调用入口 POST /api/rag；
    /// 3) 提供图片读取、知识库导出/导入、文档、日志等辅助接口。
    /// 安全约束：默认只监听本机回环地址；带 Origin 头的请求只允许来自本机，避免网页跨站驱动本地 RAG。
    /// </summary>
    public sealed class RagWebServer : IDisposable
    {
        /// <summary>端口被占用时最多顺延的次数。</summary>
        private const int MaxPortAttempts = 20;

        /// <summary>请求体最大字节数（图片以 base64 放在 JSON 里，需要留足余量）。</summary>
        private const long MaxRequestBytes = 96L * 1024 * 1024;

        /// <summary>页面字节缓存。</summary>
        private static byte[]? _pageBytes;

        /// <summary>RAG 调用后端。</summary>
        private readonly IRagWebBackend _backend;

        /// <summary>监听地址。</summary>
        private readonly string _host;

        /// <summary>起始端口。</summary>
        private readonly int _startPort;

        /// <summary>HTTP 监听器。</summary>
        private HttpListener? _listener;

        /// <summary>
        /// 构造 Web 服务。
        /// 功能描述：保存后端、监听配置与文档目录；真正绑定端口在 <see cref="Start"/> 中完成。
        /// </summary>
        /// <param name="backend">RAG 调用后端。</param>
        /// <param name="host">监听地址。</param>
        /// <param name="port">起始监听端口。</param>
        /// <param name="docsDirectory">文档目录（页面“文档”视图读取其中的 *.md）。</param>
        public RagWebServer(IRagWebBackend backend, string host, int port, string docsDirectory)
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
            _host = host;
            _startPort = port;
            DocsDirectory = docsDirectory;
        }

        /// <summary>文档目录。</summary>
        public string DocsDirectory { get; }

        /// <summary>实际绑定的端口。</summary>
        public int Port { get; private set; }

        /// <summary>Web 页面地址。</summary>
        public string Url => $"http://{_host}:{Port}/";

        /// <summary>RAG JSON 接口地址（远程 RAG 库接入地址）。</summary>
        public string ApiUrl => $"{Url}api/rag";

        /// <summary>
        /// 绑定端口并启动监听。
        /// 功能描述：从起始端口开始尝试绑定，被占用则顺延；全部失败时抛出异常。
        /// </summary>
        /// <exception cref="InvalidOperationException">所有候选端口都无法绑定时抛出。</exception>
        public void Start()
        {
            for (var attempt = 0; attempt < MaxPortAttempts; attempt++)
            {
                var candidate = _startPort + attempt;
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://{_host}:{candidate}/");

                try
                {
                    listener.Start();
                    _listener = listener;
                    Port = candidate;
                    return;
                }
                catch (HttpListenerException)
                {
                    listener.Close();
                }
            }

            throw new InvalidOperationException(
                $"无法绑定端口 {_startPort}-{_startPort + MaxPortAttempts - 1}（{_host}）。"
                + "若要监听非本机地址，需要以管理员身份运行或先注册 URL 保留。");
        }

        /// <summary>
        /// 运行请求接收循环。
        /// 功能描述：持续接收 HTTP 请求并交给后台任务处理，直到取消或监听器关闭。
        /// </summary>
        /// <param name="ct">取消令牌。</param>
        /// <returns>循环结束后的任务。</returns>
        public async Task RunAsync(CancellationToken ct)
        {
            var listener = _listener ?? throw new InvalidOperationException("请先调用 Start()");

            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => HandleAsync(context, ct), CancellationToken.None);
            }
        }

        /// <summary>
        /// 处理一个 HTTP 请求。
        /// 功能描述：完成来源校验、路由、请求体读取、调用 RAG 后端与响应写回；任何异常都转成 JSON 错误响应。
        /// </summary>
        /// <param name="context">HTTP 上下文。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>处理完成后的任务。</returns>
        private async Task HandleAsync(HttpListenerContext context, CancellationToken ct)
        {
            var response = context.Response;
            try
            {
                var path = context.Request.Url?.AbsolutePath ?? "/";
                var query = context.Request.Url?.Query ?? "";
                var method = context.Request.HttpMethod;

                if (method == "OPTIONS")
                {
                    response.StatusCode = 204;
                    return;
                }

                if (!IsAllowedOrigin(context.Request))
                {
                    await WriteJsonAsync(response, 403, new JsonObject { ["error"] = "拒绝跨站请求：仅允许本机 Origin" });
                    return;
                }

                if (method == "GET")
                {
                    await HandleGetAsync(context, path, query, ct);
                    return;
                }

                if (method == "POST")
                {
                    await HandlePostAsync(context, path, query, ct);
                    return;
                }

                await WriteJsonAsync(response, 405, new JsonObject { ["error"] = "仅支持 GET 与 POST" });
            }
            catch (Exception ex)
            {
                RagLog.WriteLine($"[RagWeb] 请求处理异常：{ex}");
                try
                {
                    await WriteJsonAsync(response, 500, new JsonObject { ["error"] = $"内部错误：{ex.Message}" });
                }
                catch (Exception)
                {
                    // 响应已发出或连接已断开，忽略
                }
            }
            finally
            {
                try
                {
                    response.Close();
                }
                catch (Exception)
                {
                    // 连接已关闭，忽略
                }
            }
        }

        /// <summary>
        /// 处理 GET 请求。
        /// 功能描述：页面、状态、配置、知识库列表、文档、日志、图片、知识库导出等只读接口。
        /// </summary>
        /// <param name="context">HTTP 上下文。</param>
        /// <param name="path">请求路径。</param>
        /// <param name="query">查询串（含问号）。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>处理完成后的任务。</returns>
        private async Task HandleGetAsync(HttpListenerContext context, string path, string query, CancellationToken ct)
        {
            var response = context.Response;
            var remote = _backend.IsRemote;

            switch (path)
            {
                case "/":
                case "/index.html":
                case "/webui.html":
                    await WriteBytesAsync(response, 200, "text/html; charset=utf-8", GetPageBytes());
                    return;

                case "/favicon.ico":
                    response.StatusCode = 204;
                    return;

                case "/api/status":
                    await WriteJsonAsync(response, 200, BuildStatus());
                    return;

                case "/api/config":
                {
                    var config = await _backend.CallAsync("get_config", null, ct);
                    var descriptions = await _backend.CallAsync("get_env_descriptions", null, ct);
                    if (!config.Ok)
                    {
                        await WriteJsonAsync(response, 502, new JsonObject { ["error"] = config.Message });
                        return;
                    }

                    await WriteJsonAsync(response, 200, new JsonObject
                    {
                        ["config"] = config.Data,
                        ["env_descriptions"] = descriptions.Data?["env_descriptions"]?.DeepClone(),
                    });
                    return;
                }

                case "/api/kb/list":
                {
                    var list = await _backend.CallAsync("kb_list", null, ct);
                    if (!list.Ok)
                    {
                        await WriteJsonAsync(response, 502, new JsonObject { ["error"] = list.Message });
                        return;
                    }

                    await WriteJsonAsync(response, 200, list.Data ?? new JsonObject());
                    return;
                }

                case "/api/docs":
                {
                    if (remote)
                    {
                        await ProxyGetAsync(response, path + query, ct);
                        return;
                    }

                    var name = GetQueryValue(query, "name");
                    var result = RagHttpApi.GetDocs(DocsDirectory, name);
                    await WriteBytesAsync(response, result.Status, result.ContentType, result.Body);
                    return;
                }

                case "/api/logs":
                {
                    var lines = new JsonArray();
                    if (_backend.LocalInitialized)
                    {
                        foreach (var line in RagLog.Recent(200))
                        {
                            lines.Add(line);
                        }
                    }

                    await WriteJsonAsync(response, 200, new JsonObject
                    {
                        ["lines"] = lines,
                        ["remote"] = remote,
                    });
                    return;
                }

                case "/api/rag/image":
                {
                    if (remote)
                    {
                        await ProxyGetAsync(response, path + query, ct);
                        return;
                    }

                    var kbId = GetQueryValue(query, "kb_id") ?? "default";
                    var entryId = GetQueryValue(query, "entry_id") ?? "";
                    var bytes = RagHttpApi.GetImageBytes(kbId, entryId, out var mime);
                    if (bytes is null)
                    {
                        await WriteJsonAsync(response, 404, new JsonObject { ["error"] = "图片不存在或已删除" });
                        return;
                    }

                    response.Headers["Cache-Control"] = "max-age=3600";
                    await WriteBytesAsync(response, 200, mime, bytes);
                    return;
                }

                default:
                {
                    if (path.StartsWith("/api/kb/", StringComparison.OrdinalIgnoreCase)
                        && (path.EndsWith("/export_text", StringComparison.OrdinalIgnoreCase)
                            || path.EndsWith("/zip", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (remote)
                        {
                            await ProxyGetAsync(response, path + query, ct);
                            return;
                        }

                        var kbId = Uri.UnescapeDataString(path["/api/kb/".Length..path.LastIndexOf('/')]);
                        var result = path.EndsWith("/zip", StringComparison.OrdinalIgnoreCase)
                            ? RagHttpApi.ExportKbZip(kbId)
                            : RagHttpApi.ExportKbText(kbId);

                        if (result.FileName is not null)
                        {
                            response.Headers["Content-Disposition"] = $"attachment; filename=\"{result.FileName}\"";
                        }

                        await WriteBytesAsync(response, result.Status, result.ContentType, result.Body);
                        return;
                    }

                    await WriteJsonAsync(response, 404, new JsonObject { ["error"] = "未找到该路径" });
                    return;
                }
            }
        }

        /// <summary>
        /// 处理 POST 请求。
        /// 功能描述：RAG JSON 调用入口、配置更新、日志清空、知识库 ZIP 覆盖。
        /// </summary>
        /// <param name="context">HTTP 上下文。</param>
        /// <param name="path">请求路径。</param>
        /// <param name="query">查询串（含问号）。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>处理完成后的任务。</returns>
        private async Task HandlePostAsync(HttpListenerContext context, string path, string query, CancellationToken ct)
        {
            var response = context.Response;
            var remote = _backend.IsRemote;

            switch (path)
            {
                case "/api/rag":
                {
                    var body = await ReadTextBodyAsync(context.Request, response);
                    if (body is null)
                    {
                        return;
                    }

                    var origin = context.Request.RemoteEndPoint?.ToString() ?? "http";
                    var result = await _backend.InvokeJsonAsync(body, $"http {origin}", ct);
                    await WriteBytesAsync(response, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(result));
                    return;
                }

                case "/api/config":
                {
                    var body = await ReadTextBodyAsync(context.Request, response);
                    if (body is null)
                    {
                        return;
                    }

                    JsonNode? data;
                    try
                    {
                        data = JsonNode.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                    }
                    catch (JsonException ex)
                    {
                        await WriteJsonAsync(response, 400, new JsonObject { ["error"] = $"请求体不是合法 JSON：{ex.Message}" });
                        return;
                    }

                    var result = await _backend.CallAsync("update_config", data as JsonObject, ct);
                    await WriteJsonAsync(response, 200, new JsonObject
                    {
                        ["success"] = result.Ok,
                        ["message"] = result.Message,
                    });
                    return;
                }

                case "/api/logs/clear":
                    RagLog.ClearRecent();
                    await WriteJsonAsync(response, 200, new JsonObject { ["success"] = true });
                    return;

                default:
                {
                    if (path.StartsWith("/api/kb/", StringComparison.OrdinalIgnoreCase)
                        && path.EndsWith("/zip", StringComparison.OrdinalIgnoreCase))
                    {
                        var body = await ReadBytesBodyAsync(context.Request, response);
                        if (body is null)
                        {
                            return;
                        }

                        if (remote)
                        {
                            try
                            {
                                var proxied = await _backend.ProxyPostBytesAsync(
                                    path + query, body, context.Request.ContentType ?? "application/octet-stream", ct);
                                await WriteBytesAsync(response, proxied.Status, proxied.ContentType, proxied.Body);
                            }
                            catch (Exception ex)
                            {
                                await WriteJsonAsync(response, 502, new JsonObject { ["error"] = $"远程 RAG 库请求失败：{ex.Message}" });
                            }

                            return;
                        }

                        var kbId = Uri.UnescapeDataString(path["/api/kb/".Length..path.LastIndexOf('/')]);
                        var force = GetQueryValue(query, "force") is "1" or "true";
                        var result = RagHttpApi.ImportKbZip(kbId, body, force);
                        await WriteBytesAsync(response, result.Status, result.ContentType, result.Body);
                        return;
                    }

                    await WriteJsonAsync(response, 404, new JsonObject { ["error"] = "未找到该路径" });
                    return;
                }
            }
        }

        /// <summary>
        /// 把 GET 请求透传给远程 RAG 库。
        /// 功能描述：远程模式下图片、导出、ZIP、文档等接口直接转发。
        /// </summary>
        /// <param name="response">HTTP 响应。</param>
        /// <param name="pathAndQuery">相对路径与查询串。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>处理完成后的任务。</returns>
        private async Task ProxyGetAsync(HttpListenerResponse response, string pathAndQuery, CancellationToken ct)
        {
            try
            {
                var proxied = await _backend.ProxyGetAsync(pathAndQuery, ct);
                if (!string.IsNullOrEmpty(proxied.FileName))
                {
                    response.Headers["Content-Disposition"] = $"attachment; filename=\"{proxied.FileName}\"";
                }

                await WriteBytesAsync(response, proxied.Status, proxied.ContentType, proxied.Body);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(response, 502, new JsonObject { ["error"] = $"远程 RAG 库请求失败：{ex.Message}" });
            }
        }

        /// <summary>
        /// 构造服务状态。
        /// 功能描述：供页面顶部展示与健康检查。
        /// </summary>
        /// <returns>状态 JSON 对象。</returns>
        private JsonObject BuildStatus() => new()
        {
            ["status"] = "ok",
            ["server"] = _backend.ServerName,
            ["version"] = _backend.Version,
            ["mcp_endpoint"] = _backend.McpEndpoint,
            ["rag"] = new JsonObject
            {
                ["running"] = _backend.IsRunning,
                ["mode"] = _backend.Mode,
                ["description"] = _backend.Description,
                ["web_url"] = Url,
                ["api_url"] = ApiUrl,
                ["data_root"] = _backend.LocalInitialized ? _backend.DataRoot : null,
                ["default_kb"] = _backend.DefaultKnowledgeBase,
                ["log_file"] = _backend.LogFile,
            },
        };

        /// <summary>
        /// 读取文本请求体。
        /// 功能描述：超过大小上限时写回 413 并返回 null。
        /// </summary>
        /// <param name="request">HTTP 请求。</param>
        /// <param name="response">HTTP 响应。</param>
        /// <returns>请求体文本；超限时返回 null。</returns>
        private static async Task<string?> ReadTextBodyAsync(HttpListenerRequest request, HttpListenerResponse response)
        {
            var bytes = await ReadBytesBodyAsync(request, response);
            return bytes is null ? null : Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// 读取二进制请求体。
        /// 功能描述：超过大小上限时写回 413 并返回 null。
        /// </summary>
        /// <param name="request">HTTP 请求。</param>
        /// <param name="response">HTTP 响应。</param>
        /// <returns>请求体字节；超限时返回 null。</returns>
        private static async Task<byte[]?> ReadBytesBodyAsync(HttpListenerRequest request, HttpListenerResponse response)
        {
            if (request.ContentLength64 > MaxRequestBytes)
            {
                await WriteJsonAsync(response, 413, new JsonObject { ["error"] = $"请求体超过上限 {MaxRequestBytes / 1024 / 1024}MB" });
                return null;
            }

            using var memory = new MemoryStream();
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await request.InputStream.ReadAsync(buffer)) > 0)
            {
                total += read;
                if (total > MaxRequestBytes)
                {
                    await WriteJsonAsync(response, 413, new JsonObject { ["error"] = $"请求体超过上限 {MaxRequestBytes / 1024 / 1024}MB" });
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            return memory.ToArray();
        }

        /// <summary>
        /// 获取查询串中的某个参数值。
        /// 功能描述：简单解析 a=1&amp;b=2 形式；参数不存在返回 null。
        /// </summary>
        /// <param name="query">查询串（含问号）。</param>
        /// <param name="name">参数名。</param>
        /// <returns>参数值或 null。</returns>
        private static string? GetQueryValue(string query, string name)
        {
            if (string.IsNullOrEmpty(query))
            {
                return null;
            }

            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var index = part.IndexOf('=');
                var key = index < 0 ? part : part[..index];
                if (!key.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return index < 0 ? "" : Uri.UnescapeDataString(part[(index + 1)..]);
            }

            return null;
        }

        /// <summary>
        /// 获取内嵌的 Web 页面字节。
        /// 功能描述：从 cat_rag 程序集的嵌入资源 cat_rag.webui.html 读取并缓存。
        /// </summary>
        /// <returns>页面字节。</returns>
        public static byte[] GetPageBytes()
        {
            if (_pageBytes is not null)
            {
                return _pageBytes;
            }

            var assembly = typeof(RagWebServer).Assembly;
            using var stream = assembly.GetManifestResourceStream("cat_rag.webui.html")
                ?? throw new InvalidOperationException("cat_rag 程序集中缺少内嵌页面 cat_rag.webui.html");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            _pageBytes = memory.ToArray();
            return _pageBytes;
        }

        /// <summary>
        /// 校验请求来源是否为本地页面。
        /// 功能描述：带 Origin 头的请求只允许来自 localhost/127.0.0.1/::1，防止网页跨站调用本地 RAG。
        /// </summary>
        /// <param name="request">HTTP 请求。</param>
        /// <returns>允许返回 true。</returns>
        private static bool IsAllowedOrigin(HttpListenerRequest request)
        {
            var origin = request.Headers["Origin"];
            if (string.IsNullOrWhiteSpace(origin))
            {
                return true;
            }

            return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                && (uri.Host is "localhost" or "127.0.0.1" or "::1"
                    || (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip)));
        }

        /// <summary>
        /// 写出 JSON 响应。
        /// 功能描述：UTF-8 编码，中文不转义。
        /// </summary>
        /// <param name="response">HTTP 响应。</param>
        /// <param name="statusCode">状态码。</param>
        /// <param name="data">响应对象。</param>
        /// <returns>写回完成后的任务。</returns>
        private static Task WriteJsonAsync(HttpListenerResponse response, int statusCode, JsonNode data)
        {
            var json = data.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            return WriteBytesAsync(response, statusCode, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        /// <summary>
        /// 写出二进制响应。
        /// 功能描述：设置状态码、内容类型与安全响应头。
        /// </summary>
        /// <param name="response">HTTP 响应。</param>
        /// <param name="statusCode">状态码。</param>
        /// <param name="contentType">内容类型。</param>
        /// <param name="body">响应体。</param>
        /// <returns>写回完成后的任务。</returns>
        private static async Task WriteBytesAsync(HttpListenerResponse response, int statusCode, string contentType, byte[] body)
        {
            response.StatusCode = statusCode;
            response.ContentType = contentType;
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["Content-Security-Policy"] =
                "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src 'self'";
            response.ContentLength64 = body.Length;
            await response.OutputStream.WriteAsync(body);
        }

        /// <summary>
        /// 停止监听并释放资源。
        /// 功能描述：关闭监听器；重复调用安全。
        /// </summary>
        public void Dispose()
        {
            try
            {
                _listener?.Stop();
                _listener?.Close();
            }
            catch (Exception)
            {
                // 已关闭，忽略
            }

            _listener = null;
        }
    }

    #endregion
}
