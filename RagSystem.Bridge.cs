#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;
using RagSystem.KB;
using RagSystem.Shard;
using RagSystem.Ws;

namespace RagSystem.Bridge
{
    /// <summary>
    /// RAG 宿主启动选项。
    /// 功能描述：宿主（如 Dream EDA）在初始化 RAG 库时传入，决定数据目录、配置文件位置、默认知识库与日志出口。
    /// </summary>
    public sealed class RagHostOptions
    {
        /// <summary>知识库数据根目录；为空时取环境变量 RAG_DATA_ROOT，再为空取程序目录下的 rag。</summary>
        public string? DataRoot { get; init; }

        /// <summary>配置文件（config.json）路径；为空时取环境变量 RAG_CONFIG_PATH，再为空取程序目录下的 config.json。</summary>
        public string? ConfigPath { get; init; }

        /// <summary>运行时默认创建的知识库 ID；为空表示不额外创建。</summary>
        public string? DefaultKnowledgeBaseId { get; init; } = "数据文档库";

        /// <summary>运行时默认创建的知识库名称。</summary>
        public string? DefaultKnowledgeBaseName { get; init; } = "数据文档库";

        /// <summary>运行时默认创建的知识库描述。</summary>
        public string? DefaultKnowledgeBaseDescription { get; init; } = "Dream EDA 运行时默认添加的数据文档库";

        /// <summary>是否在配置了 Alist 时启动自动备份调度器。</summary>
        public bool StartBackupScheduler { get; init; } = true;

        /// <summary>RAG 内部日志出口；为空表示丢弃（不写控制台）。</summary>
        public IRagLogSink? LogSink { get; init; }
    }

    /// <summary>
    /// RAG 进程内桥接。
    /// 功能描述：v1.1 的核心通信入口——宿主在进程内直接调用 RAG 库，不再经过 WebSocket。
    /// 初始化时加载配置、准备知识库、登记全部 action；之后通过 <see cref="InvokeAsync"/> / <see cref="InvokeJsonAsync"/>
    /// 以原项目的 { action, request_id, data } 消息格式调用，远程 HTTP 客户端发送完全相同的 JSON。
    /// </summary>
    public static class RagBridge
    {
        /// <summary>初始化锁。</summary>
        private static readonly object Gate = new();

        /// <summary>是否已初始化。</summary>
        private static bool _initialized;

        /// <summary>JSON 序列化配置（与原 WS 传输保持一致：宽松编码、中文不转义）。</summary>
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>是否已初始化。</summary>
        public static bool IsInitialized
        {
            get { lock (Gate) { return _initialized; } }
        }

        /// <summary>知识库数据根目录。</summary>
        public static string DataRoot { get; private set; } = "";

        /// <summary>配置文件路径。</summary>
        public static string ConfigPath { get; private set; } = "";

        /// <summary>
        /// 初始化 RAG 库。
        /// 功能描述：配置日志出口 → 写入数据目录/配置文件环境变量 → 加载配置 → 准备默认知识库与“数据文档库”
        /// → 启动向量缓存空闲监控 → 登记全部 action。重复调用不会重复初始化。
        /// </summary>
        /// <param name="options">启动选项；可为空（全部使用默认值）。</param>
        public static void Initialize(RagHostOptions? options = null)
        {
            lock (Gate)
            {
                if (_initialized)
                {
                    return;
                }

                options ??= new RagHostOptions();

                RagLog.Configure(options.LogSink);

                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                DataRoot = !string.IsNullOrWhiteSpace(options.DataRoot)
                    ? Path.GetFullPath(options.DataRoot!)
                    : Environment.GetEnvironmentVariable("RAG_DATA_ROOT") is { Length: > 0 } envRoot
                        ? Path.GetFullPath(envRoot)
                        : Path.Combine(baseDir, "rag");

                ConfigPath = !string.IsNullOrWhiteSpace(options.ConfigPath)
                    ? Path.GetFullPath(options.ConfigPath!)
                    : Environment.GetEnvironmentVariable("RAG_CONFIG_PATH") is { Length: > 0 } envCfg
                        ? Path.GetFullPath(envCfg)
                        : Path.Combine(baseDir, "config.json");

                Directory.CreateDirectory(DataRoot);
                var configDir = Path.GetDirectoryName(ConfigPath);
                if (!string.IsNullOrEmpty(configDir))
                {
                    Directory.CreateDirectory(configDir);
                }

                Environment.SetEnvironmentVariable("RAG_DATA_ROOT", DataRoot, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("RAG_CONFIG_PATH", ConfigPath, EnvironmentVariableTarget.Process);

                RagLog.WriteLine($"[Bridge] 初始化 RAG：数据目录={DataRoot}，配置文件={ConfigPath}");

                ConfigManager.Instance.Initialize();

                var kbManager = KnowledgeBaseManager.Instance;
                _ = kbManager.GetShardManager("default");

                if (!string.IsNullOrWhiteSpace(options.DefaultKnowledgeBaseId))
                {
                    var kbId = options.DefaultKnowledgeBaseId!;
                    if (kbManager.GetKnowledgeBase(kbId) == null)
                    {
                        var created = kbManager.CreateKnowledgeBase(
                            options.DefaultKnowledgeBaseName ?? kbId,
                            options.DefaultKnowledgeBaseDescription,
                            kbId);
                        RagLog.WriteLine(created != null
                            ? $"[Bridge] 已创建默认知识库：{created.Name}（id={created.Id}）"
                            : $"[Bridge] 默认知识库 {kbId} 创建失败（可能已存在同名目录）");
                    }
                    else
                    {
                        RagLog.WriteLine($"[Bridge] 默认知识库已存在：{kbId}");
                    }
                }

                VectorMemoryCache.StartIdleMonitor();

                rag库.Program.RegisterAllActions();

                if (options.StartBackupScheduler)
                {
                    rag库.Program.RestartBackupScheduler();
                }

                _initialized = true;
                RagLog.WriteLine($"[Bridge] RAG 初始化完成，共登记 {RagActionHost.Instance.Router.GetRegisteredActions().Count} 个 action");
            }
        }

        /// <summary>
        /// 关闭 RAG 库。
        /// 功能描述：停止自动备份调度器与向量缓存空闲监控；供宿主退出或测试收尾使用。
        /// </summary>
        public static void Shutdown()
        {
            lock (Gate)
            {
                if (!_initialized)
                {
                    return;
                }

                try
                {
                    rag库.Program.StopBackupScheduler();
                }
                catch (Exception ex)
                {
                    RagLog.WriteLine($"[Bridge] 停止备份调度器失败：{ex.Message}");
                }

                try
                {
                    VectorMemoryCache.StopIdleMonitor();
                }
                catch (Exception ex)
                {
                    RagLog.WriteLine($"[Bridge] 停止向量缓存监控失败：{ex.Message}");
                }

                _initialized = false;
                RagLog.WriteLine("[Bridge] RAG 已关闭");
            }
        }

        /// <summary>
        /// 列出全部已登记的 action。
        /// 功能描述：供宿主展示与文档核对。
        /// </summary>
        public static IReadOnlyList<string> Actions => RagActionHost.Instance.Router.GetRegisteredActions();

        /// <summary>
        /// 进程内调用一个 action。
        /// 功能描述：按 action 名称分发到处理器；未登记或处理异常时返回 type=error 的响应而不是抛异常。
        /// </summary>
        /// <param name="request">请求消息。</param>
        /// <param name="origin">调用来源描述（写日志用）。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>响应消息。</returns>
        public static async Task<WsResponse> InvokeAsync(WsRequest request, string origin = "in-process", CancellationToken ct = default)
        {
            if (!_initialized)
            {
                return new WsResponse
                {
                    Type = "error",
                    Action = request.Action,
                    RequestId = request.RequestId,
                    Message = "RAG 库尚未初始化"
                };
            }

            if (string.IsNullOrWhiteSpace(request.Action))
            {
                return new WsResponse
                {
                    Type = "error",
                    RequestId = request.RequestId,
                    Message = "请求格式无效，需包含 action 字段"
                };
            }

            var router = RagActionHost.Instance.Router;
            if (!router.TryGetHandler(request.Action, out var handler) || handler == null)
            {
                return new WsResponse
                {
                    Type = "error",
                    Action = request.Action,
                    RequestId = request.RequestId,
                    Message = $"未知操作: {request.Action}，请使用 list_actions 查看可用操作"
                };
            }

            var client = new WsClientContext(origin);
            RagLog.WriteLine($"[Bridge] 调用 action={request.Action}，来源={origin}");

            try
            {
                var response = await handler(request, client).WaitAsync(ct);
                response.RequestId = request.RequestId;
                if (string.IsNullOrEmpty(response.Action))
                {
                    response.Action = request.Action;
                }

                return response;
            }
            catch (OperationCanceledException)
            {
                return new WsResponse
                {
                    Type = "error",
                    Action = request.Action,
                    RequestId = request.RequestId,
                    Message = "请求已取消"
                };
            }
            catch (Exception ex)
            {
                RagLog.WriteLine($"[Bridge] action={request.Action} 处理异常：{ex}");
                return new WsResponse
                {
                    Type = "error",
                    Action = request.Action,
                    RequestId = request.RequestId,
                    Message = $"处理失败: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// 以 JSON 文本调用一个 action。
        /// 功能描述：远程 HTTP 客户端发送的请求体与这里解析的是同一种 JSON，响应也序列化为同一种 JSON，
        /// 因此本地直连与远程调用的接口完全一致。
        /// </summary>
        /// <param name="requestJson">请求 JSON。</param>
        /// <param name="origin">调用来源描述。</param>
        /// <param name="ct">取消令牌。</param>
        /// <returns>响应 JSON。</returns>
        public static async Task<string> InvokeJsonAsync(string requestJson, string origin = "in-process", CancellationToken ct = default)
        {
            WsRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<WsRequest>(requestJson);
            }
            catch (JsonException ex)
            {
                return Serialize(new WsResponse
                {
                    Type = "error",
                    Message = $"JSON 解析失败: {ex.Message}"
                });
            }

            if (request == null)
            {
                return Serialize(new WsResponse
                {
                    Type = "error",
                    Message = "请求为空"
                });
            }

            var response = await InvokeAsync(request, origin, ct);
            return Serialize(response);
        }

        /// <summary>
        /// 序列化响应。
        /// 功能描述：统一使用宽松 JSON 编码（中文不转义），与原 WS 传输一致。
        /// </summary>
        /// <param name="response">响应消息。</param>
        /// <returns>JSON 文本。</returns>
        public static string Serialize(WsResponse response) => JsonSerializer.Serialize(response, JsonOptions);
    }

    /// <summary>
    /// RAG 的 HTTP 辅助接口（与具体传输无关）。
    /// 功能描述：把原 WebUI 用到的二进制/文件类接口（导出文本、整库 ZIP 下载与覆盖、文档读取、图片读取）
    /// 封装成“状态码 + 内容类型 + 字节”的纯函数，由宿主自己的 HTTP 服务器路由过去。
    /// </summary>
    public static class RagHttpApi
    {
        /// <summary>
        /// HTTP 响应三元组。
        /// 功能描述：状态码、内容类型与响应体；FileName 非空时表示附件下载。
        /// </summary>
        public sealed class ApiResult
        {
            /// <summary>HTTP 状态码。</summary>
            public int Status { get; init; }

            /// <summary>内容类型。</summary>
            public string ContentType { get; init; } = "application/json; charset=utf-8";

            /// <summary>响应体字节。</summary>
            public byte[] Body { get; init; } = Array.Empty<byte>();

            /// <summary>附件文件名；为空表示普通响应。</summary>
            public string? FileName { get; init; }
        }

        /// <summary>
        /// 构造 JSON 响应。
        /// 功能描述：把对象序列化为 UTF-8 JSON。
        /// </summary>
        /// <param name="status">状态码。</param>
        /// <param name="data">响应对象。</param>
        /// <returns>响应三元组。</returns>
        public static ApiResult Json(int status, object data)
        {
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                PropertyNamingPolicy = null,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            return new ApiResult { Status = status, ContentType = "application/json; charset=utf-8", Body = Encoding.UTF8.GetBytes(json) };
        }

        /// <summary>
        /// 导出知识库全部文本。
        /// 功能描述：按条目顺序拼接元信息与文本，生成可下载的 txt。
        /// </summary>
        /// <param name="kbId">知识库 ID。</param>
        /// <returns>响应三元组。</returns>
        public static ApiResult ExportKbText(string kbId)
        {
            if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
            {
                return Json(404, new { error = $"知识库不存在: {kbId}" });
            }

            var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
            if (shardMgr == null)
            {
                return Json(500, new { error = "无法获取分片管理器" });
            }

            try
            {
                var allEntries = shardMgr.ListAllEntrySummaries();
                var sb = new StringBuilder();
                sb.AppendLine($"# 知识库导出: {kbId}");
                sb.AppendLine($"# 导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"# 总条目数: {allEntries.Count}");
                sb.AppendLine();

                var texts = shardMgr.BatchReadSourceTextByShardsAsync(allEntries).GetAwaiter().GetResult();

                var idx = 0;
                foreach (var entry in allEntries)
                {
                    idx++;
                    sb.AppendLine($"========== [{idx}/{allEntries.Count}] ==========");
                    sb.AppendLine($"EntryId   : {entry.EntryId}");
                    sb.AppendLine($"ShardId   : {entry.ShardId}");
                    sb.AppendLine($"Kind      : {entry.Kind}");
                    sb.AppendLine($"GroupId   : {entry.GroupId}");
                    sb.AppendLine($"Timestamp : {entry.Timestamp}");
                    sb.AppendLine($"Source    : {entry.Source}");
                    sb.AppendLine($"Category  : {entry.Category}");
                    sb.AppendLine($"Tags      : {(entry.Tags.Count > 0 ? string.Join(", ", entry.Tags) : "")}");
                    sb.AppendLine($"Chunk     : {entry.ChunkIndex + 1}/{entry.TotalChunks}");
                    sb.AppendLine($"Hash      : {entry.Hash}");
                    sb.AppendLine($"Length    : {entry.TextLength}");
                    if (entry.Kind == ShardManager.KindImage)
                    {
                        sb.AppendLine($"Image     : {entry.ImageName} {entry.ImageWidth}x{entry.ImageHeight} {entry.ImageBytes} bytes");
                    }

                    sb.AppendLine("---- text ----");
                    sb.AppendLine(texts.TryGetValue(entry.EntryId, out var text) ? text : "");
                    sb.AppendLine();
                }

                return new ApiResult
                {
                    Status = 200,
                    ContentType = "text/plain; charset=utf-8",
                    Body = Encoding.UTF8.GetBytes(sb.ToString()),
                    FileName = $"kb_{kbId}_{DateTime.Now:yyyyMMdd_HHmmss}.txt"
                };
            }
            catch (Exception ex)
            {
                RagLog.WriteLine($"[HttpApi] 导出文本失败: {ex.Message}");
                return Json(500, new { error = ex.Message });
            }
        }

        /// <summary>
        /// 下载知识库整库 ZIP。
        /// 功能描述：打包知识库目录（排除 cache），并写入 kb_manifest.json 记录来源库 ID。
        /// </summary>
        /// <param name="kbId">知识库 ID。</param>
        /// <returns>响应三元组。</returns>
        public static ApiResult ExportKbZip(string kbId)
        {
            if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
            {
                return Json(404, new { error = $"知识库不存在: {kbId}" });
            }

            var kbRoot = KnowledgeBaseManager.Instance.GetKBRoot(kbId);
            if (!Directory.Exists(kbRoot))
            {
                return Json(404, new { error = "知识库目录不存在" });
            }

            try
            {
                var kbInfo = KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId);
                var files = EnumerateFilesForZip(kbRoot, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cache" });

                using var ms = new MemoryStream();
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    var manifestEntry = archive.CreateEntry("kb_manifest.json", CompressionLevel.Optimal);
                    using (var es = manifestEntry.Open())
                    using (var sw = new StreamWriter(es, new UTF8Encoding(false)))
                    {
                        var manifestJson = JsonSerializer.Serialize(new
                        {
                            kb_id = kbId,
                            kb_name = kbInfo?.Name ?? kbId,
                            description = kbInfo?.Description ?? "",
                            exported_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                            schema_version = 1
                        }, new JsonSerializerOptions
                        {
                            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                        });
                        sw.Write(manifestJson);
                    }

                    foreach (var (fullPath, entryName, lastWriteTime) in files)
                    {
                        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                        entry.LastWriteTime = lastWriteTime;
                        using var es = entry.Open();
                        using var fs = File.OpenRead(fullPath);
                        fs.CopyTo(es);
                    }
                }

                return new ApiResult
                {
                    Status = 200,
                    ContentType = "application/zip",
                    Body = ms.ToArray(),
                    FileName = $"kb_{kbId}_{DateTime.Now:yyyyMMdd_HHmmss}.zip"
                };
            }
            catch (Exception ex)
            {
                RagLog.WriteLine($"[HttpApi] 下载 zip 失败: {ex.Message}");
                return Json(500, new { error = ex.Message });
            }
        }

        /// <summary>
        /// 上传 ZIP 覆盖知识库。
        /// 功能描述：校验 manifest 中的 kb_id（force=true 时跳过）→ 解压到临时目录并做路径穿越检查 →
        /// 备份原目录 → 覆盖 → 重新加载；失败时回滚。default 库不允许覆盖。
        /// </summary>
        /// <param name="kbId">目标知识库 ID。</param>
        /// <param name="rawZip">ZIP 字节。</param>
        /// <param name="force">是否跳过 kb_id 一致性校验。</param>
        /// <returns>响应三元组（JSON）。</returns>
        public static ApiResult ImportKbZip(string kbId, byte[] rawZip, bool force)
        {
            if (kbId == "default")
            {
                return Json(400, new { error = "默认知识库不允许通过 zip 覆盖" });
            }

            if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
            {
                return Json(404, new { error = $"知识库不存在: {kbId}" });
            }

            if (rawZip.Length == 0)
            {
                return Json(400, new { error = "请求体为空，请上传 zip 文件" });
            }

            var kbRoot = KnowledgeBaseManager.Instance.GetKBRoot(kbId);

            string? manifestKbId = null;
            string? manifestKbName = null;
            string? manifestExportedAt = null;
            try
            {
                using var msManifest = new MemoryStream(rawZip);
                using var archiveCheck = new ZipArchive(msManifest, ZipArchiveMode.Read);
                var manifestEntry = archiveCheck.GetEntry("kb_manifest.json");
                if (manifestEntry != null)
                {
                    using var es = manifestEntry.Open();
                    using var sr = new StreamReader(es, Encoding.UTF8);
                    using var doc = JsonDocument.Parse(sr.ReadToEnd());
                    var root = doc.RootElement;
                    if (root.TryGetProperty("kb_id", out var idProp)) manifestKbId = idProp.GetString();
                    if (root.TryGetProperty("kb_name", out var nameProp)) manifestKbName = nameProp.GetString();
                    if (root.TryGetProperty("exported_at", out var expProp)) manifestExportedAt = expProp.GetString();
                }
            }
            catch (Exception ex)
            {
                RagLog.WriteLine($"[HttpApi] 读取 kb_manifest.json 失败（忽略，继续覆盖）: {ex.Message}");
            }

            if (!force && !string.IsNullOrEmpty(manifestKbId) && !string.Equals(manifestKbId, kbId, StringComparison.Ordinal))
            {
                var currentKb = KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId);
                return Json(409, new
                {
                    error = $"zip 来源知识库与目标知识库不一致（目标: {currentKb?.Name ?? kbId} ({kbId})，zip 来源: {manifestKbName ?? manifestKbId} ({manifestKbId})）",
                    code = "KB_ID_MISMATCH",
                    target_kb_id = kbId,
                    target_kb_name = currentKb?.Name ?? kbId,
                    source_kb_id = manifestKbId,
                    source_kb_name = manifestKbName ?? manifestKbId,
                    source_exported_at = manifestExportedAt ?? "",
                    hint = "如确认要覆盖，请带 ?force=1 参数重试"
                });
            }

            var tempExtract = Path.Combine(Path.GetTempPath(), $"rag_kb_upload_{kbId}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempExtract);
            try
            {
                using (var msIn = new MemoryStream(rawZip))
                using (var archive = new ZipArchive(msIn, ZipArchiveMode.Read))
                {
                    var basePath = Path.GetFullPath(tempExtract);
                    foreach (var entry in archive.Entries)
                    {
                        var fullTarget = Path.GetFullPath(Path.Combine(tempExtract, entry.FullName));
                        if (!fullTarget.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException($"非法的 zip 条目路径: {entry.FullName}");
                        }
                    }

                    archive.ExtractToDirectory(tempExtract, true);
                }
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(tempExtract);
                return Json(400, new { error = $"解压失败或非有效 zip: {ex.Message}" });
            }

            var contentRoot = tempExtract;
            var kbSub = Path.Combine(tempExtract, "kb");
            if (Directory.Exists(kbSub))
            {
                contentRoot = kbSub;
            }

            KnowledgeBaseManager.Instance.ReloadKnowledgeBase(kbId);
            var backupDir = kbRoot + ".bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try
            {
                if (Directory.Exists(kbRoot))
                {
                    Directory.Move(kbRoot, backupDir);
                }

                Directory.CreateDirectory(kbRoot);
                CopyDirectory(contentRoot, kbRoot, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cache" });
            }
            catch (Exception ex)
            {
                try
                {
                    if (Directory.Exists(kbRoot)) Directory.Delete(kbRoot, true);
                    if (Directory.Exists(backupDir)) Directory.Move(backupDir, kbRoot);
                }
                catch (Exception rollbackEx)
                {
                    RagLog.WriteLine($"[HttpApi] 回滚失败: {rollbackEx.Message}");
                }

                TryDeleteDirectory(tempExtract);
                return Json(500, new { error = $"覆盖失败已回滚: {ex.Message}" });
            }

            TryDeleteDirectory(tempExtract);

            KnowledgeBaseManager.Instance.ReloadKnowledgeBase(kbId);
            var newMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
            var newCount = newMgr?.GetMasterIndex().TotalEntries ?? 0;
            var targetKb = KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId);

            RagLog.WriteLine($"[HttpApi] 上传覆盖完成: kb={kbId} ({targetKb?.Name}), 新条目数={newCount}, 备份={backupDir}, force={force}");

            return Json(200, new
            {
                success = true,
                message = $"覆盖成功，新条目数: {newCount}",
                kb_id = kbId,
                kb_name = targetKb?.Name ?? kbId,
                total_entries = newCount,
                backup_dir = Path.GetFileName(backupDir),
                source_kb_id = manifestKbId ?? "",
                source_kb_name = manifestKbName ?? "",
                forced = force
            });
        }

        /// <summary>
        /// 读取一张入库图片的二进制。
        /// 功能描述：从 C 库按偏移量读取；条目不存在、已删除或不是图片时返回 null。
        /// </summary>
        /// <param name="kbId">知识库 ID。</param>
        /// <param name="entryId">条目 ID。</param>
        /// <param name="mime">输出图片 MIME 类型。</param>
        /// <returns>图片字节；找不到返回 null。</returns>
        public static byte[]? GetImageBytes(string kbId, string entryId, out string mime)
        {
            mime = "application/octet-stream";

            var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
            if (shardMgr == null)
            {
                return null;
            }

            if (!shardMgr.TryLocateEntry(entryId, out var shardId, out var entry) || entry.IsDeleted)
            {
                return null;
            }

            if (!ShardManager.IsImageEntry(entry))
            {
                return null;
            }

            var bytes = shardMgr.ReadImageBytes(shardId, entryId);
            if (bytes == null)
            {
                return null;
            }

            mime = string.IsNullOrWhiteSpace(entry.Metadata?.ImageMime)
                ? RagSystem.Image.ImageMime.Detect(bytes)
                : entry.Metadata!.ImageMime;
            return bytes;
        }

        /// <summary>
        /// 读取文档列表或单篇文档。
        /// 功能描述：列出指定目录下的 *.md；给定名称时返回该文档内容。只允许读取该目录下的文件。
        /// </summary>
        /// <param name="docsDirectory">文档目录。</param>
        /// <param name="name">文档文件名；为空表示列出全部。</param>
        /// <returns>响应三元组（JSON）。</returns>
        public static ApiResult GetDocs(string docsDirectory, string? name)
        {
            if (!Directory.Exists(docsDirectory))
            {
                return Json(200, new { docs = Array.Empty<string>() });
            }

            var fullBase = Path.GetFullPath(docsDirectory);

            if (string.IsNullOrWhiteSpace(name))
            {
                var docs = Directory.GetFiles(fullBase, "*.md")
                    .Select(Path.GetFileName)
                    .Where(n => n != null)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return Json(200, new { docs });
            }

            var safeName = Path.GetFileName(name);
            var fullPath = Path.GetFullPath(Path.Combine(fullBase, safeName));
            if (!fullPath.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            {
                return Json(404, new { error = "文档不存在" });
            }

            var content = File.ReadAllText(fullPath, Encoding.UTF8);
            return Json(200, new { name = safeName, content });
        }

        /// <summary>
        /// 枚举目录下所有待打包的文件。
        /// 功能描述：返回（完整路径，zip 内条目名，修改时间）列表；条目名以 kb/ 为前缀，顺序稳定。
        /// </summary>
        /// <param name="sourceDir">源目录。</param>
        /// <param name="excludeNames">要跳过的子目录名集合。</param>
        /// <returns>文件列表。</returns>
        private static List<(string FullPath, string EntryName, DateTime LastWriteTime)> EnumerateFilesForZip(
            string sourceDir, HashSet<string>? excludeNames = null)
        {
            var result = new List<(string, string, DateTime)>();
            EnumerateFilesRecursive(sourceDir, "kb", excludeNames, result);
            return result;
        }

        /// <summary>
        /// 递归枚举文件。
        /// 功能描述：按目录顺序收集文件，条目名统一用正斜杠。
        /// </summary>
        /// <param name="sourceDir">当前目录。</param>
        /// <param name="entryPrefix">zip 内条目前缀。</param>
        /// <param name="excludeNames">要跳过的子目录名集合。</param>
        /// <param name="output">输出列表。</param>
        private static void EnumerateFilesRecursive(
            string sourceDir,
            string entryPrefix,
            HashSet<string>? excludeNames,
            List<(string FullPath, string EntryName, DateTime LastWriteTime)> output)
        {
            foreach (var file in Directory.EnumerateFiles(sourceDir))
            {
                var name = Path.GetFileName(file);
                output.Add((file, $"{entryPrefix}/{name}".Replace('\\', '/'), File.GetLastWriteTime(file)));
            }

            foreach (var dir in Directory.EnumerateDirectories(sourceDir))
            {
                var dirName = Path.GetFileName(dir);
                if (excludeNames != null && excludeNames.Contains(dirName))
                {
                    continue;
                }

                EnumerateFilesRecursive(dir, $"{entryPrefix}/{dirName}".Replace('\\', '/'), excludeNames, output);
            }
        }

        /// <summary>
        /// 递归拷贝目录。
        /// 功能描述：覆盖同名文件；可排除指定子目录。
        /// </summary>
        /// <param name="sourceDir">源目录。</param>
        /// <param name="targetDir">目标目录。</param>
        /// <param name="excludeNames">要跳过的子目录名集合。</param>
        private static void CopyDirectory(string sourceDir, string targetDir, HashSet<string>? excludeNames = null)
        {
            Directory.CreateDirectory(targetDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), true);
            }

            foreach (var dir in Directory.GetDirectories(sourceDir))
            {
                var dirName = Path.GetFileName(dir);
                if (excludeNames != null && excludeNames.Contains(dirName))
                {
                    continue;
                }

                CopyDirectory(dir, Path.Combine(targetDir, dirName), excludeNames);
            }
        }

        /// <summary>
        /// 尽力删除目录。
        /// 功能描述：失败时只记日志，不抛异常。
        /// </summary>
        /// <param name="path">目录路径。</param>
        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch (Exception ex)
            {
                RagLog.WriteLine($"[HttpApi] 清理临时目录失败 {path}: {ex.Message}");
            }
        }
    }
}
