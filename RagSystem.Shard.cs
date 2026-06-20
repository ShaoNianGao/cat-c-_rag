#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;
using RagSystem.Cache;

namespace RagSystem.Shard
{
    /// <summary>
    /// 分片管理器 v2 —— 二进制流式存储 + 偏移索引
    /// 
    /// 存储结构：
    ///   rag/
    ///   ├── index.json                        主索引（分片列表）
    ///   └── shard_<时间>_<uid>/               分片目录
    ///       ├── data.bin                      向量二进制流（Library A）
    ///       ├── data2.bin                     源数据二进制流（Library B）
    ///       └── offset.index                  偏移索引 JSON（uuid→偏移+元数据）
    /// 
    /// data.bin 单条格式：
    ///   [int32 dim][float[dim] vector]
    /// 
    /// data2.bin 单条格式：
    ///   [int32 textByteLen][utf8 bytes text]
    /// 
    /// offset.index 结构：
    ///   { entries: { uuid: { dataOffset, dataLength, data2Offset, data2Length,
    ///                        text, hash, timestamp, isDeleted, metadata } } }
    /// </summary>
    public class ShardManager
    {
        private static readonly Lazy<ShardManager> _instance =
            new Lazy<ShardManager>(() => new ShardManager());
        public static ShardManager Instance => _instance.Value;

        private readonly string _ragRoot;
        private readonly string _indexPath;
        private readonly object _lock = new();

        private MasterIndex? _masterIndex;

        private ShardManager()
        {
            _ragRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rag");
            _indexPath = Path.Combine(_ragRoot, "index.json");
        }

        #region 初始化

        /// <summary>
        /// 初始化：确保 rag/ 目录和 index.json 存在
        /// </summary>
        public MasterIndex Initialize()
        {
            if (!Directory.Exists(_ragRoot))
            {
                Directory.CreateDirectory(_ragRoot);
                Console.WriteLine($"[ShardManager] 创建 rag 目录: {_ragRoot}");
            }

            if (File.Exists(_indexPath))
            {
                try
                {
                    string json = File.ReadAllText(_indexPath);
                    _masterIndex = JsonSerializer.Deserialize<MasterIndex>(json);
                    Console.WriteLine($"[ShardManager] 加载主索引: {_masterIndex?.Shards.Count ?? 0} 个分片");
                    
                    // 扫描并恢复孤立分片（存在于磁盘但不在 index.json 中）
                    ScanAndRecoverOrphanShards();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ShardManager] 主索引损坏: {ex.Message}，将重建");
                    _masterIndex = null;
                }
            }

            if (_masterIndex == null)
            {
                _masterIndex = new MasterIndex
                {
                    CreatedAt = Now(),
                    UpdatedAt = Now(),
                    TotalEntries = 0,
                    Shards = new List<ShardInfo>()
                };
                
                // 新建索引时也要扫描磁盘上的分片
                ScanAndRecoverOrphanShards();
                
                SaveMasterIndex();
                Console.WriteLine("[ShardManager] 创建新主索引 index.json");
            }

            return _masterIndex;
        }

        /// <summary>
        /// 扫描磁盘上的分片目录，恢复不在 index.json 中的孤立分片
        /// </summary>
        private void ScanAndRecoverOrphanShards()
        {
            if (_masterIndex == null)
                _masterIndex = new MasterIndex { Shards = new List<ShardInfo>() };

            var registeredShardIds = new HashSet<string>(_masterIndex.Shards.Select(s => s.Id));
            var shardDirs = Directory.GetDirectories(_ragRoot, "shard_*");
            
            int recoveredCount = 0;
            foreach (var shardDir in shardDirs)
            {
                var shardId = Path.GetFileName(shardDir);
                if (registeredShardIds.Contains(shardId))
                    continue;

                // 检查是否是有效的分片目录（包含 data.bin 和 offset.index）
                var dataBinPath = Path.Combine(shardDir, "data.bin");
                var offsetIndexPath = Path.Combine(shardDir, "offset.index");
                
                if (!File.Exists(dataBinPath) || !File.Exists(offsetIndexPath))
                {
                    Console.WriteLine($"[ShardManager] 跳过分片 {shardId}: 缺少 data.bin 或 offset.index");
                    continue;
                }

                try
                {
                    // 读取 offset.index 获取分片信息
                    var offsetJson = File.ReadAllText(offsetIndexPath);
                    var offsetIndex = JsonSerializer.Deserialize<OffsetIndex>(offsetJson);
                    int entryCount = offsetIndex?.Entries?.Count ?? 0;

                    // 创建分片信息并添加到主索引
                    var recoveredShard = new ShardInfo
                    {
                        Id = shardId,
                        Path = shardDir,
                        CreatedAt = Directory.GetCreationTime(shardDir).ToString("yyyy-MM-dd HH:mm:ss"),
                        UpdatedAt = Directory.GetLastWriteTime(shardDir).ToString("yyyy-MM-dd HH:mm:ss"),
                        EntryCount = entryCount,
                        IsReadOnly = true  // 恢复的分片默认为只读
                    };

                    _masterIndex.Shards.Add(recoveredShard);
                    _masterIndex.TotalEntries += entryCount;
                    recoveredCount++;

                    Console.WriteLine($"[ShardManager] 恢复孤立分片: {shardId} ({entryCount} 条记录, readonly=true)");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ShardManager] 恢复分片 {shardId} 失败: {ex.Message}");
                }
            }

            if (recoveredCount > 0)
            {
                _masterIndex.TotalShards = _masterIndex.Shards.Count;
                _masterIndex.UpdatedAt = Now();
                SaveMasterIndex();
                Console.WriteLine($"[ShardManager] 共恢复 {recoveredCount} 个孤立分片，主索引已更新");
            }
        }

        /// <summary>

        #endregion

        #region 分片管理

        /// <summary>
        /// 获取当前活跃分片，已满则自动创建新分片
        /// </summary>
        public ShardInfo GetOrCreateActiveShard()
        {
            lock (_lock)
            {
                int threshold = ConfigManager.GetEnvInt("RAG_VECTOR_DB_SHARD_THRESHOLD", 100000);

                var active = _masterIndex!.Shards
                    .Where(s => !s.IsReadOnly)
                    .OrderByDescending(s => s.CreatedAt)
                    .FirstOrDefault();

                if (active != null && active.EntryCount < threshold)
                    return active;

                if (active != null)
                {
                    active.IsReadOnly = true;
                    Console.WriteLine($"[ShardManager] 分片 {active.Id} 已满 ({active.EntryCount}/{threshold})，标记只读");
                }

                var newShard = CreateNewShard();
                SaveMasterIndex();
                return newShard;
            }
        }

        private ShardInfo CreateNewShard()
        {
            string uid = Guid.NewGuid().ToString("N")[..12];
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string shardId = $"shard_{timestamp}_{uid}";
            string shardPath = Path.Combine(_ragRoot, shardId);

            Directory.CreateDirectory(shardPath);

            // 创建空的二进制文件
            string dataBin = Path.Combine(shardPath, "data.bin");
            string data2Bin = Path.Combine(shardPath, "data2.bin");
            if (!File.Exists(dataBin)) File.WriteAllBytes(dataBin, Array.Empty<byte>());
            if (!File.Exists(data2Bin)) File.WriteAllBytes(data2Bin, Array.Empty<byte>());

            // 创建空的偏移索引
            var offsetIndex = new OffsetIndex { ShardId = shardId, CreatedAt = Now(), UpdatedAt = Now() };
            SaveOffsetIndex(shardPath, offsetIndex);

            var info = new ShardInfo
            {
                Id = shardId,
                Path = shardPath,
                CreatedAt = Now(),
                UpdatedAt = Now(),
                EntryCount = 0,
                IsReadOnly = false
            };

            _masterIndex!.Shards.Add(info);
            _masterIndex.TotalShards = _masterIndex.Shards.Count;

            Console.WriteLine($"[ShardManager] 创建新分片: {shardId}");
            return info;
        }

        #endregion

        #region 写入操作

        /// <summary>
        /// 向分片添加一条数据
        /// 二进制追加写入 data.bin + data2.bin，记录偏移到 offset.index
        /// </summary>
        public string AddEntry(string shardId, float[] vector, string text,
            string? category = null, string? source = null,
            int chunkIndex = 0, int totalChunks = 0)
        {
            lock (_lock)
            {
                string shardPath = Path.Combine(_ragRoot, shardId);
                string entryId = Guid.NewGuid().ToString("N");
                string textHash = ComputeHash(text);
                string timestamp = Now();

                // 1. 追加写入 data.bin（向量）
                string dataBinPath = Path.Combine(shardPath, "data.bin");
                long dataOffset;
                int dataLength;
                using (var fs = new FileStream(dataBinPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8, false))
                {
                    dataOffset = fs.Position;
                    bw.Write(vector.Length);       // int32: 维度
                    foreach (float f in vector)
                        bw.Write(f);                // float[dim]: 向量值
                    dataLength = (int)(fs.Position - dataOffset);
                }

                // 2. 追加写入 data2.bin（源文本）
                string data2BinPath = Path.Combine(shardPath, "data2.bin");
                long data2Offset;
                int data2Length;
                byte[] textBytes = Encoding.UTF8.GetBytes(text);
                using (var fs = new FileStream(data2BinPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8, false))
                {
                    data2Offset = fs.Position;
                    bw.Write(textBytes.Length);    // int32: 文本字节长度
                    bw.Write(textBytes);            // utf8 bytes: 文本内容
                    data2Length = (int)(fs.Position - data2Offset);
                }

                // 3. 更新 offset.index
                var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                offsetIndex.Entries[entryId] = new OffsetEntry
                {
                    DataOffset = dataOffset,
                    DataLength = dataLength,
                    Data2Offset = data2Offset,
                    Data2Length = data2Length,
                    Hash = textHash,
                    Timestamp = timestamp,
                    IsDeleted = false,
                    Metadata = new EntryMetadata
                    {
                        Source = source ?? "",
                        Category = category ?? "",
                        ChunkIndex = chunkIndex,
                        TotalChunks = totalChunks
                    }
                };
                offsetIndex.UpdatedAt = Now();
                SaveOffsetIndex(shardPath, offsetIndex);

                // 4. 更新主索引计数
                UpdateShardCount(shardId, offsetIndex);

                // 5. 使向量内存缓存失效（分片数据已变更）
                VectorMemoryCache.Invalidate(shardId);

                return entryId;
            }
        }

        /// <summary>
        /// 批量添加数据（单次锁，高效写入）
        /// </summary>
        public List<string> AddEntries(string shardId, List<(float[] vector, string text)> items,
            string? source = null)
        {
            lock (_lock)
            {
                string shardPath = Path.Combine(_ragRoot, shardId);
                string dataBinPath = Path.Combine(shardPath, "data.bin");
                string data2BinPath = Path.Combine(shardPath, "data2.bin");
                var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                var entryIds = new List<string>();

                // 用单次 FileStream 打开批量追加
                using (var dataFs = new FileStream(dataBinPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var dataBw = new BinaryWriter(dataFs, Encoding.UTF8, false))
                using (var srcFs = new FileStream(data2BinPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var srcBw = new BinaryWriter(srcFs, Encoding.UTF8, false))
                {
                    foreach (var (vector, text) in items)
                    {
                        string entryId = Guid.NewGuid().ToString("N");
                        string textHash = ComputeHash(text);
                        string timestamp = Now();

                        // data.bin
                        long dataOffset = dataFs.Position;
                        dataBw.Write(vector.Length);
                        foreach (float f in vector)
                            dataBw.Write(f);
                        int dataLength = (int)(dataFs.Position - dataOffset);

                        // data2.bin
                        long data2Offset = srcFs.Position;
                        byte[] textBytes = Encoding.UTF8.GetBytes(text);
                        srcBw.Write(textBytes.Length);
                        srcBw.Write(textBytes);
                        int data2Length = (int)(srcFs.Position - data2Offset);

                        // offset.index entry
                        offsetIndex.Entries[entryId] = new OffsetEntry
                        {
                            DataOffset = dataOffset,
                            DataLength = dataLength,
                            Data2Offset = data2Offset,
                            Data2Length = data2Length,
                            Hash = textHash,
                            Timestamp = timestamp,
                            IsDeleted = false,
                            Metadata = new EntryMetadata { Source = source ?? "" }
                        };

                        entryIds.Add(entryId);
                    }
                }

                offsetIndex.UpdatedAt = Now();
                SaveOffsetIndex(shardPath, offsetIndex);
                UpdateShardCount(shardId, offsetIndex);

                // 使向量内存缓存失效（分片数据已变更）
                VectorMemoryCache.Invalidate(shardId);

                return entryIds;
            }
        }

        /// <summary>
        /// 带重试的批量添加数据（支持完整元数据）
        /// 用于大数据量入库场景：先缓存到内存，再批量写入磁盘
        /// </summary>
        public List<string> AddEntriesEx(string shardId, 
            List<(float[] vector, string text, string? category, string? source, int chunkIndex, int totalChunks)> items,
            int maxRetries = 3)
        {
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    return AddEntriesExCore(shardId, items);
                }
                catch (IOException ex) when (attempt < maxRetries && IsFileLockError(ex))
                {
                    int delay = (int)Math.Pow(2, attempt) * 50; // 50ms, 100ms, 200ms
                    Console.WriteLine($"[ShardManager] ⚠️ 文件锁定，{delay}ms 后重试 ({attempt + 1}/{maxRetries}): {ex.Message}");
                    Thread.Sleep(delay);
                }
            }
            throw new IOException($"写入分片 {shardId} 失败，已重试 {maxRetries} 次");
        }

        private List<string> AddEntriesExCore(string shardId,
            List<(float[] vector, string text, string? category, string? source, int chunkIndex, int totalChunks)> items)
        {
            lock (_lock)
            {
                string shardPath = Path.Combine(_ragRoot, shardId);
                string dataBinPath = Path.Combine(shardPath, "data.bin");
                string data2BinPath = Path.Combine(shardPath, "data2.bin");
                var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                var entryIds = new List<string>();

                // 单次 FileStream 打开批量追加
                using (var dataFs = new FileStream(dataBinPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var dataBw = new BinaryWriter(dataFs, Encoding.UTF8, false))
                using (var srcFs = new FileStream(data2BinPath, FileMode.Append, FileAccess.Write, FileShare.Read))
                using (var srcBw = new BinaryWriter(srcFs, Encoding.UTF8, false))
                {
                    foreach (var (vector, text, category, source, chunkIndex, totalChunks) in items)
                    {
                        string entryId = Guid.NewGuid().ToString("N");
                        string textHash = ComputeHash(text);
                        string timestamp = Now();

                        // data.bin
                        long dataOffset = dataFs.Position;
                        dataBw.Write(vector.Length);
                        foreach (float f in vector)
                            dataBw.Write(f);
                        int dataLength = (int)(dataFs.Position - dataOffset);

                        // data2.bin
                        long data2Offset = srcFs.Position;
                        byte[] textBytes = Encoding.UTF8.GetBytes(text);
                        srcBw.Write(textBytes.Length);
                        srcBw.Write(textBytes);
                        int data2Length = (int)(srcFs.Position - data2Offset);

                        // offset.index entry
                        offsetIndex.Entries[entryId] = new OffsetEntry
                        {
                            DataOffset = dataOffset,
                            DataLength = dataLength,
                            Data2Offset = data2Offset,
                            Data2Length = data2Length,
                            Hash = textHash,
                            Timestamp = timestamp,
                            IsDeleted = false,
                            Metadata = new EntryMetadata
                            {
                                Source = source ?? "",
                                Category = category ?? "",
                                ChunkIndex = chunkIndex,
                                TotalChunks = totalChunks
                            }
                        };

                        entryIds.Add(entryId);
                    }
                }

                offsetIndex.UpdatedAt = Now();
                SaveOffsetIndex(shardPath, offsetIndex);
                UpdateShardCount(shardId, offsetIndex);

                Console.WriteLine($"[ShardManager] 批量写入 {items.Count} 条到分片 {shardId}");
                
                // 使向量内存缓存失效（分片数据已变更）
                VectorMemoryCache.Invalidate(shardId);
                
                return entryIds;
            }
        }

        /// <summary>
        /// 判断是否为文件锁定错误
        /// </summary>
        private static bool IsFileLockError(IOException ex)
        {
            // HResult -2147024864 = 0x80070020 = ERROR_SHARING_VIOLATION
            // HResult -2147024863 = 0x80070021 = ERROR_LOCK_VIOLATION
            int hresult = ex.HResult & 0xFFFF;
            return hresult == 0x0020 || hresult == 0x0021 || 
                   ex.Message.Contains("being used by another process") ||
                   ex.Message.Contains("used by another process");
        }

        /// <summary>
        /// 带重试的单条写入（兼容旧接口）
        /// </summary>
        public string AddEntryWithRetry(string shardId, float[] vector, string text,
            string? category = null, string? source = null,
            int chunkIndex = 0, int totalChunks = 0,
            int maxRetries = 3)
        {
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    return AddEntry(shardId, vector, text, category, source, chunkIndex, totalChunks);
                }
                catch (IOException ex) when (attempt < maxRetries && IsFileLockError(ex))
                {
                    int delay = (int)Math.Pow(2, attempt) * 50;
                    Console.WriteLine($"[ShardManager] ⚠️ 文件锁定，{delay}ms 后重试 ({attempt + 1}/{maxRetries})");
                    Thread.Sleep(delay);
                }
            }
            throw new IOException($"写入分片 {shardId} 失败，已重试 {maxRetries} 次");
        }

        #endregion

        #region 读取操作（流式，不加载全量）

        /// <summary>
        /// 按 UUID 读取向量（流式局部读取 data.bin）
        /// </summary>
        public float[]? ReadVector(string shardId, string entryId)
        {
            string shardPath = Path.Combine(_ragRoot, shardId);
            var offsetIndex = LoadOffsetIndexFromPath(shardPath);
            if (!offsetIndex.Entries.TryGetValue(entryId, out var entry))
                return null;
            if (entry.IsDeleted)
                return null;

            string dataBinPath = Path.Combine(shardPath, "data.bin");
            using var fs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(entry.DataOffset, SeekOrigin.Begin);
            using var br = new BinaryReader(fs, Encoding.UTF8, false);

            int dim = br.ReadInt32();
            float[] vector = new float[dim];
            for (int i = 0; i < dim; i++)
                vector[i] = br.ReadSingle();
            return vector;
        }

        /// <summary>
        /// 按 UUID 读取源文本（流式局部读取 data2.bin）
        /// </summary>
        public string? ReadSourceText(string shardId, string entryId)
        {
            string shardPath = Path.Combine(_ragRoot, shardId);
            var offsetIndex = LoadOffsetIndexFromPath(shardPath);
            if (!offsetIndex.Entries.TryGetValue(entryId, out var entry))
                return null;
            if (entry.IsDeleted)
                return null;

            string data2BinPath = Path.Combine(shardPath, "data2.bin");
            using var fs = new FileStream(data2BinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(entry.Data2Offset, SeekOrigin.Begin);
            using var br = new BinaryReader(fs, Encoding.UTF8, false);

            int len = br.ReadInt32();
            byte[] bytes = br.ReadBytes(len);
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>
        /// 批量读取源文本（单次打开 data2.bin，按偏移 Seek 读取多条）
        /// 用于搜索后仅加载 Top-K 结果的文本，避免逐条打开文件
        /// </summary>
        public Dictionary<string, string> BatchReadSourceText(string shardId, IEnumerable<string> entryIds)
        {
            var result = new Dictionary<string, string>();
            string shardPath = Path.Combine(_ragRoot, shardId);
            var offsetIndex = LoadOffsetIndexFromPath(shardPath);
            string data2BinPath = Path.Combine(shardPath, "data2.bin");

            if (!File.Exists(data2BinPath))
                return result;

            using var fs = new FileStream(data2BinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs, Encoding.UTF8, false);

            foreach (var entryId in entryIds)
            {
                if (!offsetIndex.Entries.TryGetValue(entryId, out var entry))
                    continue;
                if (entry.IsDeleted)
                    continue;

                fs.Seek(entry.Data2Offset, SeekOrigin.Begin);
                int len = br.ReadInt32();
                byte[] bytes = br.ReadBytes(len);
                result[entryId] = Encoding.UTF8.GetString(bytes);
            }

            return result;
        }

        /// <summary>
        /// 获取分片中所有未删除的候选条目（优先内存缓存，降级磁盘IO）
        /// 线程安全：多个搜索线程可共享同一分片的缓存数据
        /// </summary>
        public List<SearchCandidate> GetShardCandidates(string shardId)
        {
            // 统一使用 _ragRoot + shardId 解析路径，不依赖 index.json 中可能过时的 shard.Path
            return VectorMemoryCache.GetOrLoad(shardId, _ragRoot);
        }

        /// <summary>
        /// 全量召回：遍历所有分片搜索 Top-K，按需从 data2.bin 加载文本
        /// </summary>
        /// <param name="queryVector">查询向量</param>
        /// <param name="topK">返回条数</param>
        /// <param name="threshold">最低相似度阈值</param>
        /// <returns>按相似度降序排列的结果列表（含文本）</returns>
        public List<SearchResult> Recall(float[] queryVector, int topK = 5, float threshold = 0.0f)
        {
            return Recall(queryVector, null, topK, threshold, useCache: true);
        }

        /// <summary>
        /// 向量召回（带缓存 + 多线程加速）
        /// </summary>
        /// <param name="queryVector">查询向量</param>
        /// <param name="queryText">查询文本（用于缓存，可为 null）</param>
        /// <param name="topK">返回条数</param>
        /// <param name="threshold">最低相似度阈值</param>
        /// <param name="useCache">是否使用缓存（默认 true，深度查询时设为 false）</param>
        /// <param name="cacheThreshold">缓存命中阈值（默认 0.85，相似查询直接返回缓存）</param>
        /// <returns>按相似度降序排列的结果列表（含文本）</returns>
        public List<SearchResult> Recall(
            float[] queryVector,
            string? queryText,
            int topK = 5,
            float threshold = 0.0f,
            bool useCache = true,
            float cacheThreshold = 0.85f)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // ── 阶段1: 查询缓存（如果启用）──
            if (useCache && queryText != null)
            {
                var cacheHits = Cache.QueryCacheManager.Instance.QueryCache(queryVector, topK, cacheThreshold);
                if (cacheHits.Count > 0)
                {
                    sw.Stop();
                    Console.WriteLine($"[Recall] 缓存命中: {cacheHits.Count} 条, 耗时 {sw.ElapsedMilliseconds}ms, 相似度 {cacheHits[0].Score:F3}");

                    // 将缓存结果转换为 SearchResult
                    return cacheHits[0].Results.Select(cr => new SearchResult
                    {
                        Id = cr.Id,
                        Score = cr.Score,
                        Text = cr.Text
                    }).ToList();
                }
            }

            // ── 阶段2: 全量向量检索（多线程加速）──
            var masterIndex = GetMasterIndex();
            var allCandidates = new List<SearchCandidate>();

            // 1. 遍历所有分片（包括只读历史分片），收集向量
            var shardStats = new List<(string id, int count, bool isReadonly)>();
            foreach (var shard in masterIndex.Shards)
            {
                var sw_shard = System.Diagnostics.Stopwatch.StartNew();
                var candidates = GetShardCandidates(shard.Id);
                sw_shard.Stop();
                
                shardStats.Add((shard.Id, candidates.Count, shard.IsReadOnly));
                allCandidates.AddRange(candidates);
                
                Console.WriteLine($"[Recall] 分片 {shard.Id}: {candidates.Count} 条向量, 加载耗时 {sw_shard.ElapsedMilliseconds}ms (readonly={shard.IsReadOnly})");
            }

            Console.WriteLine($"[Recall] 总计: {masterIndex.Shards.Count} 个分片, {allCandidates.Count} 条候选向量");

            if (allCandidates.Count == 0)
                return new List<SearchResult>();

            // 2. 向量搜索 Top-K（多线程加速，仅返回 Id + Score）
            var sw_search = System.Diagnostics.Stopwatch.StartNew();
            var results = VectorIndex.Search(queryVector, allCandidates, topK, threshold, useParallel: true);
            sw_search.Stop();
            
            Console.WriteLine($"[Recall] 向量搜索: 命中 {results.Count} 条, 搜索耗时 {sw_search.ElapsedMilliseconds}ms (并行={allCandidates.Count >= ConfigManager.GetEnvInt("RAG_SEARCH_PARALLEL_THRESHOLD", 50)})");

            if (results.Count == 0)
                return results;

            // 3. 按需从 data2.bin 批量加载文本
            var idsByShard = new Dictionary<string, List<string>>();
            foreach (var r in results)
            {
                // 根据 entryId 找到所属分片
                foreach (var shard in masterIndex.Shards)
                {
                    var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                    if (offsetIndex.Entries.ContainsKey(r.Id))
                    {
                        if (!idsByShard.ContainsKey(shard.Id))
                            idsByShard[shard.Id] = new List<string>();
                        idsByShard[shard.Id].Add(r.Id);
                        break;
                    }
                }
            }

            var textMap = new Dictionary<string, string>();
            foreach (var (shardId, ids) in idsByShard)
            {
                var texts = BatchReadSourceText(shardId, ids);
                Console.WriteLine($"[Recall] 文本加载: 分片 {shardId}, 请求 {ids.Count} 条, 实际加载 {texts.Count} 条");
                foreach (var kv in texts)
                    textMap[kv.Key] = kv.Value;
            }

            // 4. 填充文本、分片ID 和元数据
            // 构建 entryId → shardId 反向映射
            var entryToShard = new Dictionary<string, string>();
            var entryMetadata = new Dictionary<string, (string source, string category, int chunkIndex, int totalChunks, string timestamp)>();
            
            foreach (var (shardId, ids) in idsByShard)
            {
                var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shardId));
                foreach (var id in ids)
                {
                    entryToShard[id] = shardId;
                    
                    // 提取元数据
                    if (offsetIndex.Entries.TryGetValue(id, out var offsetEntry))
                    {
                        var meta = offsetEntry.Metadata ?? new EntryMetadata();
                        entryMetadata[id] = (meta.Source, meta.Category, meta.ChunkIndex, meta.TotalChunks, offsetEntry.Timestamp);
                    }
                }
            }

            foreach (var r in results)
            {
                if (textMap.TryGetValue(r.Id, out var text))
                    r.Text = text;
                if (entryToShard.TryGetValue(r.Id, out var sid))
                    r.ShardId = sid;
                if (entryMetadata.TryGetValue(r.Id, out var meta))
                {
                    r.Source = meta.source;
                    r.Category = meta.category;
                    r.ChunkIndex = meta.chunkIndex;
                    r.TotalChunks = meta.totalChunks;
                    r.Timestamp = meta.timestamp;
                }
            }

            sw.Stop();
            Console.WriteLine($"[Recall] 全量检索完成: {results.Count} 条结果, 总耗时 {sw.ElapsedMilliseconds}ms");
            
            // 打印结果分布
            var resultShardDist = results.GroupBy(r => r.ShardId).Select(g => $"{g.Key}: {g.Count()}条");
            Console.WriteLine($"[Recall] 结果分布: {string.Join(", ", resultShardDist)}");

            // 诊断日志：打印各分片来源分布和样本
            var emptyTextCount = results.Count(r => string.IsNullOrEmpty(r.Text));
            if (emptyTextCount > 0)
                Console.WriteLine($"[Recall] ⚠️ 空文本结果数: {emptyTextCount}");
            
            // 按来源统计
            var sourceDist = results.GroupBy(r => string.IsNullOrEmpty(r.Source) ? "(无来源)" : r.Source)
                .Select(g => $"{g.Key}: {g.Count()}条");
            Console.WriteLine($"[Recall] 来源分布: {string.Join(", ", sourceDist)}");
            
            // 打印前3条旧分片结果的文本预览
            foreach (var shard in masterIndex.Shards)
            {
                var shardResults = results.Where(r => r.ShardId == shard.Id).Take(3).ToList();
                if (shardResults.Count > 0)
                {
                    Console.WriteLine($"[Recall] 分片 {shard.Id} 前{shardResults.Count}条文本预览:");
                    foreach (var sr in shardResults)
                    {
                        var preview = sr.Text.Length > 80 ? sr.Text.Substring(0, 80) + "..." : sr.Text;
                        preview = preview.Replace("\r", "").Replace("\n", " ");
                        Console.WriteLine($"  [{sr.Score:F4}] source={sr.Source} text={preview}");
                    }
                }
            }

            // ── 阶段3: 写入缓存（如果启用）──
            if (useCache && queryText != null && results.Count > 0)
            {
                Task.Run(() =>
                {
                    try
                    {
                        Cache.QueryCacheManager.Instance.CacheQueryResult(queryText, queryVector, results);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Recall] 缓存写入失败: {ex.Message}");
                    }
                });
            }

            return results;
        }

        /// <summary>
        /// 深度查询（跳过缓存，直接检索全量数据）
        /// 用于需要查询历史旧数据或标记为不从缓存查的操作
        /// </summary>
        public List<SearchResult> RecallDeep(float[] queryVector, int topK = 5, float threshold = 0.0f)
        {
            return Recall(queryVector, null, topK, threshold, useCache: false);
        }

        /// <summary>
        /// 获取主索引
        /// </summary>
        public MasterIndex GetMasterIndex() => _masterIndex ?? Initialize();

        /// <summary>
        /// 获取 rag 目录路径
        /// </summary>
        public string GetRagRootPath() => _ragRoot;

        /// <summary>
        /// 获取分片的偏移索引（公开方法，按 shardId 查找）
        /// </summary>
        public OffsetIndex LoadOffsetIndexByShardId(string shardId)
        {
            string shardPath = Path.Combine(_ragRoot, shardId);
            return LoadOffsetIndexFromPath(shardPath);
        }

        #endregion

        #region 软删除

        /// <summary>
        /// 软删除：在 offset.index 中标记 isDeleted = true
        /// </summary>
        public bool SoftDelete(string shardId, string entryId)
        {
            lock (_lock)
            {
                string shardPath = Path.Combine(_ragRoot, shardId);
                var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                if (!offsetIndex.Entries.TryGetValue(entryId, out var entry))
                    return false;

                entry.IsDeleted = true;
                offsetIndex.UpdatedAt = Now();
                SaveOffsetIndex(shardPath, offsetIndex);
                UpdateShardCount(shardId, offsetIndex);
                return true;
            }
        }

        #endregion

        #region 去重

        /// <summary>
        /// 检查文本是否已存在（通过哈希去重，扫描 offset.index）
        /// </summary>
        public bool IsDuplicate(string text)
        {
            string hash = ComputeHash(text);
            foreach (var shard in _masterIndex!.Shards)
            {
                var offsetIndex = LoadOffsetIndexFromPath(shard.Id);
                if (offsetIndex.Entries.Values.Any(e => !e.IsDeleted && e.Hash == hash))
                    return true;
            }
            return false;
        }

        #endregion

        #region 重建库（预留方法）

        /// <summary>
        /// 重建分片：从 data.bin + data2.bin 重新生成 offset.index
        /// 用于索引损坏时恢复，或从备份重建
        /// </summary>
        public OffsetIndex RebuildShardIndex(string shardId)
        {
            lock (_lock)
            {
                string shardPath = Path.Combine(_ragRoot, shardId);
                string dataBinPath = Path.Combine(shardPath, "data.bin");
                string data2BinPath = Path.Combine(shardPath, "data2.bin");

                var newIndex = new OffsetIndex
                {
                    ShardId = shardId,
                    CreatedAt = Now(),
                    UpdatedAt = Now()
                };

                if (!File.Exists(dataBinPath) || !File.Exists(data2BinPath))
                {
                    Console.WriteLine($"[ShardManager] 分片 {shardId} 的二进制文件不存在，无法重建");
                    SaveOffsetIndex(shardPath, newIndex);
                    return newIndex;
                }

                // 流式遍历 data.bin 和 data2.bin，逐条重建索引
                using var dataFs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var dataBr = new BinaryReader(dataFs, Encoding.UTF8, false);
                using var srcFs = new FileStream(data2BinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var srcBr = new BinaryReader(srcFs, Encoding.UTF8, false);

                while (dataFs.Position < dataFs.Length && srcFs.Position < srcFs.Length)
                {
                    string entryId = Guid.NewGuid().ToString("N");

                    // 读取 data.bin 中一条
                    long dataOffset = dataFs.Position;
                    int dim = dataBr.ReadInt32();
                    float[] vector = new float[dim];
                    for (int i = 0; i < dim; i++)
                        vector[i] = dataBr.ReadSingle();
                    int dataLength = (int)(dataFs.Position - dataOffset);

                    // 读取 data2.bin 中一条
                    long data2Offset = srcFs.Position;
                    int textLen = srcBr.ReadInt32();
                    byte[] textBytes = srcBr.ReadBytes(textLen);
                    int data2Length = (int)(srcFs.Position - data2Offset);
                    string text = Encoding.UTF8.GetString(textBytes);

                    newIndex.Entries[entryId] = new OffsetEntry
                    {
                        DataOffset = dataOffset,
                        DataLength = dataLength,
                        Data2Offset = data2Offset,
                        Data2Length = data2Length,
                        Hash = ComputeHash(text),
                        Timestamp = Now(),
                        IsDeleted = false,
                        Metadata = new EntryMetadata()
                    };
                }

                SaveOffsetIndex(shardPath, newIndex);
                UpdateShardCount(shardId, newIndex);

                Console.WriteLine($"[ShardManager] 分片 {shardId} 重建完成: {newIndex.Entries.Count} 条");
                return newIndex;
            }
        }

        /// <summary>
        /// 重建全部分片索引
        /// </summary>
        public void RebuildAllShards()
        {
            foreach (var shard in _masterIndex!.Shards)
            {
                RebuildShardIndex(shard.Id);
            }
            SaveMasterIndex();
            Console.WriteLine("[ShardManager] 全部分片索引重建完成");
        }

        #endregion

        #region 内部 IO 方法

        private void UpdateShardCount(string shardId, OffsetIndex offsetIndex)
        {
            int activeCount = offsetIndex.Entries.Values.Count(e => !e.IsDeleted);
            var shardInfo = _masterIndex!.Shards.FirstOrDefault(s => s.Id == shardId);
            if (shardInfo != null)
            {
                shardInfo.EntryCount = activeCount;
                shardInfo.UpdatedAt = Now();
            }
            _masterIndex.TotalEntries = _masterIndex.Shards.Sum(s => s.EntryCount);
            _masterIndex.TotalShards = _masterIndex.Shards.Count;
            _masterIndex.UpdatedAt = Now();
            SaveMasterIndex();
        }

        private void SaveMasterIndex()
        {
            string json = JsonSerializer.Serialize(_masterIndex, JsonOpts.Indented);
            File.WriteAllText(_indexPath, json, Encoding.UTF8);
        }

        private OffsetIndex LoadOffsetIndexFromPath(string shardPath)
        {
            string path = Path.Combine(shardPath, "offset.index");
            if (!File.Exists(path))
                return new OffsetIndex { ShardId = Path.GetFileName(shardPath), CreatedAt = Now(), UpdatedAt = Now() };

            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<OffsetIndex>(json) ?? new OffsetIndex();
        }

        private void SaveOffsetIndex(string shardPath, OffsetIndex offsetIndex)
        {
            string path = Path.Combine(shardPath, "offset.index");
            string json = JsonSerializer.Serialize(offsetIndex, JsonOpts.Indented);
            File.WriteAllText(path, json, Encoding.UTF8);
        }

        /// <summary>
        /// SHA256 哈希，取前 16 位十六进制
        /// </summary>
        public static string ComputeHash(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLower()[..16];
        }

        private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        #endregion
    }

    #region 数据模型

    internal static class JsonOpts
    {
        public static readonly JsonSerializerOptions Indented = new()
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
    }

    /// <summary>主索引文件 (rag/index.json)</summary>
    public class MasterIndex
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = "2.0";

        [JsonPropertyName("created_at")]
        public string CreatedAt { get; set; } = "";

        [JsonPropertyName("updated_at")]
        public string UpdatedAt { get; set; } = "";

        [JsonPropertyName("total_shards")]
        public int TotalShards { get; set; } = 0;

        [JsonPropertyName("total_entries")]
        public int TotalEntries { get; set; } = 0;

        [JsonPropertyName("shards")]
        public List<ShardInfo> Shards { get; set; } = new();
    }

    /// <summary>分片摘要</summary>
    public class ShardInfo
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("path")]
        public string Path { get; set; } = "";

        [JsonPropertyName("created_at")]
        public string CreatedAt { get; set; } = "";

        [JsonPropertyName("updated_at")]
        public string UpdatedAt { get; set; } = "";

        [JsonPropertyName("entry_count")]
        public int EntryCount { get; set; } = 0;

        [JsonPropertyName("is_readonly")]
        public bool IsReadOnly { get; set; } = false;
    }

    /// <summary>偏移索引文件 (shard_xxx/offset.index)</summary>
    public class OffsetIndex
    {
        [JsonPropertyName("shard_id")]
        public string ShardId { get; set; } = "";

        [JsonPropertyName("created_at")]
        public string CreatedAt { get; set; } = "";

        [JsonPropertyName("updated_at")]
        public string UpdatedAt { get; set; } = "";

        /// <summary>uuid → 偏移条目（轻量级，仅存偏移 + 元数据）</summary>
        [JsonPropertyName("entries")]
        public Dictionary<string, OffsetEntry> Entries { get; set; } = new();
    }

    /// <summary>单条偏移索引记录</summary>
    public class OffsetEntry
    {
        [JsonPropertyName("data_offset")]
        public long DataOffset { get; set; }

        [JsonPropertyName("data_length")]
        public int DataLength { get; set; }

        [JsonPropertyName("data2_offset")]
        public long Data2Offset { get; set; }

        [JsonPropertyName("data2_length")]
        public int Data2Length { get; set; }

        /// <summary>源文本（不序列化到 JSON，按需从 data2.bin 流式加载）</summary>
        [JsonIgnore]
        public string Text { get; set; } = "";

        [JsonPropertyName("hash")]
        public string Hash { get; set; } = "";

        [JsonPropertyName("timestamp")]
        public string Timestamp { get; set; } = "";

        [JsonPropertyName("is_deleted")]
        public bool IsDeleted { get; set; } = false;

        [JsonPropertyName("metadata")]
        public EntryMetadata Metadata { get; set; } = new();
    }

    /// <summary>条目元数据（时间、哈希、删除标记、分类等）</summary>
    public class EntryMetadata
    {
        [JsonPropertyName("source")]
        public string Source { get; set; } = "";

        [JsonPropertyName("category")]
        public string Category { get; set; } = "";

        [JsonPropertyName("chunk_index")]
        public int ChunkIndex { get; set; }

        [JsonPropertyName("total_chunks")]
        public int TotalChunks { get; set; }
    }

    /// <summary>搜索候选条目</summary>
    public class SearchCandidate
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public float[] Vector { get; set; } = Array.Empty<float>();
    }

    /// <summary>搜索结果（含元数据，支持前端删除操作）</summary>
    public class SearchResult
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public float Score { get; set; }
        public string ShardId { get; set; } = "";
        public string Source { get; set; } = "";
        public string Category { get; set; } = "";
        public int ChunkIndex { get; set; }
        public int TotalChunks { get; set; }
        public string Timestamp { get; set; } = "";
    }

    #endregion
}
