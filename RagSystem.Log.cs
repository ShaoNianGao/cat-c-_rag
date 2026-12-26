#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace RagSystem
{
    /// <summary>
    /// RAG 内部日志出口接口。
    /// 功能描述：cat_rag 内部所有日志都经由 <see cref="RagLog"/> 写出，宿主程序决定日志去哪里
    /// （文件、内存环形缓冲或直接丢弃）。默认使用 <see cref="NullRagLogSink"/>，即不向任何控制台输出，
    /// 满足“Dream EDA 运行期间不输出 RAG 内部日志”的要求。
    /// </summary>
    public interface IRagLogSink
    {
        /// <summary>
        /// 写出一行日志（已含时间戳，不含换行）。
        /// 功能描述：由 <see cref="RagLog"/> 调用；实现必须是线程安全的。
        /// </summary>
        /// <param name="line">日志行文本。</param>
        void Write(string line);
    }

    /// <summary>
    /// 空日志出口。
    /// 功能描述：丢弃所有日志，用于宿主不希望记录 RAG 内部日志的场景。
    /// </summary>
    public sealed class NullRagLogSink : IRagLogSink
    {
        /// <summary>全局唯一实例。</summary>
        public static readonly NullRagLogSink Instance = new();

        /// <summary>
        /// 丢弃一行日志。
        /// 功能描述：什么都不做。
        /// </summary>
        /// <param name="line">日志行文本。</param>
        public void Write(string line)
        {
        }
    }

    /// <summary>
    /// 内存环形日志出口。
    /// 功能描述：保留最近 N 行日志，供 Web 页面“系统日志”面板或测试断言读取；不写磁盘。
    /// </summary>
    public sealed class MemoryRagLogSink : IRagLogSink
    {
        /// <summary>环形缓冲区。</summary>
        private readonly Queue<string> _lines;

        /// <summary>最大保留行数。</summary>
        private readonly int _capacity;

        /// <summary>写锁，保证多线程安全。</summary>
        private readonly object _lock = new();

        /// <summary>
        /// 构造内存日志出口。
        /// 功能描述：指定最多保留多少行日志，超出后丢弃最旧的行。
        /// </summary>
        /// <param name="capacity">最大保留行数（至少 1）。</param>
        public MemoryRagLogSink(int capacity = 500)
        {
            _capacity = Math.Max(1, capacity);
            _lines = new Queue<string>(_capacity);
        }

        /// <summary>
        /// 写入一行日志。
        /// 功能描述：超过容量时淘汰最旧的一行。
        /// </summary>
        /// <param name="line">日志行文本。</param>
        public void Write(string line)
        {
            lock (_lock)
            {
                _lines.Enqueue(line);
                while (_lines.Count > _capacity)
                {
                    _lines.Dequeue();
                }
            }
        }

        /// <summary>
        /// 读取最近若干行日志。
        /// 功能描述：按时间顺序返回最后 max 行；max 大于实际行数时返回全部。
        /// </summary>
        /// <param name="max">最多返回的行数。</param>
        /// <returns>日志行列表（从旧到新）。</returns>
        public IReadOnlyList<string> Tail(int max)
        {
            lock (_lock)
            {
                var all = new List<string>(_lines);
                if (max <= 0 || all.Count <= max)
                {
                    return all;
                }

                return all.GetRange(all.Count - max, max);
            }
        }

        /// <summary>
        /// 清空缓冲区。
        /// 功能描述：丢弃全部已记录的日志行。
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _lines.Clear();
            }
        }
    }

    /// <summary>
    /// 文件日志出口。
    /// 功能描述：把 RAG 内部日志追加写入 UTF-8 文件；单文件超过上限后自动轮转为 .1 备份，避免日志无限增长。
    /// 写入失败时静默忽略（日志不能反过来影响主流程）。
    /// </summary>
    public sealed class FileRagLogSink : IRagLogSink
    {
        /// <summary>日志文件完整路径。</summary>
        private readonly string _path;

        /// <summary>单文件大小上限（字节）。</summary>
        private readonly long _maxBytes;

        /// <summary>写锁，保证多线程安全。</summary>
        private readonly object _lock = new();

        /// <summary>
        /// 构造文件日志出口。
        /// 功能描述：保存日志路径与轮转阈值；目录不存在时在首次写入时创建。
        /// </summary>
        /// <param name="path">日志文件完整路径。</param>
        /// <param name="maxBytes">单文件大小上限（字节），默认 8MB。</param>
        public FileRagLogSink(string path, long maxBytes = 8L * 1024 * 1024)
        {
            _path = path;
            _maxBytes = Math.Max(64 * 1024, maxBytes);
        }

        /// <summary>日志文件完整路径。</summary>
        public string Path => _path;

        /// <summary>
        /// 写入一行日志。
        /// 功能描述：追加一行并换行；超过大小上限时先把旧文件改名为 .1 再新建；任何 IO 异常都被吞掉。
        /// </summary>
        /// <param name="line">日志行文本。</param>
        public void Write(string line)
        {
            lock (_lock)
            {
                try
                {
                    var dir = System.IO.Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var info = new FileInfo(_path);
                    if (info.Exists && info.Length >= _maxBytes)
                    {
                        var backup = _path + ".1";
                        if (File.Exists(backup))
                        {
                            File.Delete(backup);
                        }

                        File.Move(_path, backup);
                    }

                    File.AppendAllText(_path, line + Environment.NewLine, new UTF8Encoding(false));
                }
                catch (IOException)
                {
                    // 日志写入失败不影响主流程
                }
                catch (UnauthorizedAccessException)
                {
                    // 无权限时同样不影响主流程
                }
            }
        }
    }

    /// <summary>
    /// 组合日志出口。
    /// 功能描述：把同一行日志依次转发给多个出口（例如同时写文件与内存缓冲）。
    /// </summary>
    public sealed class CompositeRagLogSink : IRagLogSink
    {
        /// <summary>子出口列表。</summary>
        private readonly IReadOnlyList<IRagLogSink> _sinks;

        /// <summary>
        /// 构造组合日志出口。
        /// 功能描述：按给定顺序把日志转发给每个子出口。
        /// </summary>
        /// <param name="sinks">子出口列表。</param>
        public CompositeRagLogSink(params IRagLogSink[] sinks)
        {
            _sinks = sinks ?? Array.Empty<IRagLogSink>();
        }

        /// <summary>
        /// 写入一行日志。
        /// 功能描述：依次调用每个子出口；单个子出口抛异常时忽略，保证其余出口仍能收到。
        /// </summary>
        /// <param name="line">日志行文本。</param>
        public void Write(string line)
        {
            foreach (var sink in _sinks)
            {
                try
                {
                    sink.Write(line);
                }
                catch (Exception)
                {
                    // 子出口异常不影响其他出口
                }
            }
        }
    }

    /// <summary>
    /// RAG 内部日志总入口。
    /// 功能描述：cat_rag 的所有内部日志（原先散落的 Console.WriteLine / CuteLog）统一改走这里。
    /// 默认出口为空（不输出）；宿主通过 <see cref="Configure"/> 注入文件/内存出口。
    /// 同时始终保留一份最近日志的内存缓冲，便于 Web 页面与测试读取。
    /// </summary>
    public static class RagLog
    {
        /// <summary>当前日志出口；默认丢弃。</summary>
        private static IRagLogSink _sink = NullRagLogSink.Instance;

        /// <summary>最近日志的内存缓冲（固定 500 行）。</summary>
        private static readonly MemoryRagLogSink RecentBuffer = new(500);

        /// <summary>配置锁。</summary>
        private static readonly object Gate = new();

        /// <summary>
        /// 当前日志出口。
        /// 功能描述：供宿主判断日志是否已被接管。
        /// </summary>
        public static IRagLogSink Sink
        {
            get { lock (Gate) { return _sink; } }
        }

        /// <summary>
        /// 是否已有非空出口。
        /// 功能描述：宿主据此判断 RAG 日志是否会被写到某个地方。
        /// </summary>
        public static bool Enabled => !ReferenceEquals(Sink, NullRagLogSink.Instance);

        /// <summary>
        /// 配置日志出口。
        /// 功能描述：宿主启动 RAG 前调用；传 null 表示恢复为丢弃。
        /// </summary>
        /// <param name="sink">日志出口；为 null 时使用空出口。</param>
        public static void Configure(IRagLogSink? sink)
        {
            lock (Gate)
            {
                _sink = sink ?? NullRagLogSink.Instance;
            }
        }

        /// <summary>
        /// 写出一行日志。
        /// 功能描述：自动加时间戳，写入当前出口与最近日志缓冲；任何出口异常都不向外抛。
        /// </summary>
        /// <param name="message">日志正文。</param>
        public static void WriteLine(string message = "")
        {
            var line = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message;
            try
            {
                RecentBuffer.Write(line);
                Sink.Write(line);
            }
            catch (Exception)
            {
                // 日志失败不影响主流程
            }
        }

        /// <summary>
        /// 以 String.Format 风格写出一行日志。
        /// 功能描述：格式化失败时退回输出原始格式串，避免日志本身抛异常。
        /// </summary>
        /// <param name="format">格式串。</param>
        /// <param name="args">格式参数。</param>
        public static void WriteLine(string format, params object?[] args)
        {
            string text;
            try
            {
                text = args is { Length: > 0 } ? string.Format(CultureInfo.InvariantCulture, format, args) : format;
            }
            catch (FormatException)
            {
                text = format;
            }

            WriteLine(text);
        }

        /// <summary>
        /// 写出一段不带换行的日志。
        /// 功能描述：用于进度条等需要原地刷新的输出；在文件日志中同样按一行记录。
        /// </summary>
        /// <param name="message">日志正文。</param>
        public static void Write(string message) => WriteLine(message);

        /// <summary>
        /// 读取最近若干行日志。
        /// 功能描述：供 Web 页面“系统日志”面板与测试断言使用。
        /// </summary>
        /// <param name="max">最多返回的行数。</param>
        /// <returns>日志行列表（从旧到新）。</returns>
        public static IReadOnlyList<string> Recent(int max = 200) => RecentBuffer.Tail(max);

        /// <summary>
        /// 清空最近日志缓冲。
        /// 功能描述：Web 页面“清空日志”按钮使用。
        /// </summary>
        public static void ClearRecent() => RecentBuffer.Clear();
    }
}
