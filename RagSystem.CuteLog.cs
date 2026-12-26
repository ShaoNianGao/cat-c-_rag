#nullable enable
using System;

namespace RagSystem
{
    /// <summary>
    /// 可爱的日志输出工具 ~ 在日志末尾添加萌萌的后缀喵~
    /// 功能描述：v1.1 起输出改走 <see cref="RagLog"/>，不再直接写控制台；
    /// 宿主未配置日志出口时不会有任何输出（Dream EDA 运行期间不输出 RAG 内部日志）。
    /// </summary>
    public static class CuteLog
    {
        /// <summary>可选的萌系后缀。</summary>
        private static readonly string[] _suffixes = new[]
        {
            " 喵~",
            " qwq",
            " QAQ",
            " aaa~"
        };

        /// <summary>随机数发生器。</summary>
        private static readonly Random _random = new();
        /// <summary>是否附加萌系后缀。</summary>
        private static bool _enabled = true;

        /// <summary>
        /// 是否附加萌系后缀。
        /// 功能描述：关闭后按原文输出。
        /// </summary>
        public static bool Enabled
        {
            get => _enabled;
            set => _enabled = value;
        }

        /// <summary>
        /// 输出带可爱后缀的信息。
        /// 功能描述：写入 RAG 日志出口。
        /// </summary>
        /// <param name="message">消息正文。</param>
        public static void WriteLine(string message)
        {
            if (!_enabled)
            {
                RagLog.WriteLine(message);
                return;
            }

            string suffix = _suffixes[_random.Next(_suffixes.Length)];
            RagLog.WriteLine(message + suffix);
        }

        /// <summary>
        /// 输出带可爱后缀的信息（兼容原带颜色参数的重载）。
        /// 功能描述：日志出口自行决定格式，颜色参数不再使用。
        /// </summary>
        /// <param name="message">消息正文。</param>
        /// <param name="color">颜色（忽略）。</param>
        public static void WriteLine(string message, ConsoleColor color) => WriteLine(message);

        /// <summary>
        /// 格式化输出（String.Format 风格）。
        /// 功能描述：先格式化再按带后缀的方式输出。
        /// </summary>
        /// <param name="format">格式串。</param>
        /// <param name="args">格式参数。</param>
        public static void WriteLine(string format, params object[] args)
        {
            WriteLine(string.Format(format, args));
        }

        /// <summary>
        /// 纯输出，不加后缀（用于需要精确格式的场景）。
        /// 功能描述：写入 RAG 日志出口。
        /// </summary>
        /// <param name="message">消息正文。</param>
        public static void WriteLineRaw(string message) => RagLog.WriteLine(message);
    }
}
  