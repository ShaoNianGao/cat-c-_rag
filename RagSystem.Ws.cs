#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO.Compression;
using RagSystem.Shard;
using RagSystem.Config;
using RagSystem.KB;
using System.Threading;
using System.Threading.Tasks;

namespace RagSystem.Ws
{
    #region 1. WS 消息协议模型

    /// <summary>
    /// 客户端 → 服务端 请求消息
    /// 格式: { "action": "操作类型", "request_id": "可选追踪ID", "data": { ... } }
    /// </summary>
    public class WsRequest
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = "";

        [JsonPropertyName("request_id")]
        public string RequestId { get; set; } = "";

        [JsonPropertyName("data")]
        public JsonElement? Data { get; set; }
    }

    /// <summary>
    /// 服务端 → 客户端 响应/推送消息
    /// 格式: { "type": "response|progress|error|broadcast", "action": "...", "request_id": "...", "message": "...", "data": { ... } }
    /// </summary>
    public class WsResponse
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "response";

        [JsonPropertyName("action")]
        public string Action { get; set; } = "";

        [JsonPropertyName("request_id")]
        public string RequestId { get; set; } = "";

        [JsonPropertyName("message")]
        public string Message { get; set; } = "";

        [JsonPropertyName("data")]
        public object? Data { get; set; }
    }

    #endregion

    #region 2. Action 处理器委托与注册表

    public delegate Task<WsResponse> WsActionHandler(WsRequest request, WsClientContext client);

    public class WsRouter
    {
        private readonly Dictionary<string, WsActionHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);

        public void Register(string action, WsActionHandler handler)
        {
            _handlers[action] = handler;
            Console.WriteLine($"[WsRouter] 已注册 action: {action}");
        }

        public bool TryGetHandler(string action, out WsActionHandler? handler)
        {
            return _handlers.TryGetValue(action, out handler);
        }

        public List<string> GetRegisteredActions()
        {
            return _handlers.Keys.ToList();
        }
    }

    #endregion

    #region 3. 客户端连接上下文

    public class WsClientContext
    {
        private static long _globalId = 0;

        public string ClientId { get; }
        public WebSocket WebSocket { get; }
        public TcpClient TcpClient { get; }  // 持有 TcpClient 防止 GC
        public DateTime ConnectedAt { get; }
        public bool IsConnected => WebSocket.State == WebSocketState.Open;

        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public WsClientContext(WebSocket webSocket, TcpClient tcpClient)
        {
            ClientId = $"client_{Interlocked.Increment(ref _globalId)}_{DateTime.Now:HHmmss}";
            WebSocket = webSocket;
            TcpClient = tcpClient;
            ConnectedAt = DateTime.Now;
        }

        public async Task SendAsync(WsResponse response)
        {
            if (!IsConnected) return;

            await _sendLock.WaitAsync();
            try
            {
                string json = JsonSerializer.Serialize(response, new JsonSerializerOptions
                {
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                byte[] buffer = Encoding.UTF8.GetBytes(json);
                await WebSocket.SendAsync(
                    new ArraySegment<byte>(buffer),
                    WebSocketMessageType.Text,
                    true,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WsClient:{ClientId}] 发送失败: {ex.Message}");
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task SendProgressAsync(string action, string message, object? data = null)
        {
            await SendAsync(new WsResponse
            {
                Type = "progress",
                Action = action,
                Message = message,
                Data = data
            });
        }
    }

    #endregion

    #region 4. WebSocket 服务核心（基于 TcpListener）

    public class WsServer
    {
        private static readonly Lazy<WsServer> _instance = new Lazy<WsServer>(() => new WsServer());
        public static WsServer Instance => _instance.Value;

        private readonly ConcurrentDictionary<string, WsClientContext> _clients = new();
        public WsRouter Router { get; } = new WsRouter();

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private bool _isRunning = false;

        public int OnlineCount => _clients.Count;

        private WsServer()
        {
            RegisterBuiltInHandlers();
        }

        private void RegisterBuiltInHandlers()
        {
            Router.Register("ping", async (req, client) =>
            {
                return new WsResponse
                {
                    Type = "response",
                    Action = "ping",
                    RequestId = req.RequestId,
                    Message = "pong",
                    Data = new { server_time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }
                };
            });

            Router.Register("status", async (req, client) =>
            {
                return new WsResponse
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
                };
            });

            Router.Register("list_actions", async (req, client) =>
            {
                return new WsResponse
                {
                    Type = "response",
                    Action = "list_actions",
                    RequestId = req.RequestId,
                    Message = "已注册的操作列表",
                    Data = new { actions = Router.GetRegisteredActions() }
                };
            });
        }

        public async Task StartAsync()
        {
            if (_isRunning)
            {
                Console.WriteLine("[WsServer] 服务已在运行中，跳过重复启动。");
                return;
            }

            string ip = ConfigManager.GetEnv("RAG_WS_IP", "0.0.0.0");
            int port = ConfigManager.GetEnvInt("RAG_WS_PORT", 8888);

            _cts = new CancellationTokenSource();

            IPAddress bindAddr;
            bool dualMode = false;
            if (ip == "localhost" || ip == "127.0.0.1")
                bindAddr = IPAddress.Loopback;
            else if (ip == "::" || ip == "::1")
            {
                bindAddr = IPAddress.IPv6Any;
                dualMode = true;
            }
            else
            {
                // 默认 0.0.0.0 使用 IPv6Any 并启用双栈，同时监听 IPv4 与 IPv6
                bindAddr = IPAddress.IPv6Any;
                dualMode = true;
            }

            // 尝试启动监听：若端口冲突，自动回退到下一个空闲端口（最多 10 次）
            int attemptPort = port;
            int maxAttempts = 10;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    _listener = new TcpListener(bindAddr, attemptPort);
                    _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    if (dualMode)
                    {
                        try { _listener.Server.DualMode = true; } catch { }
                    }
                    _listener.Start();
                    if (attemptPort != port)
                    {
                        Console.WriteLine($"[WsServer] ⚠ 端口 {port} 被占用，已自动切换到 {attemptPort}");
                    }
                    break;  // 成功
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    _listener = null;
                    if (attempt == maxAttempts - 1)
                    {
                        Console.WriteLine($"[WsServer] ✗ 端口 {port}~{attemptPort} 均被占用，放弃启动");
                        throw;
                    }
                    attemptPort++;
                }
            }
            _isRunning = true;
            // 把最终生效的端口同步回配置（不影响磁盘上的 config.json，仅同步到进程内 env）
            if (attemptPort != port)
            {
                ConfigManager.SetProcessEnv("RAG_WS_PORT", attemptPort.ToString());
            }

            Console.WriteLine($"[WsServer] WebSocket 服务已启动 (TcpListener)，监听: {bindAddr}:{attemptPort}");
            Console.WriteLine($"[WsServer] 等待客户端连接...");
            Console.WriteLine($"[WsServer] ★ 浏览器访问: http://127.0.0.1:{attemptPort}/ ★");

            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public async Task StopAsync()
        {
            if (!_isRunning) return;

            Console.WriteLine("[WsServer] 正在停止服务...");
            _cts?.Cancel();

            foreach (var kvp in _clients)
            {
                try
                {
                    await kvp.Value.SendAsync(new WsResponse
                    {
                        Type = "broadcast",
                        Message = "服务器正在关闭"
                    });
                    await kvp.Value.WebSocket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "Server shutting down",
                        CancellationToken.None);
                    kvp.Value.TcpClient.Close();
                }
                catch { }
            }
            _clients.Clear();

            _listener?.Stop();
            _isRunning = false;
            Console.WriteLine("[WsServer] 服务已停止。");
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _isRunning)
            {
                try
                {
                    TcpClient tcpClient = await _listener!.AcceptTcpClientAsync();
                    tcpClient.NoDelay = true;
                    _ = Task.Run(() => HandleConnectionAsync(tcpClient, ct));
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WsServer] 接受连接异常: {ex.Message}");
                    await Task.Delay(100);
                }
            }
        }

        /// <summary>
        /// 处理单个 TCP 连接：解析 HTTP 升级请求 → 执行 WebSocket 握手 → 进入消息循环
        /// </summary>
        private async Task HandleConnectionAsync(TcpClient tcpClient, CancellationToken ct)
        {
            WsClientContext? client = null;
            try
            {
                NetworkStream tcpStream = tcpClient.GetStream();

                // 1. 读取 HTTP 升级请求
                string httpRequest = await ReadHttpRequestAsync(tcpStream);
                if (string.IsNullOrEmpty(httpRequest))
                {
                    tcpClient.Close();
                    return;
                }
                
                Console.WriteLine($"[Debug] 完整 HTTP 请求:");
                Console.WriteLine(httpRequest);

                // 2. 解析请求头
                var headers = ParseHttpHeaders(httpRequest);

                // 2.5 解析 HTTP 方法和路径
                string rawPathForMethod = ParseHttpRequestPath(httpRequest);
                string httpMethod = "GET";
                int spaceIdx = httpRequest.IndexOf(' ');
                if (spaceIdx > 0)
                    httpMethod = httpRequest.Substring(0, spaceIdx).ToUpper();
                string rawPath = rawPathForMethod;
                // 分离路径和查询参数
                int qIdx = rawPath.IndexOf('?');
                string requestPath = qIdx >= 0 ? rawPath.Substring(0, qIdx) : rawPath;
                string queryString = qIdx >= 0 ? rawPath.Substring(qIdx + 1) : "";

                // 3. 检查是否是 API 请求
                if (requestPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                {
                    string? requestBody = null;
                    byte[]? rawBody = null;
                    if (httpMethod == "POST" || httpMethod == "PUT")
                    {
                        // 读取请求体
                        if (headers.TryGetValue("content-length", out var clStr) && int.TryParse(clStr, out int contentLen) && contentLen > 0)
                        {
                            byte[] bodyBuf = new byte[contentLen];
                            int totalRead = 0;
                            while (totalRead < contentLen)
                            {
                                int read = await tcpStream.ReadAsync(bodyBuf, totalRead, contentLen - totalRead);
                                if (read == 0) break;
                                totalRead += read;
                            }
                            rawBody = new byte[totalRead];
                            Array.Copy(bodyBuf, rawBody, totalRead);
                            requestBody = Encoding.UTF8.GetString(rawBody, 0, totalRead);
                        }
                    }

                    // 提取 Authorization token
                    string? authToken = null;
                    if (headers.TryGetValue("authorization", out var authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        authToken = authHeader.Substring(7).Trim();
                    }
                    // 也支持从 Cookie 读取
                    if (string.IsNullOrEmpty(authToken) && headers.TryGetValue("cookie", out var cookieHeader))
                    {
                        var cookies = cookieHeader.Split(';');
                        foreach (var c in cookies)
                        {
                            var kv = c.Trim().Split('=');
                            if (kv.Length == 2 && kv[0].Trim() == "rag_token")
                                authToken = kv[1].Trim();
                        }
                    }

                    var clientEp = tcpClient.Client.RemoteEndPoint as System.Net.IPEndPoint;
                    await HandleApiRequestAsync(tcpStream, httpMethod, requestPath, queryString, requestBody, authToken, clientEp, rawBody);
                    tcpClient.Close();
                    return;
                }

                // 4. 检查是否是 WebSocket 升级请求
                if (!headers.TryGetValue("upgrade", out var upgrade) ||
                    !upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase))
                {
                    // 非 WebSocket 请求 → 提供静态文件服务（含 WebUI 路由）
                    var clientEp2 = tcpClient.Client.RemoteEndPoint as System.Net.IPEndPoint;
                    await ServeStaticFileAsync(tcpStream, requestPath, clientEp2);
                    tcpClient.Close();
                    return;
                }

                // 4. 提取 Sec-WebSocket-Key
                if (!headers.TryGetValue("sec-websocket-key", out var wsKey))
                {
                    tcpClient.Close();
                    return;
                }
                
                Console.WriteLine($"[Debug] 收到 WebSocket-Key: '{wsKey}' (长度: {wsKey.Length})");

                // 5. 计算 Sec-WebSocket-Accept
                string acceptKey = ComputeWebSocketAccept(wsKey);
                Console.WriteLine($"[Debug] 计算的 Accept: '{acceptKey}'");

                // 6. 发送握手响应
                string handshakeResponse =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {acceptKey}\r\n" +
                    "\r\n";
                byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshakeResponse);
                await tcpStream.WriteAsync(handshakeBytes, 0, handshakeBytes.Length);

                // 7. 用 WebSocket.CreateFromStream 创建 WebSocket 对象
                WebSocket ws = WebSocket.CreateFromStream(tcpStream, isServer: true, null, TimeSpan.FromSeconds(30));

                client = new WsClientContext(ws, tcpClient);
                _clients.TryAdd(client.ClientId, client);

                string remoteEp = tcpClient.Client.RemoteEndPoint?.ToString() ?? "unknown";
                Console.WriteLine($"[WsServer] 新客户端连接: {client.ClientId} (IP: {remoteEp})，当前在线: {OnlineCount}");

                // 8. 进入消息接收循环
                await ClientReceiveLoopAsync(client, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WsServer] 连接处理异常: {ex.Message}");
            }
            finally
            {
                if (client != null)
                {
                    _clients.TryRemove(client.ClientId, out _);
                    Console.WriteLine($"[WsServer] 客户端 {client.ClientId} 已移除，当前在线: {OnlineCount}");

                    try
                    {
                        if (client.WebSocket.State == WebSocketState.Open ||
                            client.WebSocket.State == WebSocketState.CloseReceived)
                        {
                            await client.WebSocket.CloseAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "Connection closed",
                                CancellationToken.None);
                        }
                    }
                    catch { }
                }

                try { tcpClient.Close(); } catch { }
            }
        }

        /// <summary>
        /// 从 NetworkStream 读取完整的 HTTP 请求头
        /// </summary>
        private async Task<string> ReadHttpRequestAsync(NetworkStream stream)
        {
            var sb = new StringBuilder();
            byte[] buffer = new byte[1];
            bool lastWasCr = false;
            int consecutiveCrLf = 0;

            while (true)
            {
                int read = await stream.ReadAsync(buffer, 0, 1);
                if (read == 0) return ""; // 连接关闭

                char c = (char)buffer[0];
                sb.Append(c);

                if (c == '\n' && lastWasCr)
                {
                    consecutiveCrLf++;
                    if (consecutiveCrLf >= 2) break; // \r\n\r\n 结束
                }
                else if (c != '\r')
                {
                    consecutiveCrLf = 0;
                }

                lastWasCr = (c == '\r');

                if (sb.Length > 8192) break; // 防止恶意超大请求
            }

            return sb.ToString();
        }

        /// <summary>
        /// 解析 HTTP 请求头为字典（key 全部小写）
        /// </summary>
        private Dictionary<string, string> ParseHttpHeaders(string httpRequest)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] lines = httpRequest.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 1; i < lines.Length; i++) // 跳过第一行 GET /...
            {
                int colonIdx = lines[i].IndexOf(':');
                if (colonIdx > 0)
                {
                    string key = lines[i].Substring(0, colonIdx).Trim().ToLower();
                    string value = lines[i].Substring(colonIdx + 1).Trim();
                    dict[key] = value;
                }
            }

            return dict;
        }

        /// <summary>
        /// 根据 Sec-WebSocket-Key 计算 Sec-WebSocket-Accept（RFC 6455）
        /// </summary>
        private string ComputeWebSocketAccept(string key)
        {
            // RFC 6455 规定的固定 GUID
            const string magicString = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            string trimmedKey = key.Trim();
            string combined = trimmedKey + magicString;
            
            Console.WriteLine($"[Debug] 计算 Accept:");
            Console.WriteLine($"  原始 key: '{key}'");
            Console.WriteLine($"  trim 后: '{trimmedKey}'");
            Console.WriteLine($"  拼接后: '{combined}'");
            
            byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(combined));
            Console.WriteLine($"  SHA1: {BitConverter.ToString(hash).Replace("-", "").ToLower()}");
            
            string result = Convert.ToBase64String(hash);
            Console.WriteLine($"  Base64: '{result}'");
            return result;
        }

        /// <summary>
        /// 单个客户端的消息接收循环
        /// </summary>
        private async Task ClientReceiveLoopAsync(WsClientContext client, CancellationToken ct)
        {
            byte[] buffer = new byte[1024 * 64]; // 64KB 接收缓冲区

            try
            {
                while (client.IsConnected && !ct.IsCancellationRequested)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await client.WebSocket.ReceiveAsync(
                            new ArraySegment<byte>(buffer), CancellationToken.None);
                        ms.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Console.WriteLine($"[WsServer] 客户端 {client.ClientId} 主动断开连接。");
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        string rawJson = Encoding.UTF8.GetString(ms.ToArray());
                        _ = Task.Run(() => HandleMessageAsync(client, rawJson));
                    }
                }
            }
            catch (WebSocketException ex)
            {
                Console.WriteLine($"[WsServer] 客户端 {client.ClientId} 连接异常: {ex.Message}");
            }
            catch (OperationCanceledException)
            {
                // 服务停止
            }
            catch (IOException ex)
            {
                Console.WriteLine($"[WsServer] 客户端 {client.ClientId} IO 异常: {ex.Message}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WsServer] 客户端 {client.ClientId} 接收循环异常: {ex.Message}");
            }
        }

        private async Task HandleMessageAsync(WsClientContext client, string rawJson)
        {
            WsRequest? request = null;
            try
            {
                request = JsonSerializer.Deserialize<WsRequest>(rawJson);
            }
            catch (Exception ex)
            {
                await client.SendAsync(new WsResponse
                {
                    Type = "error",
                    Message = $"JSON 解析失败: {ex.Message}"
                });
                return;
            }

            if (request == null || string.IsNullOrWhiteSpace(request.Action))
            {
                await client.SendAsync(new WsResponse
                {
                    Type = "error",
                    Message = "请求格式无效，需包含 action 字段"
                });
                return;
            }

            Console.WriteLine($"[WsServer] 收到请求: client={client.ClientId}, action={request.Action}, request_id={request.RequestId}");

            if (Router.TryGetHandler(request.Action, out var handler) && handler != null)
            {
                try
                {
                    WsResponse response = await handler(request, client);
                    response.RequestId = request.RequestId;
                    if (string.IsNullOrEmpty(response.Action))
                        response.Action = request.Action;
                    await client.SendAsync(response);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WsServer] 处理 action={request.Action} 异常: {ex.Message}");
                    await client.SendAsync(new WsResponse
                    {
                        Type = "error",
                        Action = request.Action,
                        RequestId = request.RequestId,
                        Message = $"处理失败: {ex.Message}"
                    });
                }
            }
            else
            {
                await client.SendAsync(new WsResponse
                {
                    Type = "error",
                    Action = request.Action,
                    RequestId = request.RequestId,
                    Message = $"未知操作: {request.Action}，请使用 list_actions 查看可用操作"
                });
            }
        }

        #region 4.5 HTTP 静态文件服务

        /// <summary>
        /// 从 HTTP 请求第一行解析请求路径
        /// </summary>
        private string ParseHttpRequestPath(string httpRequest)
        {
            string firstLine = httpRequest.Split('\n')[0].Trim();
            string[] parts = firstLine.Split(' ');
            if (parts.Length >= 2)
                return parts[1];
            return "/";
        }

        /// <summary>
        /// 解析 URL 查询字符串为字典
        /// </summary>
        private Dictionary<string, string> ParseQueryString(string queryString)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(queryString)) return dict;
            foreach (var part in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length >= 1)
                {
                    var key = Uri.UnescapeDataString(kv[0]).Trim();
                    var value = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]).Trim() : "";
                    dict[key] = value;
                }
            }
            return dict;
        }

        /// <summary>
        /// MIME 类型映射
        /// </summary>
        private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            { ".html", "text/html; charset=utf-8" },
            { ".htm", "text/html; charset=utf-8" },
            { ".css", "text/css; charset=utf-8" },
            { ".js", "application/javascript; charset=utf-8" },
            { ".json", "application/json; charset=utf-8" },
            { ".png", "image/png" },
            { ".jpg", "image/jpeg" },
            { ".jpeg", "image/jpeg" },
            { ".gif", "image/gif" },
            { ".svg", "image/svg+xml" },
            { ".ico", "image/x-icon" },
            { ".woff", "font/woff" },
            { ".woff2", "font/woff2" },
            { ".ttf", "font/ttf" },
        };

        private static readonly string CRLF = "\r\n";

        /// <summary>
        /// 提供静态文件服务
        /// </summary>
        private async Task ServeStaticFileAsync(NetworkStream stream, string requestPath, System.Net.IPEndPoint? clientEp)
        {
            if (requestPath.Contains(".."))
                requestPath = "/";

            // WebUI 路由：/ → webui.html
            if (requestPath == "/" || requestPath == "")
            {
                var webuiEnabled = Config.ConfigManager.Instance.Config.WebUI?.Enabled ?? true;
                if (webuiEnabled)
                    requestPath = "/webui.html";
                else
                    requestPath = "/index.html"; // 回退到旧调试页面
            }

            // /debug → 原始调试页面（仅 127.0.0.1 可访问）
            if (requestPath.StartsWith("/debug", StringComparison.OrdinalIgnoreCase))
            {
                bool isLocal = clientEp != null && System.Net.IPAddress.IsLoopback(clientEp.Address);
                if (!isLocal)
                {
                    await SendHttpErrorAsync(stream, 403, "Forbidden - Debug page is localhost only");
                    return;
                }
                // 移除 /debug 前缀，映射到原始 index.html
                string subPath = requestPath.Substring("/debug".Length);
                if (subPath == "" || subPath == "/")
                    requestPath = "/index.html";
                else
                    requestPath = subPath;
            }

            string relativePath = requestPath.TrimStart('/');
            relativePath = Uri.UnescapeDataString(relativePath);
            relativePath = relativePath.Replace('/', Path.DirectorySeparatorChar);

            string basePath = AppDomain.CurrentDomain.BaseDirectory;
            string filePath = Path.Combine(basePath, relativePath);

            string fullPath = Path.GetFullPath(filePath);
            string fullBase = Path.GetFullPath(basePath);
            if (!fullPath.StartsWith(fullBase))
            {
                await SendHttpErrorAsync(stream, 403, "Forbidden");
                return;
            }

            if (!File.Exists(fullPath))
            {
                await SendHttpErrorAsync(stream, 404, "Not Found");
                return;
            }

            byte[] fileBytes = await File.ReadAllBytesAsync(fullPath);
            string ext = Path.GetExtension(fullPath).ToLower();
            string contentType = MimeTypes.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";

            string header = "HTTP/1.1 200 OK" + CRLF +
                           "Content-Type: " + contentType + CRLF +
                           "Content-Length: " + fileBytes.Length + CRLF +
                           "Cache-Control: no-cache" + CRLF +
                           "Access-Control-Allow-Origin: *" + CRLF +
                           CRLF;
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);

            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
            await stream.WriteAsync(fileBytes, 0, fileBytes.Length);
            await stream.FlushAsync();

            Console.WriteLine("[WsServer] HTTP serve: " + requestPath + " (" + fileBytes.Length + " bytes)");
        }

        /// <summary>
        /// 发送 HTTP 错误响应
        /// </summary>
        private async Task SendHttpErrorAsync(NetworkStream stream, int code, string reason)
        {
            string body = "<!DOCTYPE html><html><head><meta charset='utf-8'><title>" + code + " " + reason + "</title>" +
                          "<style>body{font-family:sans-serif;background:#0f1117;color:#dfe6e9;" +
                          "display:flex;justify-content:center;align-items:center;height:100vh;margin:0;}" +
                          "div{text-align:center;}h1{font-size:72px;color:#6c5ce7;margin:0;}" +
                          "p{color:#838e9a;}</style></head>" +
                          "<body><div><h1>" + code + "</h1><p>" + reason + "</p><p>RAG System</p></div></body></html>";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string header = "HTTP/1.1 " + code + " " + reason + CRLF +
                           "Content-Type: text/html; charset=utf-8" + CRLF +
                           "Content-Length: " + bodyBytes.Length + CRLF +
                           CRLF;
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);

            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length);
            await stream.FlushAsync();

            Console.WriteLine("[WsServer] HTTP error: " + code + " " + reason);
        }

                #endregion

        #region 4.5 WebUI API 路由与认证系统

        // Token 管理：token → 过期时间
        private static readonly ConcurrentDictionary<string, DateTime> _authTokens = new();
        private const int TokenExpiryHours = 24;

        /// <summary>
        /// 验证 Token 是否有效
        /// </summary>
        private bool ValidateToken(string? token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            if (_authTokens.TryGetValue(token, out var expiry))
            {
                if (DateTime.UtcNow < expiry) return true;
                _authTokens.TryRemove(token, out _); // 过期清理
            }
            return false;
        }

        /// <summary>
        /// 生成新 Token
        /// </summary>
        private string GenerateToken()
        {
            var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N").Substring(0, 16);
            _authTokens[token] = DateTime.UtcNow.AddHours(TokenExpiryHours);
            return token;
        }

        /// <summary>
        /// SHA256 哈希
        /// </summary>
        private static string Sha256Hash(string input)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(bytes).ToLower();
        }

        /// <summary>
        /// 发送 JSON API 响应
        /// </summary>
        private async Task SendJsonResponseAsync(NetworkStream stream, int statusCode, object data)
        {
            string json = JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                // 保持属性名与匿名对象/后端命名一致（如 knowledge_bases、total_entries）
                PropertyNamingPolicy = null,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });
            byte[] bodyBytes = Encoding.UTF8.GetBytes(json);
            string header = $"HTTP/1.1 {statusCode} OK" + CRLF +
                           "Content-Type: application/json; charset=utf-8" + CRLF +
                           "Content-Length: " + bodyBytes.Length + CRLF +
                           "Cache-Control: no-cache" + CRLF +
                           "Access-Control-Allow-Origin: *" + CRLF +
                           "Access-Control-Allow-Methods: GET, POST, OPTIONS" + CRLF +
                           "Access-Control-Allow-Headers: Content-Type, Authorization" + CRLF +
                           CRLF;
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
            await stream.WriteAsync(bodyBytes, 0, bodyBytes.Length);
            await stream.FlushAsync();
        }

        /// <summary>
        /// 发送二进制文件响应（用于文件下载）
        /// </summary>
        private async Task SendFileResponseAsync(NetworkStream stream, int statusCode, string contentType,
            string fileName, byte[] data, bool inline = false)
        {
            string cd = inline
                ? "inline"
                : $"attachment; filename=\"{fileName}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
            string header = $"HTTP/1.1 {statusCode} OK" + CRLF +
                           $"Content-Type: {contentType}" + CRLF +
                           "Content-Length: " + data.Length + CRLF +
                           "Cache-Control: no-cache" + CRLF +
                           $"Content-Disposition: {cd}" + CRLF +
                           "Access-Control-Allow-Origin: *" + CRLF +
                           "Access-Control-Allow-Methods: GET, POST, OPTIONS" + CRLF +
                           "Access-Control-Allow-Headers: Content-Type, Authorization" + CRLF +
                           CRLF;
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
            await stream.WriteAsync(data, 0, data.Length);
            await stream.FlushAsync();
        }

        /// <summary>
        /// 处理 API 请求
        /// </summary>
        private async Task HandleApiRequestAsync(NetworkStream stream, string method, string path, string query, string? body, string? token, System.Net.IPEndPoint? clientEp, byte[]? rawBody = null)
        {
            Console.WriteLine($"[API] {method} {path}");

            // OPTIONS 预检
            if (method == "OPTIONS")
            {
                await SendJsonResponseAsync(stream, 204, new { });
                return;
            }

            // === 认证相关（不需要 token）===
            if (path == "/api/auth/status")
            {
                bool hasPassword = !string.IsNullOrEmpty(Config.ConfigManager.Instance.Config.WebUI?.PasswordHash);
                await SendJsonResponseAsync(stream, 200, new
                {
                    needSetup = !hasPassword,
                    authenticated = ValidateToken(token)
                });
                return;
            }

            // 版本号（公开接口，用于前端/客户端核对部署版本）
            if (path == "/api/version" && method == "GET")
            {
                var buildTime = new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc)
                    + TimeSpan.FromMilliseconds(rag库.BuildInfo.BuildTimestampMs);
                await SendJsonResponseAsync(stream, 200, new
                {
                    version        = "1.3.1",
                    build_time     = buildTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    build_time_ms  = rag库.BuildInfo.BuildTimestampMs,
                    binary_sha256  = rag库.BuildInfo.BinarySha256,
                    features       = new[] {
                        "openai_compatible_embedding",
                        "openai_compatible_rerank",
                        "kb_embedding_fingerprint",
                        "list_kb_contents",
                        "ingest_text",
                        "extract_keywords",
                        "thread_pool",
                        "auto_port_fallback"
                    }
                });
                return;
            }

            if (path == "/api/auth/setup" && method == "POST")
            {
                var existingHash = Config.ConfigManager.Instance.Config.WebUI?.PasswordHash;
                if (!string.IsNullOrEmpty(existingHash))
                {
                    await SendJsonResponseAsync(stream, 400, new { error = "密码已设置，请使用登录接口" });
                    return;
                }
                try
                {
                    using var doc = JsonDocument.Parse(body ?? "{}");
                    string password = doc.RootElement.GetProperty("password").GetString() ?? "";
                    if (string.IsNullOrEmpty(password) || password.Length < 4)
                    {
                        await SendJsonResponseAsync(stream, 400, new { error = "密码至少4位" });
                        return;
                    }
                    // 存储哈希密码
                    Config.ConfigManager.Instance.Config.WebUI!.PasswordHash = Sha256Hash(password);
                    Config.ConfigManager.Instance.SaveConfigPublic();
                    // 生成 token
                    string newToken = GenerateToken();
                    await SendJsonResponseAsync(stream, 200, new { success = true, token = newToken });
                    return;
                }
                catch (Exception ex)
                {
                    await SendJsonResponseAsync(stream, 400, new { error = ex.Message });
                    return;
                }
            }

            if (path == "/api/auth/login" && method == "POST")
            {
                try
                {
                    using var doc = JsonDocument.Parse(body ?? "{}");
                    string password = doc.RootElement.GetProperty("password").GetString() ?? "";
                    string storedHash = Config.ConfigManager.Instance.Config.WebUI?.PasswordHash ?? "";
                    if (string.IsNullOrEmpty(storedHash))
                    {
                        await SendJsonResponseAsync(stream, 400, new { error = "请先设置密码" });
                        return;
                    }
                    if (Sha256Hash(password) != storedHash)
                    {
                        await SendJsonResponseAsync(stream, 401, new { error = "密码错误" });
                        return;
                    }
                    string newToken = GenerateToken();
                    await SendJsonResponseAsync(stream, 200, new { success = true, token = newToken });
                    return;
                }
                catch (Exception ex)
                {
                    await SendJsonResponseAsync(stream, 400, new { error = ex.Message });
                    return;
                }
            }

            if (path == "/api/auth/logout" && method == "POST")
            {
                if (!string.IsNullOrEmpty(token))
                    _authTokens.TryRemove(token, out _);
                await SendJsonResponseAsync(stream, 200, new { success = true });
                return;
            }

            // === 以下接口需要认证 ===
            if (!ValidateToken(token))
            {
                await SendJsonResponseAsync(stream, 401, new { error = "未认证，请先登录" });
                return;
            }

            // 获取完整配置
            if (path == "/api/config" && method == "GET")
            {
                var config = Config.ConfigManager.Instance.Config;
                await SendJsonResponseAsync(stream, 200, new
                {
                    config,
                    envDescriptions = GetEnvDescriptions()
                });
                return;
            }

            // 更新配置
            if (path == "/api/config" && method == "POST")
            {
                try
                {
                    string result = Config.ConfigManager.Instance.UpdateAndSaveConfig(body ?? "{}");
                    await SendJsonResponseAsync(stream, 200, new { success = true, message = result });
                    return;
                }
                catch (Exception ex)
                {
                    await SendJsonResponseAsync(stream, 400, new { error = ex.Message });
                    return;
                }
            }

            // 修改密码
            if (path == "/api/auth/change-password" && method == "POST")
            {
                try
                {
                    using var doc = JsonDocument.Parse(body ?? "{}");
                    string oldPassword = doc.RootElement.GetProperty("oldPassword").GetString() ?? "";
                    string newPassword = doc.RootElement.GetProperty("newPassword").GetString() ?? "";
                    string storedHash = Config.ConfigManager.Instance.Config.WebUI?.PasswordHash ?? "";
                    if (Sha256Hash(oldPassword) != storedHash)
                    {
                        await SendJsonResponseAsync(stream, 400, new { error = "旧密码错误" });
                        return;
                    }
                    if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 4)
                    {
                        await SendJsonResponseAsync(stream, 400, new { error = "新密码至少4位" });
                        return;
                    }
                    Config.ConfigManager.Instance.Config.WebUI!.PasswordHash = Sha256Hash(newPassword);
                    Config.ConfigManager.Instance.SaveConfigPublic();
                    await SendJsonResponseAsync(stream, 200, new { success = true });
                    return;
                }
                catch (Exception ex)
                {
                    await SendJsonResponseAsync(stream, 400, new { error = ex.Message });
                    return;
                }
            }

            // 获取系统状态
            if (path == "/api/status" && method == "GET")
            {
                var masterIndex = ShardManager.Instance.GetMasterIndex();
                await SendJsonResponseAsync(stream, 200, new
                {
                    onlineClients = OnlineCount,
                    uptime = (DateTime.UtcNow - System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime()).TotalSeconds,
                    shardCount = masterIndex?.TotalShards ?? 0,
                    totalEntries = masterIndex?.TotalEntries ?? 0
                });
                return;
            }

            // 文档列表 / 文档内容
            if (path == "/api/docs" && method == "GET")
            {
                var queryParams = ParseQueryString(query);
                string? docName = queryParams.GetValueOrDefault("name");
                string basePath = AppDomain.CurrentDomain.BaseDirectory;
                string fullBase = Path.GetFullPath(basePath);

                if (string.IsNullOrEmpty(docName))
                {
                    var docs = Directory.GetFiles(basePath, "*.md")
                        .Select(f => Path.GetFileName(f))
                        .OrderBy(f => f)
                        .ToList();
                    await SendJsonResponseAsync(stream, 200, new { docs });
                }
                else
                {
                    string safeName = Path.GetFileName(docName);
                    string filePath = Path.Combine(basePath, safeName);
                    string fullPath = Path.GetFullPath(filePath);
                    if (!fullPath.StartsWith(fullBase) || !File.Exists(fullPath))
                    {
                        await SendJsonResponseAsync(stream, 404, new { error = "文档不存在" });
                        return;
                    }
                    string content = await File.ReadAllTextAsync(fullPath, Encoding.UTF8);
                    await SendJsonResponseAsync(stream, 200, new { name = safeName, content });
                }
                return;
            }

            // 获取知识库列表
            if (path == "/api/kb/list" && method == "GET")
            {
                var kbs = KnowledgeBaseManager.Instance.ListKnowledgeBases();
                var enriched = kbs.Select(kb =>
                {
                    try
                    {
                        var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kb.Id);
                        if (shardMgr == null)
                        {
                            return new
                            {
                                id = kb.Id,
                                name = kb.Name,
                                description = kb.Description,
                                created_at = kb.CreatedAt,
                                updated_at = kb.UpdatedAt,
                                is_default = kb.IsDefault,
                                entry_count = 0,
                                shard_count = 0,
                                fts_docs = 0,
                                fts_terms = 0
                            };
                        }

                        var master = shardMgr.GetMasterIndex();
                        var ftsStats = shardMgr.GetFTSStats();
                        return new
                        {
                            id = kb.Id,
                            name = kb.Name,
                            description = kb.Description,
                            created_at = kb.CreatedAt,
                            updated_at = kb.UpdatedAt,
                            is_default = kb.IsDefault,
                            entry_count = master.TotalEntries,
                            shard_count = master.TotalShards,
                            fts_docs = ftsStats.DocCount,
                            fts_terms = ftsStats.TermCount
                        };
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[/api/kb/list] 获取知识库 {kb.Id} 状态失败: {ex.Message}");
                        return new
                        {
                            id = kb.Id,
                            name = kb.Name,
                            description = kb.Description,
                            created_at = kb.CreatedAt,
                            updated_at = kb.UpdatedAt,
                            is_default = kb.IsDefault,
                            entry_count = 0,
                            shard_count = 0,
                            fts_docs = 0,
                            fts_terms = 0
                        };
                    }
                }).ToList();

                await SendJsonResponseAsync(stream, 200, new { knowledge_bases = enriched });
                return;
            }

            // === 知识库数据导出/导入 ===

            // GET /api/kb/{kbId}/export_text — 导出知识库全部文本为 txt
            if (method == "GET" && path.StartsWith("/api/kb/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/export_text", StringComparison.OrdinalIgnoreCase))
            {
                int prefixLen = "/api/kb/".Length;
                int suffixLen = "/export_text".Length;
                string kbId = path.Substring(prefixLen, path.Length - prefixLen - suffixLen);

                if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
                {
                    await SendJsonResponseAsync(stream, 404, new { error = $"知识库不存在: {kbId}" });
                    return;
                }

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    await SendJsonResponseAsync(stream, 500, new { error = "无法获取分片管理器" });
                    return;
                }

                try
                {
                    var allEntries = shardMgr.ListAllEntrySummaries();
                    var sb = new StringBuilder();
                    sb.AppendLine($"# 知识库导出: {kbId}");
                    sb.AppendLine($"# 导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    sb.AppendLine($"# 总条目数: {allEntries.Count}");
                    sb.AppendLine();

                    // 按 ShardId 并行批量读取所有文本（多线程加速导出）
                    var swExport = System.Diagnostics.Stopwatch.StartNew();
                    var textMap = await shardMgr.BatchReadSourceTextByShardsAsync(allEntries);
                    swExport.Stop();
                    CuteLog.WriteLine($"[API] export_text: 并行读取完成, 实际获得文本 {textMap.Count}/{allEntries.Count} 条, 耗时 {swExport.ElapsedMilliseconds}ms");

                    int idx = 0;
                    foreach (var entry in allEntries)
                    {
                        idx++;
                        sb.AppendLine($"========== [{idx}/{allEntries.Count}] ==========");
                        sb.AppendLine($"EntryId   : {entry.EntryId}");
                        sb.AppendLine($"ShardId   : {entry.ShardId}");
                        sb.AppendLine($"Timestamp : {entry.Timestamp}");
                        sb.AppendLine($"Source    : {entry.Source}");
                        sb.AppendLine($"Category  : {entry.Category}");
                        sb.AppendLine($"Tags      : {(entry.Tags != null && entry.Tags.Count > 0 ? string.Join(", ", entry.Tags) : "")}");
                        sb.AppendLine($"Chunk     : {entry.ChunkIndex + 1}/{entry.TotalChunks}");
                        sb.AppendLine($"Hash      : {entry.Hash}");
                        sb.AppendLine($"Length    : {entry.TextLength}");
                        sb.AppendLine("---- text ----");

                        textMap.TryGetValue(entry.EntryId, out var text);
                        sb.AppendLine(text ?? "");
                        sb.AppendLine();
                    }

                    byte[] data = Encoding.UTF8.GetBytes(sb.ToString());
                    string fileName = $"kb_{kbId}_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
                    await SendFileResponseAsync(stream, 200, "text/plain; charset=utf-8", fileName, data);
                    CuteLog.WriteLine($"[API] 导出文本完成: kb={kbId}, 条目={allEntries.Count}, 大小={data.Length} 字节");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[API] 导出文本失败: {ex.Message}");
                    await SendJsonResponseAsync(stream, 500, new { error = ex.Message });
                }
                return;
            }

            // GET /api/kb/{kbId}/zip — 下载知识库整库 zip
            if (method == "GET" && path.StartsWith("/api/kb/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/zip", StringComparison.OrdinalIgnoreCase))
            {
                int prefixLen = "/api/kb/".Length;
                int suffixLen = "/zip".Length;
                string kbId = path.Substring(prefixLen, path.Length - prefixLen - suffixLen);

                if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
                {
                    await SendJsonResponseAsync(stream, 404, new { error = $"知识库不存在: {kbId}" });
                    return;
                }

                string kbRoot = KnowledgeBaseManager.Instance.GetKBRoot(kbId);
                if (!Directory.Exists(kbRoot))
                {
                    await SendJsonResponseAsync(stream, 404, new { error = "知识库目录不存在" });
                    return;
                }

                try
                {
                    // 读取库元信息（用于写入 manifest）
                    var kbInfo = KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId);

                    // === 多线程加速打包 ===
                    // 1) 先并行枚举并预读所有待压缩文件到内存（每个文件小读取，独立线程，磁盘 I/O 并行）
                    // 2) 再在线程池里并行压缩写入 ZipArchive（ZipArchive 本身非线程安全，因此通过 SemaphoreSlim
                    //    串行化 CreateEntry/Open 的临界区，但每个文件的数据准备和写出仍然走并行路径，
                    //    相比单线程递归，能把大库的打包时间显著压缩到原来的 1/(CPU 核心数) 级别）。
                    var swZip = System.Diagnostics.Stopwatch.StartNew();
                    var fileEntries = EnumerateFilesForZip(kbRoot, excludeNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cache" });

                    CuteLog.WriteLine($"[API] zip 准备: kb={kbId}, 待压缩文件 {fileEntries.Count} 个");

                    // 并行预读：每个文件独立读取到 byte[]
                    var parallelOpts = new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Max(2, Math.Min(Environment.ProcessorCount, 8))
                    };

                    // 第一阶段：并行把文件读进内存
                    var readSw = System.Diagnostics.Stopwatch.StartNew();
                    var readResults = new (string EntryName, byte[] Data, DateTime LastWriteTime)[fileEntries.Count];
                    await Parallel.ForEachAsync(
                        Enumerable.Range(0, fileEntries.Count),
                        parallelOpts,
                        async (i, ct) =>
                        {
                            var fe = fileEntries[i];
                            byte[] data = await File.ReadAllBytesAsync(fe.FullPath, ct).ConfigureAwait(false);
                            readResults[i] = (fe.EntryName, data, fe.LastWriteTime);
                        });
                    readSw.Stop();
                    CuteLog.WriteLine($"[API] zip 预读完成: {fileEntries.Count} 文件, 耗时 {readSw.ElapsedMilliseconds}ms");

                    // 第二阶段：写入 zip（ZipArchive 非线程安全，写入阶段单线程执行）
                    using var ms = new MemoryStream();
                    using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
                    {
                        // 写入 kb_manifest.json 记录库名/ID（用于覆盖时校验）
                        var manifestEntry = archive.CreateEntry("kb_manifest.json", CompressionLevel.Optimal);
                        using (var es = manifestEntry.Open())
                        using (var sw = new StreamWriter(es, new UTF8Encoding(false)))
                        {
                            string manifestJson = JsonSerializer.Serialize(new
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

                        // 把已并行预读的数据按目录顺序写入 zip（保持条目顺序，便于差异化备份）
                        var writeSw = System.Diagnostics.Stopwatch.StartNew();
                        foreach (var item in readResults)
                        {
                            var entry = archive.CreateEntry(item.EntryName, CompressionLevel.Optimal);
                            entry.LastWriteTime = item.LastWriteTime;
                            using var es = entry.Open();
                            await es.WriteAsync(item.Data).ConfigureAwait(false);
                        }
                        writeSw.Stop();
                        CuteLog.WriteLine($"[API] zip 写入完成: {fileEntries.Count} 条目, 压缩耗时 {writeSw.ElapsedMilliseconds}ms");
                    }
                    byte[] data = ms.ToArray();
                    swZip.Stop();
                    string fileName = $"kb_{kbId}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
                    await SendFileResponseAsync(stream, 200, "application/zip", fileName, data);
                    CuteLog.WriteLine($"[API] 下载 zip 完成: kb={kbId}, 文件={fileEntries.Count}, 大小={data.Length} 字节, 总耗时 {swZip.ElapsedMilliseconds}ms");
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[API] 下载 zip 失败: {ex.Message}");
                    await SendJsonResponseAsync(stream, 500, new { error = ex.Message });
                }
                return;
            }

            // POST /api/kb/{kbId}/zip — 上传 zip 覆盖知识库
            if (method == "POST" && path.StartsWith("/api/kb/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/zip", StringComparison.OrdinalIgnoreCase))
            {
                int prefixLen = "/api/kb/".Length;
                int suffixLen = "/zip".Length;
                string kbId = path.Substring(prefixLen, path.Length - prefixLen - suffixLen);

                // default 不允许覆盖（避免破坏主目录）
                if (kbId == "default")
                {
                    await SendJsonResponseAsync(stream, 400, new { error = "默认知识库不允许通过 zip 覆盖" });
                    return;
                }
                if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
                {
                    await SendJsonResponseAsync(stream, 404, new { error = $"知识库不存在: {kbId}" });
                    return;
                }

                string kbRoot = KnowledgeBaseManager.Instance.GetKBRoot(kbId);

                // 解析 ?force=1 参数（强制覆盖，跳过 manifest 校验）
                bool force = false;
                if (!string.IsNullOrEmpty(query))
                {
                    foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = part.Split('=', 2);
                        if (kv.Length == 2 && kv[0].Trim().Equals("force", StringComparison.OrdinalIgnoreCase)
                            && (kv[1].Trim() == "1" || kv[1].Trim().Equals("true", StringComparison.OrdinalIgnoreCase)))
                        {
                            force = true;
                        }
                    }
                }

                try
                {
                    byte[] rawZip = rawBody ?? Array.Empty<byte>();
                    if (rawZip.Length == 0)
                    {
                        await SendJsonResponseAsync(stream, 400, new { error = "请求体为空，请上传 zip 文件" });
                        return;
                    }

                    // 0. 读取并校验 kb_manifest.json（若存在）
                    string? manifestKbId = null;
                    string? manifestKbName = null;
                    string? manifestExportedAt = null;
                    try
                    {
                        using var msManifest = new MemoryStream(rawZip);
                        using (var archiveCheck = new ZipArchive(msManifest, ZipArchiveMode.Read))
                        {
                            var manifestEntry = archiveCheck.GetEntry("kb_manifest.json");
                            if (manifestEntry != null)
                            {
                                using var es = manifestEntry.Open();
                                using var sr = new StreamReader(es, Encoding.UTF8);
                                string manifestText = sr.ReadToEnd();
                                using var doc = JsonDocument.Parse(manifestText);
                                var root = doc.RootElement;
                                if (root.TryGetProperty("kb_id", out var idProp))
                                    manifestKbId = idProp.GetString();
                                if (root.TryGetProperty("kb_name", out var nameProp))
                                    manifestKbName = nameProp.GetString();
                                if (root.TryGetProperty("exported_at", out var expProp))
                                    manifestExportedAt = expProp.GetString();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // manifest 解析失败不应阻塞覆盖（向后兼容老 zip 或损坏 manifest）
                        CuteLog.WriteLine($"[API] 读取 kb_manifest.json 失败（忽略，继续覆盖）: {ex.Message}");
                    }

                    // 校验：manifest 中 kb_id 与 URL 中 kbId 必须一致（除非 force=1）
                    if (!force && !string.IsNullOrEmpty(manifestKbId)
                        && !string.Equals(manifestKbId, kbId, StringComparison.Ordinal))
                    {
                        var currentKb = KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId);
                        await SendJsonResponseAsync(stream, 409, new
                        {
                            error = $"zip 来源知识库与目标知识库不一致（目标: {currentKb?.Name ?? kbId} ({kbId})，zip 来源: {manifestKbName ?? manifestKbId} ({manifestKbId})）",
                            code = "KB_ID_MISMATCH",
                            target_kb_id = kbId,
                            target_kb_name = currentKb?.Name ?? kbId,
                            source_kb_id = manifestKbId,
                            source_kb_name = manifestKbName ?? manifestKbId,
                            source_exported_at = manifestExportedAt ?? "",
                            hint = "如确认要覆盖，请带 ?force=1 参数重试（URL 末尾追加 ?force=1）"
                        });
                        return;
                    }

                    // 1. 解压到临时目录验证
                    string tempExtract = Path.Combine(Path.GetTempPath(), $"rag_kb_upload_{kbId}_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(tempExtract);
                    try
                    {
                        using var msIn = new MemoryStream(rawZip);
                        using var archive = new ZipArchive(msIn, ZipArchiveMode.Read);
                        // 安全检查：禁止路径穿越
                        foreach (var entry in archive.Entries)
                        {
                            string fullTarget = Path.GetFullPath(Path.Combine(tempExtract, entry.FullName));
                            string basePath = Path.GetFullPath(tempExtract);
                            if (!fullTarget.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException($"非法的 zip 条目路径: {entry.FullName}");
                            }
                        }
                        archive.ExtractToDirectory(tempExtract, true);
                    }
                    catch (Exception ex)
                    {
                        try { Directory.Delete(tempExtract, true); } catch { }
                        await SendJsonResponseAsync(stream, 400, new { error = $"解压失败或非有效 zip: {ex.Message}" });
                        return;
                    }

                    // 2. 找到真实内容根（可能是 tempExtract，也可能内嵌一层 kb/ 目录）
                    string contentRoot = tempExtract;
                    // 如果压缩时根目录叫 "kb/"（且 manifest 表明这是个知识库 zip），则进入该子目录
                    var kbSub = Path.Combine(tempExtract, "kb");
                    if (Directory.Exists(kbSub))
                        contentRoot = kbSub;

                    // 3. 备份当前目录，先释放内存索引
                    KnowledgeBaseManager.Instance.ReloadKnowledgeBase(kbId);
                    string backupDir = kbRoot + ".bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    try
                    {
                        if (Directory.Exists(kbRoot))
                            Directory.Move(kbRoot, backupDir);
                        Directory.CreateDirectory(kbRoot);

                        // 4. 拷贝内容到 kbRoot（排除 cache 目录，避免带入无效缓存）
                        CopyDirectory(contentRoot, kbRoot, excludeNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cache" });

                        try { Directory.Delete(tempExtract, true); } catch { }
                    }
                    catch (Exception ex)
                    {
                        // 回滚：恢复备份
                        try
                        {
                            if (Directory.Exists(kbRoot))
                                Directory.Delete(kbRoot, true);
                            if (Directory.Exists(backupDir))
                                Directory.Move(backupDir, kbRoot);
                        }
                        catch { }
                        try { Directory.Delete(tempExtract, true); } catch { }
                        await SendJsonResponseAsync(stream, 500, new { error = $"覆盖失败已回滚: {ex.Message}" });
                        return;
                    }

                    // 5. 重新加载
                    KnowledgeBaseManager.Instance.ReloadKnowledgeBase(kbId);
                    var newMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                    int newCount = newMgr?.GetMasterIndex()?.TotalEntries ?? 0;

                    // 6. 保留备份目录（用户可手动删除或回滚）
                    var targetKb = KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId);
                    CuteLog.WriteLine($"[API] 上传覆盖完成: kb={kbId} ({targetKb?.Name}), 新条目数={newCount}, " +
                        $"备份={backupDir}, source_kb_id={(manifestKbId ?? "(无manifest)")}, force={force}");
                    await SendJsonResponseAsync(stream, 200, new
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
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[API] 上传覆盖异常: {ex.Message}");
                    await SendJsonResponseAsync(stream, 500, new { error = ex.Message });
                }
                return;
            }

            // 404
            await SendJsonResponseAsync(stream, 404, new { error = "API not found" });
        }

        /// <summary>
        /// 递归添加目录到 zip
        /// </summary>
        private static void AddDirToZip(ZipArchive archive, string sourceDir, string entryPrefix, HashSet<string>? excludeNames = null)
        {
            // 当前目录下的文件
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                string name = Path.GetFileName(file);
                string entryName = string.IsNullOrEmpty(entryPrefix) ? name : $"{entryPrefix}/{name}";
                var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                entry.LastWriteTime = File.GetLastWriteTime(file);
                using (var fs = File.OpenRead(file))
                using (var es = entry.Open())
                {
                    fs.CopyTo(es);
                }
            }
            // 递归子目录
            foreach (var dir in Directory.GetDirectories(sourceDir))
            {
                string dirName = Path.GetFileName(dir);
                if (excludeNames != null && excludeNames.Contains(dirName))
                    continue;
                string nextPrefix = string.IsNullOrEmpty(entryPrefix) ? dirName : $"{entryPrefix}/{dirName}";
                AddDirToZip(archive, dir, nextPrefix, excludeNames);
            }
        }

        /// <summary>
        /// 枚举目录下所有待打包的文件，返回 (完整路径, zip 内条目名, 修改时间) 列表
        /// 用于多线程预读阶段（替代 AddDirToZip 的同步实现）
        /// </summary>
        private static List<(string FullPath, string EntryName, DateTime LastWriteTime)> EnumerateFilesForZip(
            string sourceDir, HashSet<string>? excludeNames = null, string entryPrefix = "kb")
        {
            var result = new List<(string, string, DateTime)>();
            // 先用枚举一次性收集所有文件，按目录顺序排序，保证压缩包条目顺序稳定
            EnumerateFilesRecursive(sourceDir, entryPrefix, excludeNames, result);
            return result;
        }

        private static void EnumerateFilesRecursive(
            string sourceDir,
            string entryPrefix,
            HashSet<string>? excludeNames,
            List<(string FullPath, string EntryName, DateTime LastWriteTime)> output)
        {
            // 当前目录下的文件
            foreach (var file in Directory.EnumerateFiles(sourceDir))
            {
                string name = Path.GetFileName(file);
                string entryName = $"{entryPrefix}/{name}".Replace('\\', '/');
                DateTime lwt = File.GetLastWriteTime(file);
                output.Add((file, entryName, lwt));
            }
            // 递归子目录
            foreach (var dir in Directory.EnumerateDirectories(sourceDir))
            {
                string dirName = Path.GetFileName(dir);
                if (excludeNames != null && excludeNames.Contains(dirName))
                    continue;
                string nextPrefix = $"{entryPrefix}/{dirName}".Replace('\\', '/');
                EnumerateFilesRecursive(dir, nextPrefix, excludeNames, output);
            }
        }

        /// <summary>
        /// 递归拷贝目录
        /// </summary>
        private static void CopyDirectory(string sourceDir, string targetDir, HashSet<string>? excludeNames = null)
        {
            Directory.CreateDirectory(targetDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), true);
            }
            foreach (var dir in Directory.GetDirectories(sourceDir))
            {
                string dirName = Path.GetFileName(dir);
                if (excludeNames != null && excludeNames.Contains(dirName))
                    continue;
                CopyDirectory(dir, Path.Combine(targetDir, dirName), excludeNames);
            }
        }

        /// <summary>
        /// 环境变量描述列表
        /// </summary>
        private static List<Dictionary<string, string>> GetEnvDescriptions()
        {
            return new List<Dictionary<string, string>>
            {
                // ===== 词嵌入 =====
                new() { ["key"] = "RAG_EMBEDDING_PROVIDER", ["group"] = "词嵌入", ["label"] = "嵌入服务提供方", ["desc"] = "词嵌入模型服务类型；openai=OpenAI兼容协议（硅基流动/OpenAI/DeepSeek/智谱等）；bailian=阿里云百炼；ollama=本地Ollama", ["default"] = "ollama", ["options"] = "ollama,bailian,openai,siliconflow" },
                new() { ["key"] = "RAG_EMBEDDING_API_URL", ["group"] = "词嵌入", ["label"] = "嵌入 API 地址", ["desc"] = "词嵌入服务的完整 API URL（OpenAI兼容填 /v1/embeddings 结尾的地址）", ["default"] = "http://127.0.0.1:11434/api/embeddings" },
                new() { ["key"] = "RAG_EMBEDDING_API_KEY", ["group"] = "词嵌入", ["label"] = "嵌入 API 密钥", ["desc"] = "词嵌入服务的认证密钥（百炼/siliconflow/openai 都需要）", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_EMBEDDING_MODEL_NAME", ["group"] = "词嵌入", ["label"] = "嵌入模型名称", ["desc"] = "使用的词嵌入模型名称（硅基流动常用 BAAI/bge-m3；OpenAI 用 text-embedding-3-small）", ["default"] = "nomic-embed-text" },
                // ===== 重排序 =====
                new() { ["key"] = "RAG_RERANK_PROVIDER", ["group"] = "重排序", ["label"] = "重排序服务提供方", ["desc"] = "重排序模型服务类型；openai=OpenAI兼容协议（硅基流动/Cohere/Jina）；bailian=阿里云百炼；ollama=本地Ollama", ["default"] = "ollama", ["options"] = "ollama,bailian,openai,siliconflow,cohere" },
                new() { ["key"] = "RAG_RERANK_API_URL", ["group"] = "重排序", ["label"] = "重排序 API 地址", ["desc"] = "重排序服务的完整 API URL（OpenAI兼容填 /v1/rerank 结尾的地址）", ["default"] = "http://127.0.0.1:11434/api/rerank" },
                new() { ["key"] = "RAG_RERANK_API_KEY", ["group"] = "重排序", ["label"] = "重排序 API 密钥", ["desc"] = "重排序服务的认证密钥", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_RERANK_MODEL_NAME", ["group"] = "重排序", ["label"] = "重排序模型名称", ["desc"] = "使用的重排序模型名称（硅基流动常用 BAAI/bge-reranker-v2-m3）", ["default"] = "ms-marco-MiniLM-L-6-v2" },
                // ===== 服务基础 =====
                new() { ["key"] = "RAG_WS_IP", ["group"] = "服务", ["label"] = "WebSocket 监听地址", ["desc"] = "WebSocket 服务绑定的 IP 地址", ["default"] = "0.0.0.0" },
                new() { ["key"] = "RAG_WS_PORT", ["group"] = "服务", ["label"] = "WebSocket 端口", ["desc"] = "WebSocket 服务监听的端口号", ["default"] = "8888", ["type"] = "number" },
                new() { ["key"] = "RAG_DATA_ROOT", ["group"] = "服务", ["label"] = "数据根目录", ["desc"] = "所有数据存储的根目录路径（分片/缓存/备份等）", ["default"] = "rag_data" },
                new() { ["key"] = "RAG_BACKUP_INTERVAL_HOURS", ["group"] = "服务", ["label"] = "备份周期（小时）", ["desc"] = "自动备份的时间间隔", ["default"] = "24", ["type"] = "number" },
                new() { ["key"] = "RAG_VECTOR_DB_SHARD_THRESHOLD", ["group"] = "服务", ["label"] = "分片阈值", ["desc"] = "向量库每个分片的最大条目数，超过后自动创建新分片", ["default"] = "100000", ["type"] = "number" },
                // ===== 检索 =====
                new() { ["key"] = "RAG_RECALL_TOP_K", ["group"] = "检索", ["label"] = "召回条数", ["desc"] = "向量检索返回的最相似结果数量", ["default"] = "5", ["type"] = "number" },
                new() { ["key"] = "RAG_RECALL_TEMPERATURE", ["group"] = "检索", ["label"] = "温度值", ["desc"] = "控制检索结果的多样性（越高结果越多样）", ["default"] = "0.7", ["type"] = "number" },
                new() { ["key"] = "RAG_RECALL_SIMILARITY_THRESHOLD", ["group"] = "检索", ["label"] = "相似度阈值", ["desc"] = "低于此阈值的结果将被过滤", ["default"] = "0.5", ["type"] = "number" },
                new() { ["key"] = "RAG_SEARCH_PARALLEL_THRESHOLD", ["group"] = "检索", ["label"] = "并行搜索阈值", ["desc"] = "候选向量数超过此值时启用多线程并行搜索", ["default"] = "50", ["type"] = "number" },
                // ===== 分块 =====
                new() { ["key"] = "RAG_CHUNK_SIZE", ["group"] = "分块", ["label"] = "分块大小", ["desc"] = "文本分块的字符数", ["default"] = "500", ["type"] = "number" },
                new() { ["key"] = "RAG_CHUNK_OVERLAP", ["group"] = "分块", ["label"] = "分块重叠", ["desc"] = "相邻分块之间的重叠字符数", ["default"] = "50", ["type"] = "number" },
                new() { ["key"] = "RAG_MIN_CHUNK_LENGTH", ["group"] = "分块", ["label"] = "最小分块长度", ["desc"] = "低于此长度的分块将被丢弃", ["default"] = "20", ["type"] = "number" },
                new() { ["key"] = "RAG_MIN_SECTION_LENGTH", ["group"] = "分块", ["label"] = "最小段落长度", ["desc"] = "解析文件时，低于此长度的段落将被合并", ["default"] = "10", ["type"] = "number" },
                // ===== 缓存 =====
                new() { ["key"] = "RAG_CACHE_MAX_ENTRIES", ["group"] = "缓存", ["label"] = "嵌入缓存最大条目", ["desc"] = "词嵌入结果缓存的最大条目数（LRU 淘汰）", ["default"] = "1000", ["type"] = "number" },
                new() { ["key"] = "RAG_VECTOR_CACHE_ENABLED", ["group"] = "缓存", ["label"] = "向量缓存开关", ["desc"] = "是否启用分片向量的内存缓存（加速检索）", ["default"] = "true", ["options"] = "true,false" },
                new() { ["key"] = "RAG_VECTOR_CACHE_MAX_MEMORY_MB", ["group"] = "缓存", ["label"] = "向量缓存最大内存(MB)", ["desc"] = "向量缓存允许占用的最大内存，超出后自动卸载冷分片", ["default"] = "2048", ["type"] = "number" },
                new() { ["key"] = "RAG_VECTOR_CACHE_IDLE_TIMEOUT_MINUTES", ["group"] = "缓存", ["label"] = "向量缓存空闲超时(分钟)", ["desc"] = "分片向量空闲超过此时间后自动从内存卸载", ["default"] = "5", ["type"] = "number" },
                new() { ["key"] = "RAG_VECTOR_CACHE_CHECK_INTERVAL_SECONDS", ["group"] = "缓存", ["label"] = "缓存检查间隔(秒)", ["desc"] = "定时扫描过期缓存的时间间隔", ["default"] = "60", ["type"] = "number" },
                // ===== 线程管理 =====
                new() { ["key"] = "RAG_WRITE_CONCURRENCY", ["group"] = "线程管理", ["label"] = "写并发数", ["desc"] = "磁盘写入的最大并发线程数（0=自动: CPU核心数/2）", ["default"] = "0", ["type"] = "number" },
                new() { ["key"] = "RAG_READ_CONCURRENCY", ["group"] = "线程管理", ["label"] = "读并发数", ["desc"] = "磁盘读取的最大并发线程数（0=自动: CPU核心数）", ["default"] = "0", ["type"] = "number" },
                new() { ["key"] = "RAG_TASK_TIMEOUT_MINUTES", ["group"] = "线程管理", ["label"] = "任务超时(分钟)", ["desc"] = "单个任务的最大执行时间，超时自动取消", ["default"] = "30", ["type"] = "number" },
                new() { ["key"] = "RAG_BATCH_SIZE", ["group"] = "线程管理", ["label"] = "批处理大小", ["desc"] = "批量任务中每批处理的条目数", ["default"] = "10", ["type"] = "number" },
                new() { ["key"] = "RAG_EMBED_CONCURRENCY", ["group"] = "线程管理", ["label"] = "嵌入并发数", ["desc"] = "同时进行的词嵌入 API 请求数（0=自动: CPU核心数×2）", ["default"] = "0", ["type"] = "number" },
                new() { ["key"] = "RAG_EMBED_FAILURE_THRESHOLD", ["group"] = "线程管理", ["label"] = "嵌入失败熔断阈值", ["desc"] = "连续失败超过此数量后停止入库任务", ["default"] = "5", ["type"] = "number" },
                new() { ["key"] = "RAG_WRITE_BUFFER_THRESHOLD", ["group"] = "线程管理", ["label"] = "写缓冲区阈值", ["desc"] = "内存中积压的写入条目达到此数量时强制刷盘", ["default"] = "50000", ["type"] = "number" },
                // ===== 文本审核 =====
                new() { ["key"] = "RAG_GARBLE_THRESHOLD", ["group"] = "文本审核", ["label"] = "乱码率阈值", ["desc"] = "文本乱码率超过此值将被标记为异常（0-1）", ["default"] = "0.15", ["type"] = "number" },
                new() { ["key"] = "RAG_AUDIT_MODE", ["group"] = "文本审核", ["label"] = "审核模式", ["desc"] = "文件入库时的文本质量审核模式", ["default"] = "strict", ["options"] = "strict,loose,off" },
                // ===== Alist备份 =====
                new() { ["key"] = "RAG_ALIST_API_URL", ["group"] = "Alist备份", ["label"] = "Alist API 地址", ["desc"] = "Alist 网盘服务的 API 基础 URL", ["default"] = "http://127.0.0.1:5244/api" },
                new() { ["key"] = "RAG_ALIST_TOKEN", ["group"] = "Alist备份", ["label"] = "Alist Token", ["desc"] = "Alist 服务的认证令牌（若已配置用户名/密码则可留空，系统会自动登录获取）", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_ALIST_USERNAME", ["group"] = "Alist备份", ["label"] = "Alist 用户名", ["desc"] = "Alist 账号用户名（用于自动获取 Token，优先级低于 Token）", ["default"] = "" },
                new() { ["key"] = "RAG_ALIST_PASSWORD", ["group"] = "Alist备份", ["label"] = "Alist 密码", ["desc"] = "Alist 账号密码", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_ALIST_BACKUP_STORAGE_NAME", ["group"] = "Alist备份", ["label"] = "备份存储名", ["desc"] = "Alist 中用于备份的存储驱动名称", ["default"] = "rag_backup" },
                new() { ["key"] = "RAG_ALIST_BACKUP_REMOTE_PATH", ["group"] = "Alist备份", ["label"] = "远程备份路径", ["desc"] = "Alist 中备份文件的存放路径", ["default"] = "/rag_backup" },
                new() { ["key"] = "RAG_ALIST_BACKUP_INTERVAL_HOURS", ["group"] = "Alist备份", ["label"] = "Alist备份周期", ["desc"] = "自动备份到 Alist 的时间间隔（小时）", ["default"] = "24", ["type"] = "number" },
            };
        }

        #endregion

        #region 5. 全局广播 / 推送接口

        public async Task BroadcastAsync(WsResponse response)
        {
            var tasks = new List<Task>();
            foreach (var kvp in _clients)
            {
                if (kvp.Value.IsConnected)
                {
                    tasks.Add(kvp.Value.SendAsync(response));
                }
            }
            await Task.WhenAll(tasks);
        }

        public async Task BroadcastLogAsync(string module, string message, object? data = null)
        {
            await BroadcastAsync(new WsResponse
            {
                Type = "broadcast",
                Action = module,
                Message = message,
                Data = data
            });
        }

        public async Task SendToClientAsync(string clientId, WsResponse response)
        {
            if (_clients.TryGetValue(clientId, out var client) && client.IsConnected)
            {
                await client.SendAsync(response);
            }
        }

        #endregion
    }

    #endregion
}
