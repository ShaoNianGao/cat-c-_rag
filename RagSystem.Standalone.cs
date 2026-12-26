#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Bridge;
using RagSystem.Web;

namespace RagSystem.Standalone
{
    /// <summary>
    /// 独立程序运行参数。
    /// 功能描述：解析命令行参数与环境变量，决定监听地址/端口、数据目录、配置文件、文档目录、日志文件、
    /// 默认知识库与备份调度；命令行参数优先于环境变量，环境变量优先于内置默认值。
    /// </summary>
    public sealed class RagStandaloneOptions
    {
        /// <summary>Web 服务监听地址。</summary>
        public string Host { get; set; } = "127.0.0.1";

        /// <summary>Web 服务起始监听端口（被占用时自动顺延）。</summary>
        public int Port { get; set; } = 3088;

        /// <summary>知识库数据根目录；为空时取环境变量 RAG_DATA_ROOT，再为空取程序目录下的 rag_data。</summary>
        public string DataRoot { get; set; } = "";

        /// <summary>配置文件路径；为空时取环境变量 RAG_CONFIG_PATH，再为空取数据目录下的 config.json。</summary>
        public string ConfigPath { get; set; } = "";

        /// <summary>页面“文档”视图读取的目录；为空时取程序目录下的 docs。</summary>
        public string DocsDirectory { get; set; } = "";

        /// <summary>RAG 内部日志文件；为空时取程序目录下的 logs/rag.log。</summary>
        public string LogFile { get; set; } = "";

        /// <summary>运行时默认创建的知识库 ID。</summary>
        public string DefaultKnowledgeBase { get; set; } = "数据文档库";

        /// <summary>是否在启动时创建默认知识库。</summary>
        public bool CreateDefaultKnowledgeBase { get; set; } = true;

        /// <summary>是否在配置了 Alist 时启动自动备份调度器。</summary>
        public bool StartBackupScheduler { get; set; } = true;

        /// <summary>是否只显示帮助。</summary>
        public bool ShowHelp { get; set; }

        /// <summary>是否只显示版本号。</summary>
        public bool ShowVersion { get; set; }

        /// <summary>参数解析错误；为 null 表示解析成功。</summary>
        public string? ParseError { get; set; }

        /// <summary>
        /// 应用环境变量覆盖。
        /// 功能描述：CAT_RAG_HOST / CAT_RAG_PORT / CAT_RAG_DATA / CAT_RAG_CONFIG / CAT_RAG_DOCS / CAT_RAG_LOG / CAT_RAG_KB。
        /// </summary>
        public void ApplyEnvironment()
        {
            var host = Environment.GetEnvironmentVariable("CAT_RAG_HOST");
            if (!string.IsNullOrWhiteSpace(host))
            {
                Host = host.Trim();
            }

            var port = Environment.GetEnvironmentVariable("CAT_RAG_PORT");
            if (!string.IsNullOrWhiteSpace(port))
            {
                if (int.TryParse(port.Trim(), out var portValue) && portValue is >= 1 and <= 65535)
                {
                    Port = portValue;
                }
                else
                {
                    ParseError = $"环境变量 CAT_RAG_PORT 不是合法端口：{port}";
                }
            }

            var data = Environment.GetEnvironmentVariable("CAT_RAG_DATA");
            if (!string.IsNullOrWhiteSpace(data))
            {
                DataRoot = data.Trim();
            }

            var config = Environment.GetEnvironmentVariable("CAT_RAG_CONFIG");
            if (!string.IsNullOrWhiteSpace(config))
            {
                ConfigPath = config.Trim();
            }

            var docs = Environment.GetEnvironmentVariable("CAT_RAG_DOCS");
            if (!string.IsNullOrWhiteSpace(docs))
            {
                DocsDirectory = docs.Trim();
            }

            var log = Environment.GetEnvironmentVariable("CAT_RAG_LOG");
            if (!string.IsNullOrWhiteSpace(log))
            {
                LogFile = log.Trim();
            }

            var kb = Environment.GetEnvironmentVariable("CAT_RAG_KB");
            if (!string.IsNullOrWhiteSpace(kb))
            {
                DefaultKnowledgeBase = kb.Trim();
            }
        }

        /// <summary>
        /// 解析命令行参数。
        /// 功能描述：先应用环境变量，再逐个解析参数；支持 --key value 与 --key=value 两种写法。
        /// 未知参数、缺少取值、端口越界都会写入 <see cref="ParseError"/>。
        /// </summary>
        /// <param name="args">命令行参数。</param>
        /// <returns>解析后的运行参数。</returns>
        public static RagStandaloneOptions Parse(string[] args)
        {
            var options = new RagStandaloneOptions();
            options.ApplyEnvironment();

            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                var equals = arg.StartsWith("--", StringComparison.Ordinal) ? arg.IndexOf('=') : -1;
                var key = equals > 0 ? arg[..equals] : arg;
                var inlineValue = equals > 0 ? arg[(equals + 1)..] : null;

                string? TakeValue()
                {
                    if (inlineValue is not null)
                    {
                        return inlineValue;
                    }

                    if (i + 1 < args.Length)
                    {
                        i++;
                        return args[i];
                    }

                    return null;
                }

                switch (key)
                {
                    case "--host":
                    {
                        var value = TakeValue();
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            options.ParseError = "--host 需要一个监听地址";
                            return options;
                        }

                        options.Host = value.Trim();
                        break;
                    }

                    case "--port":
                    {
                        var value = TakeValue();
                        if (!int.TryParse(value, out var port) || port is < 1 or > 65535)
                        {
                            options.ParseError = $"--port 需要 1-65535 之间的端口：{value}";
                            return options;
                        }

                        options.Port = port;
                        break;
                    }

                    case "--data":
                    {
                        var value = TakeValue();
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            options.ParseError = "--data 需要一个目录";
                            return options;
                        }

                        options.DataRoot = value.Trim();
                        break;
                    }

                    case "--config":
                    {
                        var value = TakeValue();
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            options.ParseError = "--config 需要一个文件路径";
                            return options;
                        }

                        options.ConfigPath = value.Trim();
                        break;
                    }

                    case "--docs":
                    {
                        var value = TakeValue();
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            options.ParseError = "--docs 需要一个目录";
                            return options;
                        }

                        options.DocsDirectory = value.Trim();
                        break;
                    }

                    case "--log":
                    {
                        var value = TakeValue();
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            options.ParseError = "--log 需要一个文件路径";
                            return options;
                        }

                        options.LogFile = value.Trim();
                        break;
                    }

                    case "--kb":
                    {
                        var value = TakeValue();
                        if (string.IsNullOrWhiteSpace(value))
                        {
                            options.ParseError = "--kb 需要一个知识库 ID";
                            return options;
                        }

                        options.DefaultKnowledgeBase = value.Trim();
                        break;
                    }

                    case "--mode":
                    {
                        var value = TakeValue();
                        if (!string.Equals(value?.Trim(), "local", StringComparison.OrdinalIgnoreCase))
                        {
                            options.ParseError = $"--mode 只支持 local（独立程序固定为进程内直连）：{value}";
                            return options;
                        }

                        break;
                    }

                    case "--no-default-kb":
                        options.CreateDefaultKnowledgeBase = false;
                        break;

                    case "--no-backup":
                        options.StartBackupScheduler = false;
                        break;

                    case "-h":
                    case "--help":
                        options.ShowHelp = true;
                        break;

                    case "-v":
                    case "--version":
                        options.ShowVersion = true;
                        break;

                    default:
                        options.ParseError = $"未知参数：{arg}";
                        return options;
                }
            }

            return options;
        }

        /// <summary>
        /// 解析数据根目录。
        /// 功能描述：参数 → 环境变量 RAG_DATA_ROOT → 程序目录下的 rag_data。
        /// </summary>
        /// <param name="baseDirectory">程序目录。</param>
        /// <returns>数据根目录完整路径。</returns>
        public string ResolveDataRoot(string baseDirectory)
        {
            if (!string.IsNullOrWhiteSpace(DataRoot))
            {
                return Path.GetFullPath(DataRoot);
            }

            var env = Environment.GetEnvironmentVariable("RAG_DATA_ROOT");
            return string.IsNullOrWhiteSpace(env)
                ? Path.Combine(baseDirectory, "rag_data")
                : Path.GetFullPath(env);
        }

        /// <summary>
        /// 解析配置文件路径。
        /// 功能描述：参数 → 环境变量 RAG_CONFIG_PATH → 数据目录下的 config.json。
        /// </summary>
        /// <param name="baseDirectory">程序目录。</param>
        /// <param name="dataRoot">已解析的数据根目录。</param>
        /// <returns>配置文件完整路径。</returns>
        public string ResolveConfigPath(string baseDirectory, string dataRoot)
        {
            if (!string.IsNullOrWhiteSpace(ConfigPath))
            {
                return Path.GetFullPath(ConfigPath);
            }

            var env = Environment.GetEnvironmentVariable("RAG_CONFIG_PATH");
            return string.IsNullOrWhiteSpace(env)
                ? Path.Combine(dataRoot, "config.json")
                : Path.GetFullPath(env);
        }

        /// <summary>
        /// 解析文档目录。
        /// 功能描述：参数 → 程序目录下的 docs。
        /// </summary>
        /// <param name="baseDirectory">程序目录。</param>
        /// <returns>文档目录完整路径。</returns>
        public string ResolveDocsDirectory(string baseDirectory)
            => string.IsNullOrWhiteSpace(DocsDirectory)
                ? Path.Combine(baseDirectory, "docs")
                : Path.GetFullPath(DocsDirectory);

        /// <summary>
        /// 解析日志文件路径。
        /// 功能描述：参数 → 程序目录下的 logs/rag.log。
        /// </summary>
        /// <param name="baseDirectory">程序目录。</param>
        /// <returns>日志文件完整路径。</returns>
        public string ResolveLogFile(string baseDirectory)
            => string.IsNullOrWhiteSpace(LogFile)
                ? Path.Combine(baseDirectory, "logs", "rag.log")
                : Path.GetFullPath(LogFile);

        /// <summary>
        /// 生成用法说明。
        /// 功能描述：--help 与参数错误时打印；内容与实际支持的参数一一对应。
        /// </summary>
        /// <returns>帮助文本。</returns>
        public static string HelpText() => """
            喵~ c#_rag 独立服务（cat-c-_rag · 本地 RAG 管理台）

            用法：
              cat_rag_server [参数]

            参数：
              --host <地址>      Web 服务监听地址，默认 127.0.0.1（只监听本机）
              --port <端口>      起始监听端口，默认 3088；被占用时自动顺延（最多顺延 19 个端口）
              --data <目录>      知识库数据根目录，默认 <程序目录>/rag_data
              --config <文件>    配置文件路径，默认 <数据目录>/config.json
              --docs <目录>      页面“文档”视图读取的目录，默认 <程序目录>/docs
              --log <文件>       RAG 内部日志文件，默认 <程序目录>/logs/rag.log
              --kb <知识库ID>    运行时默认创建的知识库，默认 数据文档库
              --no-default-kb    不创建默认知识库
              --no-backup        不启动 Alist 自动备份调度器
              --mode local       调用模式；独立程序固定为 local（进程内直连），其他取值会报错
              -h, --help         显示本帮助
              -v, --version      显示版本号

            环境变量（可选，命令行参数优先）：
              CAT_RAG_HOST / CAT_RAG_PORT / CAT_RAG_DATA / CAT_RAG_CONFIG / CAT_RAG_DOCS / CAT_RAG_LOG / CAT_RAG_KB
              RAG_DATA_ROOT / RAG_CONFIG_PATH（cat_rag 原有的数据目录与配置文件环境变量）

            说明：
              · 启动后用浏览器打开打印出来的页面地址即可进入管理页面（无密码登录）。
              · JSON 调用入口：POST <页面地址>api/rag，消息格式 { "action": "...", "request_id": "...", "data": { } }。
              · Dream EDA 可用 `rag mode remote --url <页面地址>` 接入本服务，接口与进程内直连完全一致。
              · Linux 版图片入库与图片检索不可用（依赖 System.Drawing），相关调用返回 IMAGE_UNSUPPORTED_PLATFORM。
            """;
    }

    /// <summary>
    /// cat_rag 独立程序宿主。
    /// 功能描述：把 cat_rag 库包装成可以直接运行的独立服务——初始化 RAG 库（配置、知识库、action 路由）、
    /// 启动自带的 Web 服务（页面 + /api/rag + 辅助接口）、打印页面地址，并一直运行到收到 Ctrl+C。
    /// 独立可执行入口（cat_rag_server）只是这里的一层薄封装，因此宿主逻辑仍然留在 cat_rag 库内。
    /// </summary>
    public static class RagStandaloneHost
    {
        /// <summary>产品名（与上游项目同名）。</summary>
        public const string ProductName = "喵~ c#_rag";

        /// <summary>服务名（写入 /api/status 的 server 字段）。</summary>
        public const string ServerName = "cat-rag";

        /// <summary>独立服务版本号。</summary>
        public const string Version = "1.1.1";

        /// <summary>
        /// 运行独立服务。
        /// 功能描述：解析参数 → 准备目录与默认配置 → 初始化 RAG 库 → 启动 Web 服务 → 打印页面地址 → 等待中断信号 → 关闭。
        /// </summary>
        /// <param name="args">命令行参数。</param>
        /// <param name="output">输出目标（默认控制台）。</param>
        /// <param name="externalCt">外部取消令牌；与 Ctrl+C 合并。</param>
        /// <returns>进程退出码：0 正常，2 参数错误，1 运行期异常。</returns>
        public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken externalCt = default)
        {
            var baseDirectory = AppContext.BaseDirectory;
            var options = RagStandaloneOptions.Parse(args);

            if (options.ShowHelp)
            {
                output.WriteLine(RagStandaloneOptions.HelpText());
                return 0;
            }

            if (options.ShowVersion)
            {
                output.WriteLine($"{ProductName} v{Version}（独立服务）");
                return 0;
            }

            if (options.ParseError is not null)
            {
                output.WriteLine($"参数错误：{options.ParseError}");
                output.WriteLine();
                output.WriteLine(RagStandaloneOptions.HelpText());
                return 2;
            }

            var dataRoot = options.ResolveDataRoot(baseDirectory);
            var configPath = options.ResolveConfigPath(baseDirectory, dataRoot);
            var docsDirectory = options.ResolveDocsDirectory(baseDirectory);
            var logFile = options.ResolveLogFile(baseDirectory);

            try
            {
                Directory.CreateDirectory(dataRoot);
                RagDefaultConfig.EnsureFile(configPath);

                RagBridge.Initialize(new RagHostOptions
                {
                    DataRoot = dataRoot,
                    ConfigPath = configPath,
                    DefaultKnowledgeBaseId = options.CreateDefaultKnowledgeBase ? options.DefaultKnowledgeBase : null,
                    DefaultKnowledgeBaseName = options.DefaultKnowledgeBase,
                    DefaultKnowledgeBaseDescription = "cat_rag 独立程序运行时默认添加的数据文档库",
                    StartBackupScheduler = options.StartBackupScheduler,
                    LogSink = new FileRagLogSink(logFile),
                });

                var backend = new LocalRagWebBackend(
                    ServerName,
                    Version,
                    options.CreateDefaultKnowledgeBase ? options.DefaultKnowledgeBase : null,
                    logFile);

                using var server = new RagWebServer(backend, options.Host, options.Port, docsDirectory);
                server.Start();

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    cts.Cancel();
                };

                PrintStartup(output, server, options, dataRoot, configPath, docsDirectory, logFile);

                try
                {
                    await server.RunAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Ctrl+C 正常结束
                }

                output.WriteLine("服务已停止。");
                RagBridge.Shutdown();
                return 0;
            }
            catch (Exception ex)
            {
                output.WriteLine($"独立服务启动失败：{ex.Message}");
                return 1;
            }
        }

        /// <summary>
        /// 打印启动信息。
        /// 功能描述：打印页面地址、接口地址与各项目录；非 Windows 平台额外提示图片功能不可用。
        /// </summary>
        /// <param name="output">输出目标。</param>
        /// <param name="server">已启动的 Web 服务。</param>
        /// <param name="options">运行参数。</param>
        /// <param name="dataRoot">数据根目录。</param>
        /// <param name="configPath">配置文件路径。</param>
        /// <param name="docsDirectory">文档目录。</param>
        /// <param name="logFile">日志文件路径。</param>
        private static void PrintStartup(
            TextWriter output,
            RagWebServer server,
            RagStandaloneOptions options,
            string dataRoot,
            string configPath,
            string docsDirectory,
            string logFile)
        {
            output.WriteLine($"{ProductName} v{Version} · 独立服务已启动");
            output.WriteLine($"Web 页面 {server.Url}");
            output.WriteLine($"接口地址 {server.ApiUrl}");
            output.WriteLine($"调用方式 进程内直连（local）");
            output.WriteLine($"数据目录 {dataRoot}");
            output.WriteLine($"配置文件 {configPath}");
            output.WriteLine($"文档目录 {docsDirectory}");
            output.WriteLine($"内部日志 {logFile}");
            output.WriteLine($"默认知识库 {(options.CreateDefaultKnowledgeBase ? options.DefaultKnowledgeBase : "（不创建）")}");

            if (!OperatingSystem.IsWindows())
            {
                output.WriteLine("提示 当前平台不是 Windows：图片入库与图片检索不可用（IMAGE_UNSUPPORTED_PLATFORM）");
            }

            output.WriteLine("按 Ctrl+C 停止服务。");
        }
    }
}
