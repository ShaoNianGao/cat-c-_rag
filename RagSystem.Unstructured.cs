#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using RagSystem.Config;
using RagSystem.Ingest;
using RagSystem.Ws;

namespace RagSystem.Unstructured
{
    /// <summary>
    /// 非结构化文本处理模块（Unstructured）
    /// 
    /// 职责：
    ///   1. 接收文件路径，自动识别格式并解析为结构化段落
    ///   2. 入库前审核：乱码检测、质量评分、过短拒绝
    ///   3. 审核通过后对接 IngestService 完成向量化入库
    ///   
    /// 支持格式：.docx, .pdf, .txt, .md, .html
    /// 全部使用 .NET 内置库，零第三方依赖
    /// </summary>
    public class UnstructuredService
    {
        private static readonly Lazy<UnstructuredService> _instance =
            new Lazy<UnstructuredService>(() => new UnstructuredService());
        public static UnstructuredService Instance => _instance.Value;

        private UnstructuredService() { }

        // 配置项
        private int MinChunkLength => ConfigManager.GetEnvInt("RAG_MIN_CHUNK_LENGTH", 20);
        private int MinSectionLength => ConfigManager.GetEnvInt("RAG_MIN_SECTION_LENGTH", 10);
        private double GarbleRateThreshold => ConfigManager.GetEnvDouble("RAG_GARBLE_THRESHOLD", 0.15);
        private string AuditMode => ConfigManager.GetEnvString("RAG_AUDIT_MODE", "strict");

        /// <summary>
        /// 文件入库完整流程：解析 → 审核 → 入库
        /// </summary>
        public async Task<FileIngestResult> IngestFileAsync(string filePath, WsClientContext? client = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new FileIngestResult { FilePath = filePath };

            try
            {
                // Step 0: 文件存在性检查
                if (!File.Exists(filePath))
                {
                    result.Success = false;
                    result.Message = "文件不存在: " + filePath;
                    return result;
                }

                var fileInfo = new FileInfo(filePath);
                result.FileSizeBytes = fileInfo.Length;
                result.FileExtension = fileInfo.Extension.ToLowerInvariant();

                await Progress(client, "file_ingest", "开始处理文件: " + fileInfo.Name + " (" + FormatSize(fileInfo.Length) + ")");

                // Step 1: 文件解析
                await Progress(client, "file_ingest", "解析文件内容...");
                var sections = ParseFile(filePath);
                result.TotalSections = sections.Count;
                result.TotalRawChars = sections.Sum(s => s.Content?.Length ?? 0);

                Console.WriteLine("[Unstructured] 解析完成: " + sections.Count + " 个段落, " + result.TotalRawChars + " 字符");
                await Progress(client, "file_ingest", "解析完成: " + sections.Count + " 个段落, " + result.TotalRawChars + " 字符");

                if (sections.Count == 0)
                {
                    result.Success = false;
                    result.Message = "文件解析结果为空，可能是不支持的格式或文件内容为空";
                    return result;
                }

                // Step 2: 数据审核
                await Progress(client, "file_ingest", "数据审核中（乱码检测/质量评估）...");
                var auditResult = AuditSections(sections, client);
                result.AuditResult = auditResult;

                Console.WriteLine("[Unstructured] 审核结果: 通过 " + auditResult.PassedCount + "/" + auditResult.TotalCount +
                    ", 拒绝 " + auditResult.RejectedCount + ", 警告 " + auditResult.WarningCount);

                await Progress(client, "file_ingest",
                    "审核完成: 通过 " + auditResult.PassedCount + " | 拒绝 " + auditResult.RejectedCount + " | 警告 " + auditResult.WarningCount);

                // 严格模式下，如果有严重问题则拒绝整个文件
                if (AuditMode == "strict" && auditResult.HasSevereIssues)
                {
                    int garbledCount = 0;
                    int tooShortCount = 0;
                    foreach (var r in auditResult.RejectedSections)
                    {
                        foreach (var issue in r.Issues)
                        {
                            if (issue.Type == "garbled" || issue.Type == "encoding_error")
                                garbledCount++;
                            if (issue.Type == "too_short" || issue.Type == "empty")
                                tooShortCount++;
                        }
                    }

                    result.Success = false;
                    result.Message = "文件审核未通过（严格模式）: 乱码段落 " + garbledCount + ", 过短/空段落 " + tooShortCount;
                    return result;
                }

                // Step 3: 组装入库文本
                var passedSections = auditResult.PassedSections;
                if (passedSections.Count == 0)
                {
                    result.Success = false;
                    result.Message = "所有段落均未通过审核，无数据可入库";
                    return result;
                }

                var ingestTexts = BuildIngestTexts(passedSections);
                result.IngestChunks = ingestTexts.Count;

                await Progress(client, "file_ingest",
                    "准备入库: " + ingestTexts.Count + " 个文本块, 共 " + ingestTexts.Sum(t => t.Length) + " 字符");

                // Step 4: 对接 IngestService 批量入库
                await Progress(client, "file_ingest", "开始向量化入库...");

                var source = fileInfo.Name;
                IngestResult ingestResult;

                if (ingestTexts.Count == 1)
                {
                    ingestResult = await IngestService.Instance.IngestWithChunksAsync(ingestTexts[0], source, null, "default", client);
                }
                else
                {
                    ingestResult = await IngestService.Instance.IngestBatchAsync(ingestTexts, source, client);
                }

                sw.Stop();
                result.Success = ingestResult.Success;
                result.Message = ingestResult.Message;
                result.IngestResult = ingestResult;
                result.ElapsedMs = sw.ElapsedMilliseconds;

                Console.WriteLine("[Unstructured] 文件入库完成: " + ingestResult.Message + ", 耗时 " + sw.ElapsedMilliseconds + "ms");
                await Progress(client, "file_ingest", "文件入库完成: " + ingestResult.Message + ", 总耗时 " + sw.ElapsedMilliseconds + "ms");

                return result;
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.Success = false;
                result.Message = "文件入库失败: " + ex.Message;
                result.ElapsedMs = sw.ElapsedMilliseconds;
                Console.WriteLine("[Unstructured] 文件入库异常: " + ex.Message);
                return result;
            }
        }

        /// <summary>
        /// 批量文件入库
        /// </summary>
        public async Task<List<FileIngestResult>> IngestFilesAsync(List<string> filePaths, WsClientContext? client = null)
        {
            var results = new List<FileIngestResult>();

            for (int i = 0; i < filePaths.Count; i++)
            {
                await Progress(client, "file_ingest_batch",
                    "处理文件 " + (i + 1) + "/" + filePaths.Count + ": " + Path.GetFileName(filePaths[i]));

                var result = await IngestFileAsync(filePaths[i], client);
                results.Add(result);
            }

            var totalInserted = results.Where(r => r.Success).Sum(r => r.IngestResult?.Inserted ?? 0);
            var totalSkipped = results.Where(r => r.Success).Sum(r => r.IngestResult?.Skipped ?? 0);
            var failedCount = results.Count(r => !r.Success);

            await Progress(client, "file_ingest_batch",
                "批量入库完成: " + (results.Count - failedCount) + "/" + results.Count + " 个文件成功, " +
                "共插入 " + totalInserted + " 条, 跳过 " + totalSkipped + " 条, 失败 " + failedCount + " 个");

            return results;
        }

        /// <summary>
        /// 解析文件为结构化段落列表
        /// </summary>
        public List<DocumentSection> ParseFile(string filePath)
        {
            return DocumentParser.Parse(filePath);
        }

        /// <summary>
        /// 对解析出的段落进行质量审核
        /// </summary>
        public AuditResult AuditSections(List<DocumentSection> sections, WsClientContext? client = null)
        {
            var result = new AuditResult();

            foreach (var section in sections)
            {
                var sectionAudit = AuditSingleSection(section);
                result.Details.Add(sectionAudit);

                switch (sectionAudit.Verdict)
                {
                    case AuditVerdict.Passed:
                        result.PassedSections.Add(section);
                        result.PassedCount++;
                        break;
                    case AuditVerdict.Rejected:
                        result.RejectedSections.Add(sectionAudit);
                        result.RejectedCount++;
                        break;
                    case AuditVerdict.Warning:
                        result.WarningSections.Add(sectionAudit);
                        result.WarningCount++;
                        result.PassedSections.Add(section);
                        result.PassedCount++;
                        break;
                }

                if (sectionAudit.Issues.Any(i => i.Severity == IssueSeverity.Error))
                    result.HasSevereIssues = true;
            }

            result.TotalCount = sections.Count;
            return result;
        }

        private SectionAudit AuditSingleSection(DocumentSection section)
        {
            var audit = new SectionAudit
            {
                Heading = section.Heading,
                ContentLength = section.Content?.Length ?? 0,
                Level = section.Level
            };

            var content = section.Content ?? "";
            var fullText = section.FullText ?? "";

            // 检查1: 空内容
            if (string.IsNullOrWhiteSpace(fullText))
            {
                audit.Verdict = AuditVerdict.Rejected;
                audit.Issues.Add(new AuditIssue
                {
                    Type = "empty",
                    Severity = IssueSeverity.Error,
                    Message = "段落内容为空"
                });
                return audit;
            }

            // 检查2: 过短拒绝
            int effectiveLength = fullText.Trim().Length;
            if (effectiveLength < MinSectionLength)
            {
                audit.Verdict = AuditVerdict.Rejected;
                audit.Issues.Add(new AuditIssue
                {
                    Type = "too_short",
                    Severity = IssueSeverity.Error,
                    Message = "段落过短: " + effectiveLength + " 字符 (最低要求: " + MinSectionLength + ")",
                    Sample = fullText.Length > 50 ? fullText.Substring(0, 50) + "..." : fullText
                });
                return audit;
            }

            // 检查3: 乱码检测
            var garbleResult = DetectGarbledText(content);
            audit.GarbleRate = garbleResult.GarbleRate;

            if (garbleResult.GarbleRate > GarbleRateThreshold)
            {
                audit.Verdict = AuditVerdict.Rejected;
                audit.Issues.Add(new AuditIssue
                {
                    Type = "garbled",
                    Severity = IssueSeverity.Error,
                    Message = "乱码率过高: " + garbleResult.GarbleRate.ToString("P1") + " (阈值: " + GarbleRateThreshold.ToString("P1") + ")",
                    Sample = garbleResult.GarbleSample
                });
                return audit;
            }
            else if (garbleResult.GarbleRate > GarbleRateThreshold * 0.5)
            {
                audit.Verdict = AuditVerdict.Warning;
                audit.Issues.Add(new AuditIssue
                {
                    Type = "garbled_warning",
                    Severity = IssueSeverity.Warning,
                    Message = "检测到少量乱码: " + garbleResult.GarbleRate.ToString("P1"),
                    Sample = garbleResult.GarbleSample
                });
            }

            // 检查4: 重复字符检测
            var repeatResult = DetectRepeatedChars(content);
            if (repeatResult.HasIssue)
            {
                if (repeatResult.Ratio > 0.5)
                {
                    audit.Verdict = AuditVerdict.Rejected;
                    audit.Issues.Add(new AuditIssue
                    {
                        Type = "repeated_chars",
                        Severity = IssueSeverity.Error,
                        Message = "重复字符占比过高: " + repeatResult.Ratio.ToString("P1"),
                        Sample = repeatResult.Sample
                    });
                    return audit;
                }
                else
                {
                    if (audit.Verdict == AuditVerdict.Passed)
                        audit.Verdict = AuditVerdict.Warning;
                    audit.Issues.Add(new AuditIssue
                    {
                        Type = "repeated_chars",
                        Severity = IssueSeverity.Warning,
                        Message = "检测到重复字符: " + repeatResult.Ratio.ToString("P1"),
                        Sample = repeatResult.Sample
                    });
                }
            }

            // 检查5: 编码异常检测
            if (content.Contains('\uFFFD') || content.Contains('\uFFFE') || content.Contains('\uFFFF'))
            {
                int count = content.Count(c => c == '\uFFFD' || c == '\uFFFE' || c == '\uFFFF');
                double ratio = (double)count / Math.Max(1, content.Length);

                if (ratio > 0.05)
                {
                    audit.Verdict = AuditVerdict.Rejected;
                    audit.Issues.Add(new AuditIssue
                    {
                        Type = "encoding_error",
                        Severity = IssueSeverity.Error,
                        Message = "编码替换字符过多: " + count + " 个 (" + ratio.ToString("P1") + ")",
                        Sample = FindGarbleContext(content, c => c == '\uFFFD' || c == '\uFFFE' || c == '\uFFFF')
                    });
                    return audit;
                }
            }

            // 检查6: 信息密度
            int nonSpaceChars = content.Count(c => !char.IsWhiteSpace(c));
            int punctuationChars = content.Count(c => char.IsPunctuation(c) || char.IsSymbol(c));
            if (nonSpaceChars > 0)
            {
                double punctRatio = (double)punctuationChars / nonSpaceChars;
                if (punctRatio > 0.8)
                {
                    if (audit.Verdict == AuditVerdict.Passed)
                        audit.Verdict = AuditVerdict.Warning;
                    audit.Issues.Add(new AuditIssue
                    {
                        Type = "low_info_density",
                        Severity = IssueSeverity.Warning,
                        Message = "标点/符号占比过高: " + punctRatio.ToString("P1") + "，信息密度低",
                        Sample = content.Length > 50 ? content.Substring(0, 50) + "..." : content
                    });
                }
            }

            if (audit.Issues.Count == 0)
            {
                audit.Verdict = AuditVerdict.Passed;
            }

            return audit;
        }

        // 乱码检测
        private GarbleResult DetectGarbledText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return new GarbleResult { GarbleRate = 0 };

            int totalChars = text.Length;
            int garbledChars = 0;
            int consecutiveUnknown = 0;
            int maxConsecutive = 0;

            bool isMainlyChinese = text.Count(c =>
                (c >= '\u4e00' && c <= '\u9fff') ||
                (c >= '\u3400' && c <= '\u4dbf') ||
                (c >= '\uf900' && c <= '\ufaff')) > totalChars * 0.1;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool isGarbled = false;

                if (c < 0x20 && c != '\t' && c != '\n' && c != '\r' && c != '\b' && c != '\f')
                    isGarbled = true;

                if (c == '\uFFFD' || (c >= '\uE000' && c <= '\uF8FF'))
                    isGarbled = true;

                if (isMainlyChinese && c >= 0x80 && c <= 0xFF)
                    isGarbled = true;

                if (char.IsControl(c) && c != '\t' && c != '\n' && c != '\r')
                {
                    consecutiveUnknown++;
                    if (consecutiveUnknown >= 3)
                        isGarbled = true;
                }
                else
                {
                    maxConsecutive = Math.Max(maxConsecutive, consecutiveUnknown);
                    consecutiveUnknown = 0;
                }

                if (isGarbled)
                    garbledChars++;
            }

            double rate = (double)garbledChars / totalChars;

            if (maxConsecutive >= 5)
                rate = Math.Max(rate, 0.2);
            if (maxConsecutive >= 10)
                rate = Math.Max(rate, 0.4);

            return new GarbleResult
            {
                GarbleRate = rate,
                GarbledCharCount = garbledChars,
                TotalCharCount = totalChars,
                MaxConsecutiveUnknown = maxConsecutive,
                GarbleSample = rate > 0.01 ? FindGarbleContext(text, c =>
                    c == '\uFFFD' || (c < 0x20 && c != '\t' && c != '\n' && c != '\r') ||
                    (c >= '\uE000' && c <= '\uF8FF')) : ""
            };
        }

        private string FindGarbleContext(string text, Func<char, bool> isGarbled)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (isGarbled(text[i]))
                {
                    int start = Math.Max(0, i - 10);
                    int end = Math.Min(text.Length, i + 20);
                    var sample = text.Substring(start, end - start);
                    var sb = new StringBuilder();
                    foreach (char c in sample)
                    {
                        if (isGarbled(c) || (c < 0x20 && c != '\t' && c != '\n' && c != '\r'))
                            sb.Append("[?]");
                        else
                            sb.Append(c);
                    }
                    return sb.ToString();
                }
            }
            return "";
        }

        private RepeatResult DetectRepeatedChars(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length < 10)
                return new RepeatResult();

            int maxRepeat = 0;
            int currentRepeat = 1;
            char repeatChar = text[0];

            for (int i = 1; i < text.Length; i++)
            {
                if (text[i] == text[i - 1])
                {
                    currentRepeat++;
                    if (currentRepeat > maxRepeat)
                    {
                        maxRepeat = currentRepeat;
                        repeatChar = text[i];
                    }
                }
                else
                {
                    currentRepeat = 1;
                }
            }

            var charGroups = text.Where(c => !char.IsWhiteSpace(c))
                .GroupBy(c => c)
                .OrderByDescending(g => g.Count())
                .Take(3)
                .ToList();

            int topChars = charGroups.Sum(g => g.Count());
            int nonSpace = text.Count(c => !char.IsWhiteSpace(c));
            double ratio = nonSpace > 0 ? (double)topChars / nonSpace : 0;

            bool hasIssue = maxRepeat >= 10 || (ratio > 0.5 && nonSpace > 20);

            return new RepeatResult
            {
                HasIssue = hasIssue,
                MaxConsecutiveRepeat = maxRepeat,
                Ratio = ratio,
                Sample = hasIssue ? repeatChar + " x" + maxRepeat + " (top3 占比 " + ratio.ToString("P0") + ")" : ""
            };
        }

        // 组装入库文本
        private List<string> BuildIngestTexts(List<DocumentSection> sections)
        {
            var texts = new List<string>();
            var pending = new StringBuilder();

            for (int i = 0; i < sections.Count; i++)
            {
                var section = sections[i];
                var fullText = section.FullText?.Trim() ?? "";

                if (string.IsNullOrEmpty(fullText))
                    continue;

                if (fullText.Length < MinChunkLength && pending.Length > 0)
                {
                    pending.AppendLine();
                    pending.Append(fullText);
                    continue;
                }

                if (pending.Length > 0)
                {
                    var merged = pending.ToString().Trim();
                    if (merged.Length >= MinChunkLength)
                        texts.Add(merged);
                    pending.Clear();
                }

                pending.Append(fullText);
            }

            if (pending.Length > 0)
            {
                var final_ = pending.ToString().Trim();
                if (final_.Length >= MinChunkLength)
                    texts.Add(final_);
                else if (texts.Count > 0)
                    texts[texts.Count - 1] += "\n\n" + final_;
            }

            return texts;
        }

        private string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("F1") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("F1") + " MB";
        }

        private async Task Progress(WsClientContext? client, string action, string message)
        {
            Console.WriteLine("[" + action + "] " + message);
            if (client != null)
                await client.SendProgressAsync(action, message);
        }
    }

    // 结果模型
    public class FileIngestResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public string FilePath { get; set; } = "";
        public string FileExtension { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public int TotalSections { get; set; }
        public int TotalRawChars { get; set; }
        public int IngestChunks { get; set; }
        public long ElapsedMs { get; set; }
        public AuditResult? AuditResult { get; set; }
        public IngestResult? IngestResult { get; set; }
    }

    // 审核模型
    public class AuditResult
    {
        public int TotalCount { get; set; }
        public int PassedCount { get; set; }
        public int RejectedCount { get; set; }
        public int WarningCount { get; set; }
        public bool HasSevereIssues { get; set; }

        public List<DocumentSection> PassedSections { get; set; } = new();
        public List<SectionAudit> RejectedSections { get; set; } = new();
        public List<SectionAudit> WarningSections { get; set; } = new();
        public List<SectionAudit> Details { get; set; } = new();

        public string GenerateReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine("═══════════════════════════════════════");
            sb.AppendLine("  数据审核报告");
            sb.AppendLine("═══════════════════════════════════════");
            sb.AppendLine("  总段落数: " + TotalCount);
            sb.AppendLine("  通过: " + PassedCount);
            sb.AppendLine("  拒绝: " + RejectedCount);
            sb.AppendLine("  警告: " + WarningCount);
            sb.AppendLine("  严重问题: " + (HasSevereIssues ? "是" : "否"));
            sb.AppendLine();

            if (RejectedSections.Count > 0)
            {
                sb.AppendLine("── 拒绝的段落 ──");
                foreach (var r in RejectedSections.Take(10))
                {
                    sb.AppendLine("  [" + (r.Heading ?? "(无标题)") + "] (" + r.ContentLength + "字符)");
                    foreach (var issue in r.Issues)
                        sb.AppendLine("    " + issue.Message);
                    if (!string.IsNullOrEmpty(r.Issues.FirstOrDefault()?.Sample))
                        sb.AppendLine("    样本: " + r.Issues.First().Sample);
                }
                if (RejectedSections.Count > 10)
                    sb.AppendLine("  ... 还有 " + (RejectedSections.Count - 10) + " 个");
            }

            sb.AppendLine("═══════════════════════════════════════");
            return sb.ToString();
        }
    }

    public class SectionAudit
    {
        public string? Heading { get; set; }
        public int ContentLength { get; set; }
        public int Level { get; set; }
        public AuditVerdict Verdict { get; set; } = AuditVerdict.Passed;
        public double GarbleRate { get; set; }
        public List<AuditIssue> Issues { get; set; } = new();
    }

    public class AuditIssue
    {
        public string Type { get; set; } = "";
        public IssueSeverity Severity { get; set; }
        public string Message { get; set; } = "";
        public string? Sample { get; set; }
    }

    public enum AuditVerdict
    {
        Passed,
        Warning,
        Rejected
    }

    public enum IssueSeverity
    {
        Info,
        Warning,
        Error
    }

    internal class GarbleResult
    {
        public double GarbleRate { get; set; }
        public int GarbledCharCount { get; set; }
        public int TotalCharCount { get; set; }
        public int MaxConsecutiveUnknown { get; set; }
        public string GarbleSample { get; set; } = "";
    }

    internal class RepeatResult
    {
        public bool HasIssue { get; set; }
        public int MaxConsecutiveRepeat { get; set; }
        public double Ratio { get; set; }
        public string Sample { get; set; } = "";
    }
}
