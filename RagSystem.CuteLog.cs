#nullable enable
using System;

namespace RagSystem
{
    /// <summary>
    /// 可爱的日志输出工具 ~ 在控制台输出末尾添加萌萌的后缀喵~
    /// </summary>
    public static class CuteLog
    {
        private static readonly string[] _suffixes = new[]
        {
            " 喵~",
            " qwq",
            " QAQ",
            " aaa~"
        };

        private static readonly Random _random = new();
        private static bool _enabled = true;

        public static bool Enabled
        {
            get => _enabled;
            set => _enabled = value;
        }

        /// <summary>
        /// 输出带可爱后缀的信息
        /// </summary>
        public static void WriteLine(string message)
        {
            if (!_enabled)
            {
                Console.WriteLine(message);
                return;
            }
            string suffix = _suffixes[_random.Next(_suffixes.Length)];
            Console.WriteLine(message + suffix);
        }

        /// <summary>
        /// 输出带可爱后缀的信息（带颜色）
        /// </summary>
        public static void WriteLine(string message, ConsoleColor color)
        {
            var oldColor = Console.ForegroundColor;
            Console.ForegroundColor = color;
            WriteLine(message);
            Console.ForegroundColor = oldColor;
        }

        /// <summary>
        /// 格式化输出（String.Format 风格）
        /// </summary>
        public static void WriteLine(string format, params object[] args)
        {
            WriteLine(string.Format(format, args));
        }

        /// <summary>
        /// 纯输出，不加后缀（用于需要精确格式的场景）
        /// </summary>
        public static void WriteLineRaw(string message)
        {
            Console.WriteLine(message);
        }
    }
}
  