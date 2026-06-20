using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

/// <summary>
/// 纯 .NET 内置库的文档结构化解析器
/// 支持: .docx, .pdf, .txt, .md, .html
/// 无需任何第三方 NuGet 包
/// </summary>
public static class DocumentParser
{
    // ============================
    //  统一入口
    // ============================

    /// <summary>
    /// 根据文件扩展名自动选择解析器，返回结构化段落列表
    /// </summary>
    public static List<DocumentSection> Parse(string filePath)
    {
        var ext = Path.GetExtension(filePath)?.ToLowerInvariant();
        return ext switch
        {
            ".docx" => ParseDocx(filePath),
            ".pdf" => ParsePdf(filePath),
            ".txt" => ParsePlainText(filePath),
            ".md" => ParseMarkdown(filePath),
            ".html" or ".htm" => ParseHtml(filePath),
            _ => ParsePlainText(filePath) // 兜底当纯文本处理
        };
    }

    /// <summary>
    /// 解析并返回纯文本（所有段落拼接）
    /// </summary>
    public static string ParseToText(string filePath)
    {
        var sections = Parse(filePath);
        var sb = new StringBuilder();
        foreach (var s in sections)
        {
            if (!string.IsNullOrWhiteSpace(s.Heading))
                sb.AppendLine(s.Heading);
            sb.AppendLine(s.Content);
            sb.AppendLine();
        }
        return sb.ToString().Trim();
    }

    // ============================
    //  DOCX 解析器（ZIP + XML）
    // ============================

    public static List<DocumentSection> ParseDocx(string filePath)
    {
        var sections = new List<DocumentSection>();

        using var zip = ZipFile.OpenRead(filePath);

        // 读取主文档
        var docEntry = zip.GetEntry("word/document.xml");
        if (docEntry == null)
            throw new InvalidDataException("无效的 DOCX 文件：缺少 word/document.xml");

        using var docStream = docEntry.Open();
        var doc = XDocument.Load(docStream);

        // Word XML 命名空间
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var body = doc.Root?.Element(w + "body");
        if (body == null)
            return sections;

        // 尝试读取 numbering.xml 用于解析列表
        var numberingMap = LoadNumbering(zip, w);

        string currentHeading = null;
        var currentParagraphs = new List<string>();

        foreach (var element in body.Elements())
        {
            if (element.Name == w + "p") // 段落
            {
                var (text, styleId, numLevel) = ExtractParagraph(element, w, numberingMap);

                if (string.IsNullOrWhiteSpace(text))
                {
                    // 空段落作为段落分隔
                    if (currentParagraphs.Count > 0)
                    {
                        sections.Add(new DocumentSection
                        {
                            Heading = currentHeading,
                            Content = string.Join("\n", currentParagraphs),
                            Level = DetectHeadingLevel(currentHeading)
                        });
                        currentParagraphs.Clear();
                        currentHeading = null;
                    }
                    continue;
                }

                // 判断是否是标题：标准 Heading 样式 OR 启发式检测
                bool isHeading = false;

                // 方式1：标准 Word Heading 样式
                if (styleId != null &&
                    (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ||
                     styleId.StartsWith("heading", StringComparison.OrdinalIgnoreCase) ||
                     styleId.Contains("标题")))
                {
                    isHeading = true;
                }

                // 方式2：启发式检测（适用于没有标准样式的文档）
                // 非列表项 + 短文本 + 匹配常见标题模式
                if (!isHeading && numLevel < 0 && text.Length < 120)
                {
                    isHeading = IsHeuristicHeading(text);
                }

                if (isHeading)
                {
                    // 先把之前累积的内容存为一个 section
                    if (currentParagraphs.Count > 0 || currentHeading != null)
                    {
                        sections.Add(new DocumentSection
                        {
                            Heading = currentHeading,
                            Content = string.Join("\n", currentParagraphs),
                            Level = DetectHeadingLevel(currentHeading)
                        });
                        currentParagraphs.Clear();
                    }
                    currentHeading = text;
                }
                else
                {
                    // 列表项前缀
                    if (numLevel >= 0)
                    {
                        var indent = new string(' ', numLevel * 2);
                        currentParagraphs.Add($"{indent}• {text}");
                    }
                    else
                    {
                        currentParagraphs.Add(text);
                    }
                }
            }
            else if (element.Name == w + "tbl") // 表格
            {
                var tableText = ExtractTable(element, w);
                if (!string.IsNullOrWhiteSpace(tableText))
                    currentParagraphs.Add(tableText);
            }
        }

        // 收尾
        if (currentParagraphs.Count > 0 || currentHeading != null)
        {
            sections.Add(new DocumentSection
            {
                Heading = currentHeading,
                Content = string.Join("\n", currentParagraphs),
                Level = DetectHeadingLevel(currentHeading)
            });
        }

        return sections;
    }

    /// <summary>
    /// 提取单个段落的文本、样式ID、列表层级
    /// </summary>
    private static (string text, string styleId, int numLevel) ExtractParagraph(
        XElement para, XNamespace w, Dictionary<string, int> numberingMap)
    {
        // 获取样式
        string styleId = null;
        int numLevel = -1;

        var pPr = para.Element(w + "pPr");
        if (pPr != null)
        {
            var pStyle = pPr.Element(w + "pStyle");
            styleId = pStyle?.Attribute(w + "val")?.Value;

            // 列表编号
            var numPr = pPr.Element(w + "numPr");
            if (numPr != null)
            {
                var ilvl = numPr.Element(w + "ilvl");
                var numId = numPr.Element(w + "numId");
                if (ilvl != null && numId != null)
                {
                    int.TryParse(ilvl.Attribute(w + "val")?.Value, out int level);
                    numLevel = level;
                }
            }
        }

        // 提取所有文本（包括嵌套的 run）
        var sb = new StringBuilder();
        foreach (var run in para.Descendants(w + "r"))
        {
            foreach (var t in run.Elements(w + "t"))
            {
                sb.Append(t.Value);
            }
            // tab 字符
            if (run.Elements(w + "tab").Any())
                sb.Append('\t');
            // 换行
            if (run.Elements(w + "br").Any())
                sb.Append('\n');
        }

        return (sb.ToString().Trim(), styleId, numLevel);
    }

    /// <summary>
    /// 提取表格为文本格式
    /// </summary>
    private static string ExtractTable(XElement table, XNamespace w)
    {
        var rows = new List<string>();
        foreach (var row in table.Elements(w + "tr"))
        {
            var cells = new List<string>();
            foreach (var cell in row.Elements(w + "tc"))
            {
                var cellTexts = new List<string>();
                foreach (var p in cell.Elements(w + "p"))
                {
                    var sb = new StringBuilder();
                    foreach (var t in p.Descendants(w + "t"))
                        sb.Append(t.Value);
                    var txt = sb.ToString().Trim();
                    if (!string.IsNullOrEmpty(txt))
                        cellTexts.Add(txt);
                }
                cells.Add(string.Join(" ", cellTexts));
            }
            rows.Add("| " + string.Join(" | ", cells) + " |");
        }

        if (rows.Count == 0) return "";

        // 插入表头分隔线
        var result = new List<string> { rows[0] };
        if (rows.Count > 0)
        {
            var colCount = rows[0].Count(c => c == '|') - 1;
            result.Add("| " + string.Join(" | ", Enumerable.Repeat("---", Math.Max(1, colCount))) + " |");
        }
        result.AddRange(rows.Skip(1));

        return string.Join("\n", result);
    }

    /// <summary>
    /// 加载 numbering.xml 获取列表映射
    /// </summary>
    private static Dictionary<string, int> LoadNumbering(ZipArchive zip, XNamespace w)
    {
        var map = new Dictionary<string, int>();
        var numEntry = zip.GetEntry("word/numbering.xml");
        if (numEntry == null) return map;

        try
        {
            using var stream = numEntry.Open();
            var doc = XDocument.Load(stream);
            // 简化处理：只记录 numId 存在即可
            foreach (var absNum in doc.Root?.Elements(w + "abstractNum") ?? Enumerable.Empty<XElement>())
            {
                var id = absNum.Attribute(w + "abstractNumId")?.Value;
                if (id != null)
                    map[id] = 0;
            }
        }
        catch { /* 忽略 numbering 解析错误 */ }

        return map;
    }

    // ============================
    //  PDF 解析器（纯文本提取）
    // ============================

    public static List<DocumentSection> ParsePdf(string filePath)
    {
        var sections = new List<DocumentSection>();
        var allText = ExtractPdfText(filePath);

        if (string.IsNullOrWhiteSpace(allText))
            return sections;

        // 按双换行或空行分段
        var rawParagraphs = Regex.Split(allText, @"\n\s*\n")
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        string currentHeading = null;
        var currentLines = new List<string>();

        foreach (var para in rawParagraphs)
        {
            // 启发式标题检测：短文本 + 无标点结尾
            bool isLikelyHeading = para.Length < 80 &&
                !para.EndsWith("。") && !para.EndsWith("，") &&
                !para.EndsWith("；") && !para.EndsWith("、") &&
                !para.EndsWith(".") && !para.EndsWith(",") &&
                (para.StartsWith("第") || para.Contains("章") || para.Contains("节") ||
                 Regex.IsMatch(para, @"^[一二三四五六七八九十\d]+[.、\s]"));

            if (isLikelyHeading)
            {
                if (currentLines.Count > 0 || currentHeading != null)
                {
                    sections.Add(new DocumentSection
                    {
                        Heading = currentHeading,
                        Content = string.Join("\n", currentLines),
                        Level = DetectHeadingLevel(currentHeading)
                    });
                    currentLines.Clear();
                }
                currentHeading = para;
            }
            else
            {
                currentLines.Add(para);
            }
        }

        if (currentLines.Count > 0 || currentHeading != null)
        {
            sections.Add(new DocumentSection
            {
                Heading = currentHeading,
                Content = string.Join("\n", currentLines),
                Level = DetectHeadingLevel(currentHeading)
            });
        }

        return sections;
    }

    /// <summary>
    /// 从 PDF 文件中提取纯文本（无需第三方库）
    /// 原理：PDF 内部有 BT...ET 文本块，用 Tj/TJ 操作符绘制文字
    /// </summary>
    private static string ExtractPdfText(string filePath)
    {
        var sb = new StringBuilder();
        var bytes = File.ReadAllBytes(filePath);
        var content = Encoding.GetEncoding("iso-8859-1").GetString(bytes);

        // 方法1：尝试提取 stream 中的文本对象
        var streamPattern = new Regex(@"stream\r?\n([\s\S]*?)\r?\nendstream", RegexOptions.Singleline);
        var textPatterns = new[]
        {
            new Regex(@"\(([^)]*)\)\s*Tj"),                    // (text) Tj
            new Regex(@"\[([^\]]*)\]\s*TJ", RegexOptions.Singleline), // [(...)] TJ
            new Regex(@"<([0-9A-Fa-f\s]+)>\s*Tj"),             // <hex> Tj
        };

        foreach (Match streamMatch in streamPattern.Matches(content))
        {
            var streamData = streamMatch.Groups[1].Value;

            // 尝试解压 FlateDecode 流
            string decoded = streamData;
            try
            {
                // 检查前一个字典是否包含 FlateDecode
                var beforeStream = content.Substring(
                    Math.Max(0, streamMatch.Index - 200),
                    Math.Min(200, streamMatch.Index));
                if (beforeStream.Contains("FlateDecode"))
                {
                    decoded = DecompressFlate(streamData);
                }
            }
            catch { decoded = streamData; }

            // 提取 BT...ET 文本块
            var btPattern = new Regex(@"BT\s([\s\S]*?)\sET");
            foreach (Match btMatch in btPattern.Matches(decoded))
            {
                var textBlock = btMatch.Groups[1].Value;

                // (text) Tj
                foreach (Match m in new Regex(@"\(([^)]*)\)\s*Tj").Matches(textBlock))
                {
                    var text = DecodePdfString(m.Groups[1].Value);
                    if (!string.IsNullOrWhiteSpace(text))
                        sb.Append(text);
                }

                // [(text1) num (text2)] TJ - 数组形式
                foreach (Match m in new Regex(@"\[(.*?)\]\s*TJ", RegexOptions.Singleline).Matches(textBlock))
                {
                    var array = m.Groups[1].Value;
                    foreach (Match tm in new Regex(@"\(([^)]*)\)").Matches(array))
                    {
                        var text = DecodePdfString(tm.Groups[1].Value);
                        sb.Append(text);
                    }
                }

                sb.AppendLine(); // 每个 BT...ET 块后换行
            }
        }

        // 如果方法1没提取到内容，尝试简单方法：直接找可读文本
        if (sb.Length < 50)
        {
            sb.Clear();
            // 寻找 Unicode BOM 标记的文本 (UTF-16BE)
            var utf16Pattern = new Regex(@"<FEFF([0-9A-Fa-f]+)>", RegexOptions.Singleline);
            foreach (Match m in utf16Pattern.Matches(content))
            {
                try
                {
                    var hex = m.Groups[1].Value;
                    var textBytes = HexToBytes(hex);
                    var text = Encoding.BigEndianUnicode.GetString(textBytes);
                    if (!string.IsNullOrWhiteSpace(text) && text.Length > 2)
                        sb.AppendLine(text);
                }
                catch { }
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// 解压 FlateDecode（zlib/deflate）数据
    /// </summary>
    private static string DecompressFlate(string data)
    {
        var rawBytes = Encoding.GetEncoding("iso-8859-1").GetBytes(data);

        // zlib 格式：跳过前2字节头
        using var ms = new MemoryStream(rawBytes);
        ms.ReadByte(); ms.ReadByte(); // 跳过 zlib header

        using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.GetEncoding("iso-8859-1"));
        return reader.ReadToEnd();
    }

    /// <summary>
    /// 解码 PDF 字符串中的转义字符
    /// </summary>
    private static string DecodePdfString(string input)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] == '\\' && i + 1 < input.Length)
            {
                i++;
                sb.Append(input[i] switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    'b' => '\b',
                    'f' => '\f',
                    '(' => '(',
                    ')' => ')',
                    '\\' => '\\',
                    _ => input[i]
                });
            }
            else
            {
                sb.Append(input[i]);
            }
        }
        return sb.ToString();
    }

    private static byte[] HexToBytes(string hex)
    {
        hex = hex.Replace(" ", "").Replace("\n", "").Replace("\r", "");
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return bytes;
    }

    // ============================
    //  纯文本 / Markdown / HTML
    // ============================

    public static List<DocumentSection> ParsePlainText(string filePath)
    {
        var text = File.ReadAllText(filePath, Encoding.UTF8);
        return SplitToSections(text);
    }

    public static List<DocumentSection> ParseMarkdown(string filePath)
    {
        var text = File.ReadAllText(filePath, Encoding.UTF8);
        var sections = new List<DocumentSection>();
        var lines = text.Split('\n');

        string currentHeading = null;
        int currentLevel = 0;
        var currentLines = new List<string>();

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');

            // Markdown 标题: # ## ### 等
            var headingMatch = Regex.Match(line, @"^(#{1,6})\s+(.+)$");
            if (headingMatch.Success)
            {
                if (currentLines.Count > 0 || currentHeading != null)
                {
                    sections.Add(new DocumentSection
                    {
                        Heading = currentHeading,
                        Content = string.Join("\n", currentLines).Trim(),
                        Level = currentLevel
                    });
                    currentLines.Clear();
                }
                currentHeading = headingMatch.Groups[2].Value.Trim();
                currentLevel = headingMatch.Groups[1].Value.Length;
            }
            else
            {
                currentLines.Add(line);
            }
        }

        if (currentLines.Count > 0 || currentHeading != null)
        {
            sections.Add(new DocumentSection
            {
                Heading = currentHeading,
                Content = string.Join("\n", currentLines).Trim(),
                Level = currentLevel
            });
        }

        return sections;
    }

    public static List<DocumentSection> ParseHtml(string filePath)
    {
        var html = File.ReadAllText(filePath, Encoding.UTF8);

        // 简单的 HTML 标签剥离
        var text = Regex.Replace(html, @"<script[^>]*>[\s\S]*?</script>", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<style[^>]*>[\s\S]*?</style>", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"</(p|div|h[1-6]|li|tr)>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+", " ");

        return SplitToSections(text);
    }

    // ============================
    //  辅助方法
    // ============================

    private static List<DocumentSection> SplitToSections(string text)
    {
        var sections = new List<DocumentSection>();
        var paragraphs = Regex.Split(text, @"\n\s*\n")
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();

        string currentHeading = null;
        var currentLines = new List<string>();

        foreach (var para in paragraphs)
        {
            bool isHeading = para.Length < 100 &&
                (Regex.IsMatch(para, @"^[一二三四五六七八九十]+[、.．]\s*") ||
                 Regex.IsMatch(para, @"^第[一二三四五六七八九十\d]+[章节部篇]") ||
                 Regex.IsMatch(para, @"^\d+[.、]\s*\S") ||
                 (para.Length < 40 && !para.EndsWith("。") && !para.EndsWith("；")));

            if (isHeading)
            {
                if (currentLines.Count > 0 || currentHeading != null)
                {
                    sections.Add(new DocumentSection
                    {
                        Heading = currentHeading,
                        Content = string.Join("\n", currentLines).Trim(),
                        Level = DetectHeadingLevel(currentHeading)
                    });
                    currentLines.Clear();
                }
                currentHeading = para;
            }
            else
            {
                currentLines.Add(para);
            }
        }

        if (currentLines.Count > 0 || currentHeading != null)
        {
            sections.Add(new DocumentSection
            {
                Heading = currentHeading,
                Content = string.Join("\n", currentLines).Trim(),
                Level = DetectHeadingLevel(currentHeading)
            });
        }

        return sections;
    }

    private static int DetectHeadingLevel(string heading)
    {
        if (string.IsNullOrEmpty(heading)) return 0;
        if (Regex.IsMatch(heading, @"^第[一二三四五六七八九十\d]+[部篇]")) return 1;
        if (Regex.IsMatch(heading, @"^第[一二三四五六七八九十\d]+章")) return 2;
        if (Regex.IsMatch(heading, @"^[一二三四五六七八九十]+[、.]")) return 2;
        if (Regex.IsMatch(heading, @"^第[一二三四五六七八九十\d]+节")) return 3;
        if (Regex.IsMatch(heading, @"^\d+[.、]\s*\S")) return 3;
        if (Regex.IsMatch(heading, @"^\d+\.\d+[.、]")) return 4;
        return 3;
    }

    /// <summary>
    /// 启发式标题检测：通过文本模式判断是否为标题
    /// 适用于没有标准 Word Heading 样式的文档
    /// </summary>
    private static bool IsHeuristicHeading(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        // 中文一级标题：一、二、三...
        if (Regex.IsMatch(text, @"^[一二三四五六七八九十]+[、．.]\s*\S"))
            return true;

        // 带括号的中文标题：（一）（二）...
        if (Regex.IsMatch(text, @"^[（(][一二三四五六七八九十\d]+[）)]"))
            return true;

        // 章节标题：第X章、第X节
        if (Regex.IsMatch(text, @"^第[一二三四五六七八九十\d]+[章节部篇]"))
            return true;

        // 数字标题：1. xxx、2. xxx（排除长文本）
        if (Regex.IsMatch(text, @"^\d+[.、]\s*\S") && text.Length < 80)
            return true;

        // 短文本 + 无句末标点
        if (text.Length < 50 &&
            !text.EndsWith("。") && !text.EndsWith("，") &&
            !text.EndsWith("；") && !text.EndsWith("、") &&
            !text.EndsWith(".") && !text.EndsWith(",") &&
            !text.EndsWith("！") && !text.EndsWith("？"))
        {
            if (text.Contains("模块") || text.Contains("规则") || text.Contains("要求") ||
                text.Contains("配置") || text.Contains("说明") || text.Contains("规范") ||
                text.Contains("分工") || text.Contains("流程") || text.Contains("工具"))
                return true;
        }

        return false;
    }
}

/// <summary>
/// 结构化文档段落
/// </summary>
public class DocumentSection
{
    /// <summary>所属标题（可能为null）</summary>
    public string Heading { get; set; }

    /// <summary>段落正文内容</summary>
    public string Content { get; set; }

    /// <summary>标题层级：1=部/篇, 2=章, 3=节, 4=小节</summary>
    public int Level { get; set; }

    /// <summary>带标题的完整文本</summary>
    public string FullText => string.IsNullOrWhiteSpace(Heading)
        ? Content
        : $"{Heading}\n{Content}";

    public override string ToString() =>
        string.IsNullOrWhiteSpace(Heading)
            ? $"[{Content.Length}字] {Content.Substring(0, Math.Min(50, Content.Length))}..."
            : $"[{Heading}] {Content.Length}字";
}
