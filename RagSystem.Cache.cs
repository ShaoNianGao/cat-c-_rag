#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;
using RagSystem.Shard;
using RagSystem.FTS;

namespace RagSystem.Cache
{
    /// <summary>
    /// 查询结果缓存数据库（LRU 策略 + 双索引）
    /// 
    /// 功能：
    ///   1. 缓存查询结果，最多 1000 条（可配置）
    ///   2. 新数据优先，超出上限的旧数据自动 LRU 淘汰
    ///   3. 向量索引：支持快速相似度匹配（QueryCache）
    ///   4. FTS 全文索引：支持关键词快速检索（QueryCacheFTS）
    ///   5. 查询时优先查缓存，命中则直接返回
    ///   6. 短查询优先 FTS 查缓存，长查询走向量相似度
    ///   7. 支持跳过缓存的深度查询模式
    /// 
    /// 文件结构：
    ///   cache/
    ///     ├── cache.json              # 缓存元数据（LRU 顺序 + 查询文本 + 结果列表）
    ///     ├── vectors.bin             # 向量数据（二进制，float32）
    ///     ├── cache_fts.meta.json     # FTS 元数据（doc长度 + term偏移）
    ///     └── cache_fts.postings.bin  # FTS 倒排表（二进制）
    /// </summary>
    public class QueryCacheManager
    {
        private static readonly Lazy<QueryCacheManager> _defaultInstance = new Lazy<QueryCacheManager>(() =>
        {
            var ragRoot = ConfigManager.GetEnv("RAG_DATA_ROOT", "rag_data");
            return new QueryCacheManager(Path.Combine(ragRoot, "cache"));
        });
        public static QueryCacheManager Instance => _defaultInstance.Value;

        private readonly string _cacheDir;
        private readonly string _metadataPath;
        private readonly string _vectorsPath;
        private readonly int _maxEntries;
        private readonly ReaderWriterLockSlim _lock = new();

        private CacheMetadata? _metadata;
        private Dictionary<string, float[]> _vectorIndex = new();
        private FullTextSearch? _ftsIndex;

        /// <summary>
        /// 创建查询缓存管理器实例
        /// </summary>
        /// <param name="cacheDir">缓存目录路径</param>
        public QueryCacheManager(string cacheDir)
        {
            _maxEntries = ConfigManager.GetEnvInt("RAG_CACHE_MAX_ENTRIES", 1000);
            _cacheDir = cacheDir;
            _metadataPath = Path.Combine(_cacheDir, "cache.json");
            _vectorsPath = Path.Combine(_cacheDir, "vectors.bin");
            var ftsBasePath = Path.Combine(_cacheDir, "cache_fts");

            EnsureCacheInitialized();
            _ftsIndex = new FullTextSearch(ftsBasePath);
            RebuildFTSIndex();
        }

        /// <summary>
        /// 确保缓存已初始化（自动创建目录和索引）
        /// </summary>
        private void EnsureCacheInitialized()
        {
            if (!Directory.Exists(_cacheDir))
            {
                Directory.CreateDirectory(_cacheDir);
                CuteLog.WriteLine($"[Cache] 创建缓存目录: {_cacheDir}");
            }

            LoadMetadata();
            LoadVectorIndex();
        }

        /// <summary>
        /// 加载缓存元数据
        /// </summary>
        private void LoadMetadata()
        {
            if (File.Exists(_metadataPath))
            {
                try
                {
                    var json = File.ReadAllText(_metadataPath, Encoding.UTF8);
                    _metadata = JsonSerializer.Deserialize<CacheMetadata>(json);
                    CuteLog.WriteLine($"[Cache] 加载元数据: {_metadata?.Entries.Count ?? 0} 条缓存");
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[Cache] 元数据加载失败，重建: {ex.Message}");
                    _metadata = new CacheMetadata();
                }
            }
            else
            {
                _metadata = new CacheMetadata();
                SaveMetadata();
            }
        }

        /// <summary>
        /// 保存缓存元数据
        /// </summary>
        private void SaveMetadata()
        {
            try
            {
                var json = JsonSerializer.Serialize(_metadata, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                File.WriteAllText(_metadataPath, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                CuteLog.WriteLine($"[Cache] 元数据保存失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 加载向量索引到内存
        /// </summary>
        private void LoadVectorIndex()
        {
            _vectorIndex.Clear();

            if (!File.Exists(_vectorsPath) || _metadata == null || _metadata.Entries.Count == 0)
                return;

            try
            {
                using var fs = File.OpenRead(_vectorsPath);
                using var br = new BinaryReader(fs);

                foreach (var entry in _metadata.Entries)
                {
                    if (fs.Position < fs.Length)
                    {
                        int dim = br.ReadInt32();
                        float[] vec = new float[dim];
                        for (int i = 0; i < dim; i++)
                        {
                            vec[i] = br.ReadSingle();
                        }
                        _vectorIndex[entry.Id] = vec;
                    }
                }

                CuteLog.WriteLine($"[Cache] 加载向量索引: {_vectorIndex.Count} 条");
            }
            catch (Exception ex)
            {
                CuteLog.WriteLine($"[Cache] 向量索引加载失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 保存所有向量到磁盘
        /// </summary>
        private void SaveVectorIndex()
        {
            if (_metadata == null)
                return;

            try
            {
                using var fs = File.Create(_vectorsPath);
                using var bw = new BinaryWriter(fs);

                foreach (var entry in _metadata.Entries)
                {
                    if (_vectorIndex.TryGetValue(entry.Id, out var vec))
                    {
                        bw.Write(vec.Length);
                        foreach (var v in vec)
                        {
                            bw.Write(v);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CuteLog.WriteLine($"[Cache] 向量索引保存失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 查询缓存（LRU 命中则移动到头部）
        /// </summary>
        /// <param name="queryVector">查询向量</param>
        /// <param name="topK">返回条数</param>
        /// <param name="threshold">最低相似度阈值</param>
        /// <returns>缓存命中的结果（按相似度降序），未命中返回空列表</returns>
        public List<CacheHitResult> QueryCache(float[] queryVector, int topK = 5, float threshold = 0.7f)
        {
            _lock.EnterReadLock();
            try
            {
                if (_metadata == null || _metadata.Entries.Count == 0)
                    return new List<CacheHitResult>();

                // 在缓存中搜索相似向量
                var candidates = _metadata.Entries
                    .Where(e => _vectorIndex.ContainsKey(e.Id))
                    .Select(e => new
                    {
                        Entry = e,
                        Vector = _vectorIndex[e.Id]
                    })
                    .ToList();

                if (candidates.Count == 0)
                    return new List<CacheHitResult>();

                // 计算相似度
                var scored = candidates
                    .Select(c => new
                    {
                        c.Entry,
                        Score = VectorIndex.CosineSimilarity(queryVector, c.Vector)
                    })
                    .Where(x => x.Score >= threshold)
                    .OrderByDescending(x => x.Score)
                    .Take(topK)
                    .ToList();

                if (scored.Count == 0)
                    return new List<CacheHitResult>();

                // 更新 LRU 顺序（命中的移到头部）
                var hitIds = scored.Select(x => x.Entry.Id).ToHashSet();
                _lock.ExitReadLock();
                _lock.EnterWriteLock();

                foreach (var id in hitIds)
                {
                    var entry = _metadata.Entries.FirstOrDefault(e => e.Id == id);
                    if (entry != null)
                    {
                        _metadata.Entries.Remove(entry);
                        entry.LastAccessTime = DateTime.Now;
                        _metadata.Entries.Insert(0, entry);
                    }
                }
                SaveMetadata();

                _lock.ExitWriteLock();
                _lock.EnterReadLock();

                return scored.Select(x => new CacheHitResult
                {
                    Id = x.Entry.Id,
                    Query = x.Entry.Query,
                    Results = x.Entry.Results,
                    Score = x.Score,
                    CachedTime = x.Entry.CachedTime,
                    LastAccessTime = x.Entry.LastAccessTime
                }).ToList();
            }
            finally
            {
                if (_lock.IsReadLockHeld)
                    _lock.ExitReadLock();
            }
        }

        /// <summary>
        /// 将查询结果写入缓存（新数据优先，超出上限丢弃旧数据）
        /// </summary>
        /// <param name="query">查询文本</param>
        /// <param name="queryVector">查询向量</param>
        /// <param name="results">查询结果</param>
        public void CacheQueryResult(string query, float[] queryVector, List<SearchResult> results)
        {
            if (results == null || results.Count == 0)
                return;

            _lock.EnterWriteLock();
            try
            {
                // 生成缓存 ID（基于查询文本的 hash）
                string cacheId = $"cache_{DateTime.Now:yyyyMMddHHmmss}_{Guid.NewGuid():N}"[..32];

                // 创建新缓存条目
                var newEntry = new CacheEntry
                {
                    Id = cacheId,
                    Query = query,
                    Results = results.Select(r => new CachedResult
                    {
                        Id = r.Id,
                        Score = r.Score,
                        Text = r.Text ?? ""
                    }).ToList(),
                    CachedTime = DateTime.Now,
                    LastAccessTime = DateTime.Now
                };

                // 插入到头部（最新）
                _metadata!.Entries.Insert(0, newEntry);
                _vectorIndex[cacheId] = queryVector;

                // LRU 淘汰：超出上限时删除尾部旧数据
                while (_metadata.Entries.Count > _maxEntries)
                {
                    var oldEntry = _metadata.Entries[_metadata.Entries.Count - 1];
                    _metadata.Entries.RemoveAt(_metadata.Entries.Count - 1);
                    _vectorIndex.Remove(oldEntry.Id);
                    if (_ftsIndex != null)
                    {
                        _ftsIndex.RemoveDocument(oldEntry.Id);
                        for (int i = 0; i < oldEntry.Results.Count; i++)
                        {
                            _ftsIndex.RemoveDocument($"{oldEntry.Id}_r{i}");
                        }
                        _ftsIndex.Flush();
                    }
                    CuteLog.WriteLine($"[Cache] LRU 淘汰: {oldEntry.Id}");
                }

                SaveMetadata();
                SaveVectorIndex();

                if (_ftsIndex != null)
                {
                    int idx = 0;
                    foreach (var r in results)
                    {
                        string docId = $"{cacheId}_r{idx}";
                        string text = r.Text ?? "";
                        _ftsIndex.IndexDocument(docId, text);
                        idx++;
                    }
                    _ftsIndex.IndexDocument(cacheId, query);
                    _ftsIndex.Flush();
                }

                CuteLog.WriteLine($"[Cache] 缓存写入: {cacheId} ({results.Count} 条结果), 当前缓存: {_metadata.Entries.Count}/{_maxEntries}");
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        /// <summary>
        /// 清空缓存
        /// </summary>
        public void ClearCache()
        {
            _lock.EnterWriteLock();
            try
            {
                _metadata!.Entries.Clear();
                _vectorIndex.Clear();
                _ftsIndex?.Clear();
                SaveMetadata();
                SaveVectorIndex();
                Console.WriteLine("[Cache] 缓存已清空");
            }
            finally
            {
                _lock.ExitWriteLock();
            }
        }

        /// <summary>
        /// 获取缓存统计信息
        /// </summary>
        public CacheStats GetStats()
        {
            _lock.EnterReadLock();
            try
            {
                var ftsStats = _ftsIndex?.GetStats();
                return new CacheStats
                {
                    TotalEntries = _metadata?.Entries.Count ?? 0,
                    MaxEntries = _maxEntries,
                    VectorCount = _vectorIndex.Count,
                    OldestEntry = _metadata?.Entries.LastOrDefault()?.LastAccessTime,
                    NewestEntry = _metadata?.Entries.FirstOrDefault()?.CachedTime,
                    FtsDocCount = ftsStats?.DocCount ?? 0,
                    FtsTermCount = ftsStats?.TermCount ?? 0
                };
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }

        /// <summary>
        /// 重建 FTS 索引（从现有缓存数据）
        /// </summary>
        private void RebuildFTSIndex()
        {
            if (_ftsIndex == null || _metadata == null || _metadata.Entries.Count == 0)
                return;

            try
            {
                var docs = new Dictionary<string, string>();
                foreach (var entry in _metadata.Entries)
                {
                    docs[entry.Id] = entry.Query;
                    int idx = 0;
                    foreach (var r in entry.Results)
                    {
                        docs[$"{entry.Id}_r{idx}"] = r.Text ?? "";
                        idx++;
                    }
                }
                _ftsIndex.Clear();
                _ftsIndex.IndexDocuments(docs);
                _ftsIndex.Flush();
                CuteLog.WriteLine($"[Cache] FTS 索引重建完成: {docs.Count} 篇文档");
            }
            catch (Exception ex)
            {
                CuteLog.WriteLine($"[Cache] FTS 索引重建失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 使用 FTS 全文检索查询缓存（短查询优先使用）
        /// </summary>
        /// <param name="query">查询文本</param>
        /// <param name="topK">返回条数</param>
        /// <returns>缓存命中的结果列表，未命中返回空列表</returns>
        public List<CacheFTSHitResult> QueryCacheFTS(string query, int topK = 5)
        {
            if (_ftsIndex == null || string.IsNullOrWhiteSpace(query))
                return new List<CacheFTSHitResult>();

            _lock.EnterReadLock();
            try
            {
                var ftsResults = _ftsIndex.Search(query, topK * 10, 0.0);
                if (ftsResults.Count == 0)
                    return new List<CacheFTSHitResult>();

                var hitCacheEntries = new Dictionary<string, (CacheEntry entry, double maxScore, int matchCount)>();

                foreach (var fr in ftsResults)
                {
                    string cacheId;
                    if (fr.DocId.Contains("_r"))
                    {
                        cacheId = fr.DocId.Substring(0, fr.DocId.LastIndexOf("_r"));
                    }
                    else
                    {
                        cacheId = fr.DocId;
                    }

                    var entry = _metadata?.Entries.FirstOrDefault(e => e.Id == cacheId);
                    if (entry == null) continue;

                    if (!hitCacheEntries.ContainsKey(cacheId))
                    {
                        hitCacheEntries[cacheId] = (entry, fr.Score, 1);
                    }
                    else
                    {
                        var existing = hitCacheEntries[cacheId];
                        hitCacheEntries[cacheId] = (
                            existing.entry,
                            Math.Max(existing.maxScore, fr.Score),
                            existing.matchCount + 1
                        );
                    }
                }

                var sortedHits = hitCacheEntries
                    .OrderByDescending(kv => kv.Value.maxScore)
                    .ThenByDescending(kv => kv.Value.matchCount)
                    .Take(topK)
                    .Select(kv => new CacheFTSHitResult
                    {
                        CacheEntry = kv.Value.entry,
                        FtsScore = kv.Value.maxScore,
                        MatchCount = kv.Value.matchCount
                    })
                    .ToList();

                if (sortedHits.Count > 0)
                {
                    CuteLog.WriteLine($"[Cache] FTS 缓存命中: {sortedHits.Count} 条, 最高分数: {sortedHits[0].FtsScore:F3}");
                }

                return sortedHits;
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }
    }

    #region 数据模型

    public class CacheMetadata
    {
        [JsonPropertyName("entries")]
        public List<CacheEntry> Entries { get; set; } = new();

        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0";
    }

    public class CacheEntry
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("query")]
        public string Query { get; set; } = "";

        [JsonPropertyName("results")]
        public List<CachedResult> Results { get; set; } = new();

        [JsonPropertyName("cached_time")]
        public DateTime CachedTime { get; set; }

        [JsonPropertyName("last_access_time")]
        public DateTime LastAccessTime { get; set; }
    }

    public class CachedResult
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("score")]
        public float Score { get; set; }

        [JsonPropertyName("text")]
        public string Text { get; set; } = "";
    }

    public class CacheHitResult
    {
        public string Id { get; set; } = "";
        public string Query { get; set; } = "";
        public List<CachedResult> Results { get; set; } = new();
        public float Score { get; set; }
        public DateTime CachedTime { get; set; }
        public DateTime LastAccessTime { get; set; }
    }

    public class CacheStats
    {
        public int TotalEntries { get; set; }
        public int MaxEntries { get; set; }
        public int VectorCount { get; set; }
        public DateTime? OldestEntry { get; set; }
        public DateTime? NewestEntry { get; set; }
        public int FtsDocCount { get; set; }
        public int FtsTermCount { get; set; }
    }

    public class CacheFTSHitResult
    {
        public CacheEntry CacheEntry { get; set; } = new();
        public double FtsScore { get; set; }
        public int MatchCount { get; set; }
    }

    #endregion
}
