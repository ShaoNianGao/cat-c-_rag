#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;

namespace RagSystem.FTS
{
    /// <summary>
    /// 轻量级全文检索引擎（类 FTS5 功能，纯 C# 实现）
    /// 
    /// 存储格式（二进制 + JSON 元数据）：
    ///   fts_meta.json     # 元数据：统计信息 + docId→长度 + term→文件偏移
    ///   fts_postings.bin  # 二进制倒排表：[docCount:int][docIdLen:int][docId:bytes][freq:int]...
    /// 
    /// 功能：
    ///   1. 倒排索引 + BM25 排序
    ///   2. 中英文混合分词（英文按词，中文 bigram）
    ///   3. 并行分词加速
    ///   4. 增量索引 + 批量索引
    /// 
    /// 设计原则：零第三方依赖，纯 .NET 内置 API
    /// </summary>
    public class FullTextSearch
    {
        private readonly string _metaPath;
        private readonly string _postingsPath;
        private readonly object _lock = new();

        private FTSMeta? _meta;
        private Dictionary<string, int>? _docLengths;   // docId → token 数量
        private Dictionary<string, long>? _termOffsets;  // term → postings.bin 偏移

        public FullTextSearch(string indexBasePath)
        {
            _metaPath = indexBasePath + ".meta.json";
            _postingsPath = indexBasePath + ".postings.bin";
            LoadOrCreateIndex();
        }

        #region 初始化与持久化

        private void LoadOrCreateIndex()
        {
            var dir = Path.GetDirectoryName(_metaPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(_metaPath) && File.Exists(_postingsPath))
            {
                try
                {
                    var json = ReadAllTextShared(_metaPath);
                    _meta = JsonSerializer.Deserialize<FTSMeta>(json);
                    if (_meta != null)
                    {
                        _docLengths = _meta.DocLengths.ToDictionary(kv => kv.Key, kv => kv.Value);
                        _termOffsets = _meta.TermOffsets.ToDictionary(kv => kv.Key, kv => kv.Value);
                        CuteLog.WriteLine($"[FTS] 加载索引成功: {_meta.DocCount} 篇文档, {_meta.TermCount} 个词条");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[FTS] 索引加载失败，重建: {ex.Message}");
                }
            }

            _meta = new FTSMeta();
            _docLengths = new Dictionary<string, int>();
            _termOffsets = new Dictionary<string, long>();
            SaveMeta();
            // 创建空的 postings 文件（使用共享读写+删除，避免后续并发冲突）
            using (var fs = new FileStream(_postingsPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
        }

        private void SaveMeta()
        {
            if (_meta == null || _docLengths == null || _termOffsets == null) return;

            try
            {
                _meta.DocCount = _docLengths.Count;
                _meta.TermCount = _termOffsets.Count;
                _meta.AvgDocLength = _docLengths.Count > 0 ? _docLengths.Values.Average(d => d) : 0;
                _meta.DocLengths = _docLengths.ToDictionary(kv => kv.Key, kv => kv.Value);
                _meta.TermOffsets = _termOffsets.ToDictionary(kv => kv.Key, kv => kv.Value);

                var options = new JsonSerializerOptions
                {
                    WriteIndented = false,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                var json = JsonSerializer.Serialize(_meta, options);
                WriteAllTextShared(_metaPath, json);
            }
            catch (Exception ex)
            {
                CuteLog.WriteLine($"[FTS] 元数据保存失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 以共享读写方式读取文本文件，避免与写入操作冲突
        /// </summary>
        private static string ReadAllTextShared(string path)
        {
            const int maxRetries = 20;
            Exception? lastException = null;

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs, Encoding.UTF8);
                    return reader.ReadToEnd();
                }
                catch (IOException ex) when (attempt < maxRetries)
                {
                    lastException = ex;
                    int delayMs = (int)Math.Pow(2, Math.Min(attempt, 6)) * 50 + Random.Shared.Next(0, 50);
                    Thread.Sleep(delayMs);
                }
            }

            throw new IOException($"读取文件失败: {path}，已重试 {maxRetries} 次，上次错误: {lastException?.Message}");
        }

        /// <summary>
        /// 以共享读写方式写入文本文件，避免与备份/读取冲突
        /// </summary>
        private static void WriteAllTextShared(string path, string content)
        {
            const int maxRetries = 20;
            Exception? lastException = null;
            byte[] bytes = Encoding.UTF8.GetBytes(content);

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                    return;
                }
                catch (IOException ex) when (attempt < maxRetries)
                {
                    lastException = ex;
                    int delayMs = (int)Math.Pow(2, Math.Min(attempt, 6)) * 50 + Random.Shared.Next(0, 50);
                    Thread.Sleep(delayMs);
                }
            }

            throw new IOException($"写入文件失败: {path}，已重试 {maxRetries} 次，上次错误: {lastException?.Message}");
        }

        #endregion

        #region 分词器

        /// <summary>
        /// 中英文混合分词
        /// - 英文：按空格/标点拆分为单词，转小写
        /// - 中文：按字符 bigram 切分
        /// </summary>
        public static List<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
                return tokens;

            text = text.Normalize(NormalizationForm.FormKC);

            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];

                if (char.IsLetterOrDigit(c) && !IsChinese(c))
                {
                    int start = i;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) && !IsChinese(text[i])))
                        i++;
                    string word = text.Substring(start, i - start).ToLowerInvariant();
                    if (word.Length >= 2)
                        tokens.Add(word);
                }
                else if (IsChinese(c))
                {
                    int start = i;
                    while (i < text.Length && IsChinese(text[i]))
                        i++;
                    string chinese = text.Substring(start, i - start);
                    for (int j = 0; j < chinese.Length - 1; j++)
                    {
                        tokens.Add(chinese.Substring(j, 2));
                    }
                    if (chinese.Length == 1)
                    {
                        tokens.Add(chinese);
                    }
                }
                else
                {
                    i++;
                }
            }

            return tokens;
        }

        private static bool IsChinese(char c)
        {
            return c >= '\u4e00' && c <= '\u9fff' ||
                   c >= '\u3400' && c <= '\u4dbf' ||
                   c >= '\uf900' && c <= '\ufaff';
        }

        #endregion

        #region 索引操作

        /// <summary>
        /// 添加或更新文档索引
        /// </summary>
        public void IndexDocument(string docId, string text)
        {
            if (string.IsNullOrWhiteSpace(docId) || string.IsNullOrWhiteSpace(text))
                return;

            lock (_lock)
            {
                var docs = new Dictionary<string, string> { { docId, text } };
                IndexDocumentsLocked(docs);
            }
        }

        /// <summary>
        /// 批量索引文档（并行分词加速 + 二进制存储）
        /// </summary>
        public void IndexDocuments(Dictionary<string, string> docs)
        {
            if (docs == null || docs.Count == 0 || _meta == null)
                return;

            lock (_lock)
            {
                IndexDocumentsLocked(docs);
            }
        }

        private void IndexDocumentsLocked(Dictionary<string, string> docs)
        {
            var docList = docs.ToList();
            int count = docList.Count;

            var docResults = new (string docId, List<string> tokens, Dictionary<string, int> termFreq)[count];

            Parallel.For(0, count, i =>
            {
                var (docId, text) = docList[i];
                if (string.IsNullOrWhiteSpace(docId) || string.IsNullOrWhiteSpace(text))
                {
                    docResults[i] = default;
                    return;
                }

                var tokens = Tokenize(text);
                if (tokens.Count == 0)
                {
                    docResults[i] = default;
                    return;
                }

                var termFreq = new Dictionary<string, int>();
                foreach (var token in tokens)
                {
                    if (!termFreq.ContainsKey(token))
                        termFreq[token] = 0;
                    termFreq[token]++;
                }

                docResults[i] = (docId, tokens, termFreq);
            });

            var termPostings = new Dictionary<string, Dictionary<string, int>>();
            for (int i = 0; i < count; i++)
            {
                var result = docResults[i];
                if (result.docId == null) continue;

                if (_docLengths!.ContainsKey(result.docId))
                {
                    RemoveDocumentLocked(result.docId);
                }

                _docLengths[result.docId] = result.tokens.Count;

                foreach (var (term, freq) in result.termFreq)
                {
                    if (!termPostings.ContainsKey(term))
                        termPostings[term] = new Dictionary<string, int>();
                    termPostings[term][result.docId] = freq;
                }
            }

            RewritePostings(termPostings);
            SaveMeta();
        }

        /// <summary>
        /// 重写 postings.bin（合并现有 + 新增的 term）
        /// </summary>
        private void RewritePostings(Dictionary<string, Dictionary<string, int>> newTermPostings)
        {
            var allTerms = new HashSet<string>(_termOffsets!.Keys);
            foreach (var term in newTermPostings.Keys)
                allTerms.Add(term);

            // 使用唯一临时文件名，避免多个 FTS 实例同时更新同一 postings 文件时互相覆盖/锁定
            string tmpPath = _postingsPath + ".tmp_" + Guid.NewGuid().ToString("N");
            string backupPath = _postingsPath + ".bak_" + Guid.NewGuid().ToString("N");
            var newOffsets = new Dictionary<string, long>();

            // 写入临时文件（使用 FileShare.ReadWrite | FileShare.Delete 允许并发读取/替换）
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, false))
            {
                foreach (var term in allTerms)
                {
                    var postings = new Dictionary<string, int>();

                    if (_termOffsets.TryGetValue(term, out var oldOffset))
                    {
                        var oldPostings = ReadPostingsAt(oldOffset);
                        foreach (var (docId, freq) in oldPostings)
                            postings[docId] = freq;
                    }

                    if (newTermPostings.TryGetValue(term, out var newDocs))
                    {
                        foreach (var (docId, freq) in newDocs)
                            postings[docId] = freq;
                    }

                    if (postings.Count == 0) continue;

                    newOffsets[term] = fs.Position;

                    bw.Write(postings.Count);
                    foreach (var (docId, freq) in postings)
                    {
                        byte[] idBytes = Encoding.UTF8.GetBytes(docId);
                        bw.Write(idBytes.Length);
                        bw.Write(idBytes);
                        bw.Write(freq);
                    }
                }

                bw.Flush();
                fs.Flush(true);
            }

            // 原子替换 postings.bin（带重试，避免与备份/读取冲突）
            ReplacePostingsFileWithRetry(tmpPath, backupPath);

            _termOffsets = newOffsets;
        }

        /// <summary>
        /// 原子替换 postings.bin，带重试机制
        /// </summary>
        private void ReplacePostingsFileWithRetry(string tmpPath, string backupPath)
        {
            const int maxRetries = 20;
            Exception? lastException = null;

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    if (File.Exists(_postingsPath))
                    {
                        File.Replace(tmpPath, _postingsPath, backupPath, true);
                    }
                    else
                    {
                        File.Move(tmpPath, _postingsPath);
                    }

                    // 清理本次的临时/备份文件
                    try { File.Delete(tmpPath); } catch { }
                    try { File.Delete(backupPath); } catch { }

                    // 清理历史残留的临时/备份文件（防止之前进程崩溃遗留）
                    CleanupPostingsTempFiles();

                    return;
                }
                catch (IOException ex) when (attempt < maxRetries)
                {
                    lastException = ex;
                    int delayMs = (int)Math.Pow(2, Math.Min(attempt, 6)) * 50 + Random.Shared.Next(0, 50);
                    CuteLog.WriteLine($"[FTS] ⚠️ postings 文件替换被锁定，{delayMs}ms 后重试 ({attempt + 1}/{maxRetries})");
                    Thread.Sleep(delayMs);
                }
            }

            throw new IOException($"替换 postings 文件失败，已重试 {maxRetries} 次，上次错误: {lastException?.Message}");
        }

        /// <summary>
        /// 清理 postings.bin 历史残留的临时/备份文件
        /// </summary>
        private void CleanupPostingsTempFiles()
        {
            try
            {
                var dir = Path.GetDirectoryName(_postingsPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    return;

                var fileName = Path.GetFileName(_postingsPath);
                foreach (var file in Directory.GetFiles(dir))
                {
                    var name = Path.GetFileName(file);
                    if (name.StartsWith(fileName + ".tmp_", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(fileName + ".bak_", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 从指定偏移读取倒排表
        /// </summary>
        private Dictionary<string, int> ReadPostingsAt(long offset)
        {
            var result = new Dictionary<string, int>();
            // 允许其他线程在读取期间原子替换该文件（File.Replace 需要删除共享）
            using var fs = new FileStream(_postingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs, Encoding.UTF8, false);

            fs.Seek(offset, SeekOrigin.Begin);
            int docCount = br.ReadInt32();

            for (int i = 0; i < docCount; i++)
            {
                int idLen = br.ReadInt32();
                byte[] idBytes = br.ReadBytes(idLen);
                int freq = br.ReadInt32();
                string docId = Encoding.UTF8.GetString(idBytes);
                result[docId] = freq;
            }

            return result;
        }

        /// <summary>
        /// 删除文档
        /// </summary>
        public void RemoveDocument(string docId)
        {
            lock (_lock)
            {
                RemoveDocumentLocked(docId);
            }
        }

        private void RemoveDocumentLocked(string docId)
        {
            if (_docLengths == null || !_docLengths.ContainsKey(docId))
                return;

            _docLengths.Remove(docId);

            var termsToUpdate = new Dictionary<string, Dictionary<string, int>>();
            var termsToRemove = new List<string>();

            foreach (var (term, offset) in _termOffsets!)
            {
                var postings = ReadPostingsAt(offset);
                if (postings.ContainsKey(docId))
                {
                    postings.Remove(docId);
                    if (postings.Count == 0)
                    {
                        termsToRemove.Add(term);
                    }
                    else
                    {
                        termsToUpdate[term] = postings;
                    }
                }
            }

            if (termsToUpdate.Count > 0 || termsToRemove.Count > 0)
            {
                RewritePostingsRemove(termsToUpdate, termsToRemove);
                SaveMeta();
            }
        }

        private void RewritePostingsRemove(
            Dictionary<string, Dictionary<string, int>> termsToUpdate,
            List<string> termsToRemove)
        {
            var removeSet = new HashSet<string>(termsToRemove);

            // v1.1 修复：原实现用固定临时文件名、以 FileShare.None 打开，并且在文件流尚未关闭时就移动它，
            // 在 Windows 上必然抛“文件正被另一进程使用”，导致删除条目失败。
            // 改为与新增路径一致：唯一临时文件 → 写完并关闭 → 带重试的原子替换。
            string tmpPath = _postingsPath + ".tmp_" + Guid.NewGuid().ToString("N");
            string backupPath = _postingsPath + ".bak_" + Guid.NewGuid().ToString("N");
            var newOffsets = new Dictionary<string, long>();

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, false))
            {
                foreach (var (term, offset) in _termOffsets!)
                {
                    if (removeSet.Contains(term)) continue;

                    Dictionary<string, int> postings;
                    if (termsToUpdate.TryGetValue(term, out var updatedPostings))
                    {
                        postings = updatedPostings;
                    }
                    else
                    {
                        postings = ReadPostingsAt(offset);
                    }

                    newOffsets[term] = fs.Position;
                    bw.Write(postings.Count);
                    foreach (var (docId, freq) in postings)
                    {
                        byte[] idBytes = Encoding.UTF8.GetBytes(docId);
                        bw.Write(idBytes.Length);
                        bw.Write(idBytes);
                        bw.Write(freq);
                    }
                }

                bw.Flush();
                fs.Flush(true);
            }

            ReplacePostingsFileWithRetry(tmpPath, backupPath);

            _termOffsets = newOffsets;
        }

        /// <summary>
        /// 持久化到磁盘
        /// </summary>
        public void Flush()
        {
            lock (_lock)
            {
                SaveMeta();
            }
        }

        /// <summary>
        /// 清空索引
        /// </summary>
        public void Clear()
        {
            lock (_lock)
            {
                _meta = new FTSMeta();
                _docLengths = new Dictionary<string, int>();
                _termOffsets = new Dictionary<string, long>();
                SaveMeta();
                File.Create(_postingsPath).Dispose();
            }
        }

        #endregion

        #region BM25 搜索

        private const double K1 = 1.5;
        private const double B = 0.75;

        /// <summary>
        /// BM25 搜索
        /// </summary>
        public List<FTSResult> Search(string query, int topK = 10, double minScore = 0.0)
        {
            if (string.IsNullOrWhiteSpace(query) || _meta == null || _docLengths == null || _termOffsets == null)
                return new List<FTSResult>();

            var queryTokens = Tokenize(query);
            if (queryTokens.Count == 0)
                return new List<FTSResult>();

            lock (_lock)
            {
                double avgdl = _meta.AvgDocLength > 0 ? _meta.AvgDocLength : 1;
                int N = _docLengths.Count;

                var docScores = new Dictionary<string, double>();
                var docMatchTerms = new Dictionary<string, List<string>>();

                foreach (var term in queryTokens)
                {
                    if (!_termOffsets.TryGetValue(term, out var offset))
                        continue;

                    var postings = ReadPostingsAt(offset);
                    if (postings.Count == 0) continue;

                    int df = postings.Count;
                    double idf = Math.Log((N - df + 0.5) / (df + 0.5) + 1);

                    foreach (var (docId, tf) in postings)
                    {
                        if (!_docLengths.TryGetValue(docId, out int docLen))
                            continue;

                        double dl = docLen;
                        double tfNorm = tf * (K1 + 1) / (tf + K1 * (1 - B + B * dl / avgdl));
                        double score = idf * tfNorm;

                        if (!docScores.ContainsKey(docId))
                        {
                            docScores[docId] = 0;
                            docMatchTerms[docId] = new List<string>();
                        }
                        docScores[docId] += score;
                        docMatchTerms[docId].Add(term);
                    }
                }

                var results = docScores
                    .Where(kv => kv.Value >= minScore)
                    .OrderByDescending(kv => kv.Value)
                    .Take(topK)
                    .Select(kv => new FTSResult
                    {
                        DocId = kv.Key,
                        Score = kv.Value,
                        MatchedTerms = docMatchTerms.GetValueOrDefault(kv.Key, new List<string>()),
                        TextPreview = ""
                    })
                    .ToList();

                return results;
            }
        }

        /// <summary>
        /// 获取索引统计信息
        /// </summary>
        public FTSStats GetStats()
        {
            lock (_lock)
            {
                return new FTSStats
                {
                    DocCount = _meta?.DocCount ?? 0,
                    TermCount = _meta?.TermCount ?? 0,
                    AvgDocLength = _meta?.AvgDocLength ?? 0
                };
            }
        }

        #endregion
    }

    #region 数据模型

    public class FTSMeta
    {
        [JsonPropertyName("doc_count")]
        public int DocCount { get; set; }

        [JsonPropertyName("term_count")]
        public int TermCount { get; set; }

        [JsonPropertyName("avg_doc_length")]
        public double AvgDocLength { get; set; }

        [JsonPropertyName("doc_lengths")]
        public Dictionary<string, int> DocLengths { get; set; } = new();

        [JsonPropertyName("term_offsets")]
        public Dictionary<string, long> TermOffsets { get; set; } = new();
    }

    public class FTSResult
    {
        public string DocId { get; set; } = "";
        public double Score { get; set; }
        public List<string> MatchedTerms { get; set; } = new();
        public string TextPreview { get; set; } = "";
    }

    public class FTSStats
    {
        public int DocCount { get; set; }
        public int TermCount { get; set; }
        public double AvgDocLength { get; set; }
    }

    #endregion
}
