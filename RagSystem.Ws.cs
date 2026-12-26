#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RagSystem.Ws
{
    #region 1. 消息协议模型（与原项目接口保持一致）

    /// <summary>
    /// 客户端 → 服务端 请求消息。
    /// 功能描述：原 cat_rag 的 WebSocket 接口格式，v1.1 起同一格式同时用于进程内直连与远程 HTTP：
    /// { "action": "操作类型", "request_id": "可选追踪ID", "data": { ... } }。
    /// </summary>
    public class WsRequest
    {
        /// <summary>操作类型（路由键）。</summary>
        [JsonPropertyName("action")]
        public string Action { get; set; } = "";

        /// <summary>可选追踪 ID，响应原样回传。</summary>
        [JsonPropertyName("request_id")]
        public string RequestId { get; set; } = "";

        /// <summary>业务参数对象。</summary>
        [JsonPropertyName("data")]
        public JsonElement? Data { get; set; }
    }

    /// <summary>
    /// 服务端 → 客户端 响应/推送消息。
    /// 功能描述：{ "type": "response|progress|error", "action": "...", "request_id": "...", "message": "...", "data": { ... } }。
    /// type=response 表示成功，type=error 表示失败，type=progress 为过程推送（进程内调用时只写日志）。
    /// </summary>
    public class WsResponse
    {
        /// <summary>消息类型：response / progress / error。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = "response";

        /// <summary>对应的操作类型。</summary>
        [JsonPropertyName("action")]
        public string Action { get; set; } = "";

        /// <summary>请求追踪 ID。</summary>
        [JsonPropertyName("request_id")]
        public string RequestId { get; set; } = "";

        /// <summary>人类可读的消息。</summary>
        [JsonPropertyName("message")]
        public string Message { get; set; } = "";

        /// <summary>业务数据。</summary>
        [JsonPropertyName("data")]
        public object? Data { get; set; }

        /// <summary>
        /// 判断响应是否成功。
        /// 功能描述：type 为 response 视为成功，其余视为失败。
        /// </summary>
        /// <returns>成功返回 true。</returns>
        public bool IsSuccess() => string.Equals(Type, "response", StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region 2. Action 处理器委托与注册表

    /// <summary>
    /// Action 处理器委托。
    /// 功能描述：每个 action 对应一个异步处理函数，参数为请求与调用方上下文。
    /// </summary>
    /// <param name="request">请求消息。</param>
    /// <param name="client">调用方上下文（进程内或远程）。</param>
    /// <returns>响应消息。</returns>
    public delegate Task<WsResponse> WsActionHandler(WsRequest request, WsClientContext client);

    /// <summary>
    /// Action 路由表。
    /// 功能描述：按 action 名称（大小写不敏感）登记处理器；进程内直连与远程 HTTP 共用同一张表，
    /// 因此两种调用方式的接口天然保持一致。
    /// </summary>
    public class WsRouter
    {
        /// <summary>处理器表。</summary>
        private readonly Dictionary<string, WsActionHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>登记锁。</summary>
        private readonly object _lock = new();

        /// <summary>
        /// 登记一个 action 处理器。
        /// 功能描述：同名 action 会被覆盖；登记信息写入 RAG 日志。
        /// </summary>
        /// <param name="action">action 名称。</param>
        /// <param name="handler">处理器。</param>
        public void Register(string action, WsActionHandler handler)
        {
            lock (_lock)
            {
                _handlers[action] = handler;
            }

            RagLog.WriteLine($"[Router] 已注册 action: {action}");
        }

        /// <summary>
        /// 查找 action 处理器。
        /// 功能描述：按名称（大小写不敏感）查找。
        /// </summary>
        /// <param name="action">action 名称。</param>
        /// <param name="handler">查到的处理器；未找到为 null。</param>
        /// <returns>找到返回 true。</returns>
        public bool TryGetHandler(string action, out WsActionHandler? handler)
        {
            lock (_lock)
            {
                return _handlers.TryGetValue(action, out handler);
            }
        }

        /// <summary>
        /// 列出全部已登记的 action 名称。
        /// 功能描述：供 list_actions 接口与文档核对使用。
        /// </summary>
        /// <returns>action 名称列表（按名称排序）。</returns>
        public List<string> GetRegisteredActions()
        {
            lock (_lock)
            {
                return _handlers.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
    }

    #endregion

    #region 3. 调用方上下文

    /// <summary>
    /// 调用方上下文。
    /// 功能描述：v1.1 起通信不再走 WebSocket，上下文只记录“这次调用来自哪里”以及过程消息。
    /// 处理器通过 <see cref="SendProgressAsync"/> 推送的进度不再发给某个套接字，而是写入 RAG 日志并留存在本对象中，
    /// 宿主（如 Dream EDA）可在调用结束后读取。
    /// </summary>
    public class WsClientContext
    {
        /// <summary>全局调用序号。</summary>
        private static long _globalId;

        /// <summary>本上下文收到的进度消息。</summary>
        private readonly List<WsResponse> _progress = new();

        /// <summary>进度消息锁。</summary>
        private readonly object _lock = new();

        /// <summary>
        /// 构造调用方上下文。
        /// 功能描述：生成唯一调用 ID 并记录来源描述。
        /// </summary>
        /// <param name="origin">来源描述，例如 in-process、http://127.0.0.1:3088。</param>
        public WsClientContext(string origin = "in-process")
        {
            ClientId = $"call_{Interlocked.Increment(ref _globalId)}_{DateTime.Now:HHmmss}";
            Origin = origin;
            ConnectedAt = DateTime.Now;
        }

        /// <summary>调用 ID。</summary>
        public string ClientId { get; }

        /// <summary>调用来源描述。</summary>
        public string Origin { get; }

        /// <summary>上下文创建时间。</summary>
        public DateTime ConnectedAt { get; }

        /// <summary>上下文始终可用（没有连接可断）。</summary>
        public bool IsConnected => true;

        /// <summary>
        /// 本次调用收到的全部进度消息（按时间顺序）。
        /// 功能描述：宿主可在调用结束后读取，用于日志或界面展示。
        /// </summary>
        public IReadOnlyList<WsResponse> ProgressMessages
        {
            get { lock (_lock) { return _progress.ToList(); } }
        }

        /// <summary>
        /// 记录一条消息。
        /// 功能描述：进度消息写入 RAG 日志并留存在上下文；不再经过任何网络。
        /// </summary>
        /// <param name="response">消息。</param>
        /// <returns>已完成的任务。</returns>
        public Task SendAsync(WsResponse response)
        {
            lock (_lock)
            {
                _progress.Add(response);
            }

            RagLog.WriteLine($"[Progress] {response.Action}: {response.Message}");
            return Task.CompletedTask;
        }

        /// <summary>
        /// 推送一条进度消息。
        /// 功能描述：处理器的标准进度通知入口。
        /// </summary>
        /// <param name="action">action 名称。</param>
        /// <param name="message">进度文本。</param>
        /// <param name="data">附加数据；可为空。</param>
        /// <returns>已完成的任务。</returns>
        public Task SendProgressAsync(string action, string message, object? data = null)
        {
            return SendAsync(new WsResponse
            {
                Type = "progress",
                Action = action,
                Message = message,
                Data = data
            });
        }
    }

    #endregion

    #region 4. Action 宿主（进程内路由入口）

    /// <summary>
    /// Action 宿主。
    /// 功能描述：持有全局唯一的路由表。原项目的 WsServer（TCP/WebSocket 传输、静态文件、密码认证）已按 v1.1 要求移除，
    /// 这里只保留“action → 处理器”的分发能力，供进程内直连与远程 HTTP 复用。
    /// </summary>
    public sealed class RagActionHost
    {
        /// <summary>全局唯一实例。</summary>
        private static readonly Lazy<RagActionHost> _instance = new(() => new RagActionHost());

        /// <summary>
        /// 获取全局实例。
        /// 功能描述：处理器注册与调用都通过它完成。
        /// </summary>
        public static RagActionHost Instance => _instance.Value;

        /// <summary>
        /// 构造 action 宿主。
        /// 功能描述：创建路由表并登记内置的 ping / status / list_actions。
        /// </summary>
        private RagActionHost()
        {
            RegisterBuiltInHandlers();
        }

        /// <summary>路由表。</summary>
        public WsRouter Router { get; } = new WsRouter();

        /// <summary>在线客户端数（进程内调用恒为 0，保留字段以兼容原接口）。</summary>
        public int OnlineCount => 0;

        /// <summary>
        /// 登记内置 action。
        /// 功能描述：ping / status / list_actions 三个基础接口。
        /// </summary>
        private void RegisterBuiltInHandlers()
        {
            Router.Register("ping", (req, client) => Task.FromResult(new WsResponse
            {
                Type = "response",
                Action = "ping",
                RequestId = req.RequestId,
                Message = "pong",
                Data = new { server_time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }
            }));

            Router.Register("status", (req, client) => Task.FromResult(new WsResponse
            {
                Type = "response",
                Action = "status",
                RequestId = req.RequestId,
                Message = "服务器运行中",
                Data = new
                {
                    online_clients = OnlineCount,
                    registered_actions = Router.GetRegisteredActions(),
                    uptime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                }
            }));

            Router.Register("list_actions", (req, client) => Task.FromResult(new WsResponse
            {
                Type = "response",
                Action = "list_actions",
                RequestId = req.RequestId,
                Message = "已注册的操作列表",
                Data = new { actions = Router.GetRegisteredActions() }
            }));
        }
    }

    #endregion
}
