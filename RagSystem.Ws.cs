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
using RagSystem.Shard;
using RagSystem.Config;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;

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
            if (ip == "localhost" || ip == "127.0.0.1")
                bindAddr = IPAddress.Loopback;
            else if (ip == "::" || ip == "::1")
                bindAddr = IPAddress.IPv6Any;
            else
                bindAddr = IPAddress.Any; // 0.0.0.0

            _listener = new TcpListener(bindAddr, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            _isRunning = true;

            Console.WriteLine($"[WsServer] WebSocket 服务已启动 (TcpListener)，监听: {bindAddr}:{port}");
            Console.WriteLine($"[WsServer] 等待客户端连接...");
            Console.WriteLine($"[WsServer] ★ 浏览器访问: http://127.0.0.1:{port}/ ★");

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
                            requestBody = Encoding.UTF8.GetString(bodyBuf, 0, totalRead);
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
                    await HandleApiRequestAsync(tcpStream, httpMethod, requestPath, queryString, requestBody, authToken, clientEp);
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
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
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
        /// 处理 API 请求
        /// </summary>
        private async Task HandleApiRequestAsync(NetworkStream stream, string method, string path, string query, string? body, string? token, System.Net.IPEndPoint? clientEp)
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

            // 404
            await SendJsonResponseAsync(stream, 404, new { error = "API not found" });
        }

        /// <summary>
        /// 环境变量描述列表
        /// </summary>
        private static List<Dictionary<string, string>> GetEnvDescriptions()
        {
            return new List<Dictionary<string, string>>
            {
                // ===== 词嵌入 =====
                new() { ["key"] = "RAG_EMBEDDING_PROVIDER", ["group"] = "词嵌入", ["label"] = "嵌入服务提供方", ["desc"] = "词嵌入模型服务类型", ["default"] = "ollama", ["options"] = "ollama,bailian" },
                new() { ["key"] = "RAG_EMBEDDING_API_URL", ["group"] = "词嵌入", ["label"] = "嵌入 API 地址", ["desc"] = "词嵌入服务的完整 API URL", ["default"] = "http://127.0.0.1:11434/api/embeddings" },
                new() { ["key"] = "RAG_EMBEDDING_API_KEY", ["group"] = "词嵌入", ["label"] = "嵌入 API 密钥", ["desc"] = "词嵌入服务的认证密钥（百炼需要）", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_EMBEDDING_MODEL_NAME", ["group"] = "词嵌入", ["label"] = "嵌入模型名称", ["desc"] = "使用的词嵌入模型名称", ["default"] = "nomic-embed-text" },
                // ===== 重排序 =====
                new() { ["key"] = "RAG_RERANK_PROVIDER", ["group"] = "重排序", ["label"] = "重排序服务提供方", ["desc"] = "重排序模型服务类型", ["default"] = "ollama", ["options"] = "ollama,bailian" },
                new() { ["key"] = "RAG_RERANK_API_URL", ["group"] = "重排序", ["label"] = "重排序 API 地址", ["desc"] = "重排序服务的完整 API URL", ["default"] = "http://127.0.0.1:11434/api/rerank" },
                new() { ["key"] = "RAG_RERANK_API_KEY", ["group"] = "重排序", ["label"] = "重排序 API 密钥", ["desc"] = "重排序服务的认证密钥", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_RERANK_MODEL_NAME", ["group"] = "重排序", ["label"] = "重排序模型名称", ["desc"] = "使用的重排序模型名称", ["default"] = "ms-marco-MiniLM-L-6-v2" },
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
                new() { ["key"] = "RAG_ALIST_TOKEN", ["group"] = "Alist备份", ["label"] = "Alist Token", ["desc"] = "Alist 服务的认证令牌", ["default"] = "", ["type"] = "password" },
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
