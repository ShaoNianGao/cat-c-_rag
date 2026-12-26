#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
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
using RagSystem.FTS;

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
    ///       ├── data3.bin                     图片二进制流（Library C，v1.1 新增，仅含图片的分片才创建）
    ///       └── offset.index                  偏移索引 JSON（uuid→偏移+元数据）
    /// 
    /// data.bin 单条格式：
    ///   文本向量：[int32 dim][float[dim] vector]
    ///   图片向量：[0xFF 'C' 'A' 'T'][byte kind=1][byte version=1][uint16 reserved][int32 dim][float[dim] vector]
    ///             （图片向量带 8 字节标头，用于与文本向量区分；详见 RagSystem.Shard.Mixed.cs）
    /// 
    /// data2.bin 单条格式：
    ///   [int32 textByteLen][utf8 bytes text]
    /// 
    /// data3.bin 单条格式：
    ///   [int32 metaByteLen][utf8 bytes meta json][int32 imageByteLen][image bytes]
    /// 
    /// offset.index 结构：
    ///   { entries: { uuid: { dataOffset, dataLength, data2Offset, data2Length, data3Offset, data3Length,
    ///                        text, hash, timestamp, isDeleted, metadata } } }
    /// </summary>
    public partial class ShardManager
    {
        private static readonly Lazy<ShardManager> _defaultInstance =
            new Lazy<ShardManager>(() => new ShardManager(
                Environment.GetEnvironmentVariable("RAG_DATA_ROOT") is { Length: > 0 } envRoot
                    ? Path.GetFullPath(envRoot)
                    : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rag")));
        public static ShardManager Instance => _defaultInstance.Value;

        private readonly string _ragRoot;
        private readonly string _indexPath;
        private readonly string _cacheDir;
        private readonly object _lock = new();
        
        /// <summary>
        /// 分片级别的写入锁字典（解决并发写入同一分片的文件锁定问题）
        /// </summary>
        private static readonly ConcurrentDictionary<string, object> _shardWriteLocks = new();

        /// <summary>
        /// 分片写入队列（批量合并写入，减少文件打开/关闭次数）
        /// </summary>
        private static readonly ConcurrentDictionary<string, ShardWriteQueue> _shardWriteQueues = new();

        private MasterIndex? _masterIndex;
        private FullTextSearch? _ftsIndex;
        private Cache.QueryCacheManager? _queryCache;

        /// <summary>
        /// 创建分片管理器实例
        /// </summary>
        /// <param name="ragRoot">知识库根目录</param>
        public ShardManager(string ragRoot)
        {
            _ragRoot = ragRoot;
            _indexPath = Path.Combine(_ragRoot, "index.json");
            _cacheDir = Path.Combine(_ragRoot, "cache");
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
                CuteLog.WriteLine($"[ShardManager] 创建 rag 目录: {_ragRoot}");
            }

            if (File.Exists(_indexPath))
            {
                try
                {
                    string json = File.ReadAllText(_indexPath);
                    _masterIndex = JsonSerializer.Deserialize<MasterIndex>(json);
                    CuteLog.WriteLine($"[ShardManager] 加载主索引: {_masterIndex?.Shards.Count ?? 0} 个分片");
                    
                    // 扫描并恢复孤立分片（存在于磁盘但不在 index.json 中）
                    ScanAndRecoverOrphanShards();
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[ShardManager] 主索引损坏: {ex.Message}，将重建");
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
                RagLog.WriteLine("[ShardManager] 创建新主索引 index.json");
            }

            // 初始化 FTS 全文索引
            var ftsBasePath = Path.Combine(_ragRoot, "fts_index");
            _ftsIndex = new FullTextSearch(ftsBasePath);
            RebuildFTSIndexIfNeeded();

            // 初始化查询缓存
            _queryCache = new Cache.QueryCacheManager(_cacheDir);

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
                    CuteLog.WriteLine($"[ShardManager] 跳过分片 {shardId}: 缺少 data.bin 或 offset.index");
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

                    CuteLog.WriteLine($"[ShardManager] 恢复孤立分片: {shardId} ({entryCount} 条记录, readonly=true)");
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[ShardManager] 恢复分片 {shardId} 失败: {ex.Message}");
                }
            }

            if (recoveredCount > 0)
            {
                _masterIndex.TotalShards = _masterIndex.Shards.Count;
                _masterIndex.UpdatedAt = Now();
                SaveMasterIndex();
                CuteLog.WriteLine($"[ShardManager] 共恢复 {recoveredCount} 个孤立分片，主索引已更新");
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
                    CuteLog.WriteLine($"[ShardManager] 分片 {active.Id} 已满 ({active.EntryCount}/{threshold})，标记只读");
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

            // 创建空的二进制文件（使用共享读写+删除，避免后续并发冲突）
            string dataBin = Path.Combine(shardPath, "data.bin");
            string data2Bin = Path.Combine(shardPath, "data2.bin");
            if (!File.Exists(dataBin))
            {
                using var _ = new FileStream(dataBin, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }
            if (!File.Exists(data2Bin))
            {
                using var _ = new FileStream(data2Bin, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }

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

            CuteLog.WriteLine($"[ShardManager] 创建新分片: {shardId}");
            return info;
        }

        #endregion

        #region 写入操作

        /// <summary>
        /// 向分片添加一条数据
        /// 二进制追加写入 data.bin + data2.bin，记录偏移到 offset.index
        /// </summary>
        public string AddEntry(string shardId, float[] vector, string text,
            string? category = null, string? source = null, List<string>? tags = null,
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
                using (var fs = new FileStream(dataBinPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var bw = new BinaryWriter(fs, Encoding.UTF8, false))
                {
                    dataOffset = fs.Position;       // FileMode.Append 会自动定位到末尾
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
                using (var fs = new FileStream(data2BinPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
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
                        Tags = tags ?? new List<string>(),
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

                // 6. 更新 FTS 全文索引
                _ftsIndex?.IndexDocument(entryId, text);

                return entryId;
            }
        }

        /// <summary>
        /// 批量添加数据（单次锁，高效写入）
        /// </summary>
        public List<string> AddEntries(string shardId, List<(float[] vector, string text)> items,
            string? source = null, List<string>? tags = null)
        {
            lock (_lock)
            {
                string shardPath = Path.Combine(_ragRoot, shardId);
                string dataBinPath = Path.Combine(shardPath, "data.bin");
                string data2BinPath = Path.Combine(shardPath, "data2.bin");
                var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                var entryIds = new List<string>();

                // 用单次 FileStream 打开批量追加
                using (var dataFs = new FileStream(dataBinPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var dataBw = new BinaryWriter(dataFs, Encoding.UTF8, false))
                using (var srcFs = new FileStream(data2BinPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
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
                            Metadata = new EntryMetadata { Source = source ?? "", Tags = tags ?? new List<string>() }
                        };

                        entryIds.Add(entryId);
                    }
                }

                offsetIndex.UpdatedAt = Now();
                SaveOffsetIndex(shardPath, offsetIndex);
                UpdateShardCount(shardId, offsetIndex);

                // 使向量内存缓存失效（分片数据已变更）
                VectorMemoryCache.Invalidate(shardId);

                // 更新 FTS 全文索引（批量）
                if (_ftsIndex != null && entryIds.Count > 0)
                {
                    var ftsDocs = new Dictionary<string, string>();
                    for (int i = 0; i < entryIds.Count; i++)
                    {
                        ftsDocs[entryIds[i]] = items[i].text;
                    }
                    _ftsIndex.IndexDocuments(ftsDocs);
                }

                return entryIds;
            }
        }

        /// <summary>
        /// 批量添加数据（队列 + 批量合并模式）
        /// 多个并发请求会被合并成一次写入，大幅减少文件锁定概率
        /// </summary>
        public async Task<List<string>> AddEntriesBatchedAsync(string shardId, 
            List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)> items)
        {
            var queue = _shardWriteQueues.GetOrAdd(shardId, _ => new ShardWriteQueue(this, shardId));
            return await queue.EnqueueAsync(items);
        }

        /// <summary>
        /// 带重试的批量添加数据（支持完整元数据）
        /// 用于大数据量入库场景：先缓存到内存，再批量写入磁盘
        /// 支持分片级别的并发写入，使用 lock 避免文件锁定
        /// </summary>
        public async Task<List<string>> AddEntriesExAsync(string shardId, 
            List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)> items,
            int maxRetries = 10)
        {
            // 使用队列批量合并模式（推荐）
            return await AddEntriesBatchedAsync(shardId, items);
        }
        
        /// <summary>
        /// 同步版本的批量添加数据（保留向后兼容，但建议使用异步版本）
        /// </summary>
        public List<string> AddEntriesEx(string shardId, 
            List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)> items,
            int maxRetries = 10)
        {
            // 获取或创建该分片的写入锁对象
            var shardLockObj = _shardWriteLocks.GetOrAdd(shardId, _ => new object());

            Exception? lastException = null;

            // 整个重试循环都在 lock 内
            lock (shardLockObj)
            {
                for (int attempt = 0; attempt <= maxRetries; attempt++)
                {
                    try
                    {
                        return AddEntriesExCore(shardId, items);
                    }
                    catch (IOException ex) when (attempt < maxRetries && IsFileLockError(ex))
                    {
                        lastException = ex;
                        // 指数退避 + 随机抖动
                        int baseDelay = (int)Math.Pow(2, Math.Min(attempt, 6)) * 50;
                        int jitter = Random.Shared.Next(0, 50);
                        int delayMs = baseDelay + jitter;
                        CuteLog.WriteLine($"[ShardManager] ⚠️ 文件锁定，{delayMs}ms 后重试 ({attempt + 1}/{maxRetries}): {ex.Message}");
                        Thread.Sleep(delayMs);
                    }
                }
            }
            
            throw new IOException($"写入分片 {shardId} 失败，已重试 {maxRetries} 次，上次错误: {lastException?.Message}");
        }

        private List<string> AddEntriesExCore(string shardId,
            List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)> items)
        {
            lock (_lock)
            {
                string shardPath = Path.Combine(_ragRoot, shardId);
                string dataBinPath = Path.Combine(shardPath, "data.bin");
                string data2BinPath = Path.Combine(shardPath, "data2.bin");
                var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                var entryIds = new List<string>();

                // 注意：Windows 上 FileMode.Append + FileShare.ReadWrite 可能不兼容，
                // 因此使用 OpenOrCreate + SeekToEnd 手动定位到末尾
                using (var dataFs = new FileStream(dataBinPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var dataBw = new BinaryWriter(dataFs, Encoding.UTF8, false))
                using (var srcFs = new FileStream(data2BinPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var srcBw = new BinaryWriter(srcFs, Encoding.UTF8, false))
                {
                    dataFs.Seek(0, SeekOrigin.End);
                    srcFs.Seek(0, SeekOrigin.End);

                    foreach (var (vector, text, category, source, tags, chunkIndex, totalChunks) in items)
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
                                Tags = tags ?? new List<string>(),
                                ChunkIndex = chunkIndex,
                                TotalChunks = totalChunks
                            }
                        };

                        entryIds.Add(entryId);
                    }
                    
                    // 显式刷新缓冲区，确保数据写入磁盘
                    dataBw.Flush();
                    srcBw.Flush();
                    dataFs.Flush(true);
                    srcFs.Flush(true);
                }

                offsetIndex.UpdatedAt = Now();
                SaveOffsetIndex(shardPath, offsetIndex);
                UpdateShardCount(shardId, offsetIndex);

                CuteLog.WriteLine($"[ShardManager] 批量写入 {items.Count} 条到分片 {shardId}");
                
                // 使向量内存缓存失效（分片数据已变更）
                VectorMemoryCache.Invalidate(shardId);

                // 更新 FTS 全文索引（批量）
                if (_ftsIndex != null && entryIds.Count > 0)
                {
                    var ftsDocs = new Dictionary<string, string>();
                    for (int i = 0; i < entryIds.Count; i++)
                    {
                        ftsDocs[entryIds[i]] = items[i].text;
                    }
                    _ftsIndex.IndexDocuments(ftsDocs);
                }
                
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
            string? category = null, string? source = null, List<string>? tags = null,
            int chunkIndex = 0, int totalChunks = 0,
            int maxRetries = 3)
        {
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    return AddEntry(shardId, vector, text, category, source, tags, chunkIndex, totalChunks);
                }
                catch (IOException ex) when (attempt < maxRetries && IsFileLockError(ex))
                {
                    int delay = (int)Math.Pow(2, attempt) * 50;
                    CuteLog.WriteLine($"[ShardManager] ⚠️ 文件锁定，{delay}ms 后重试 ({attempt + 1}/{maxRetries})");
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
            using var fs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // 统一走带标头识别的读取：图片向量带 8 字节标头，文本向量保持原格式
            return TryReadVectorRecord(fs, entry.DataOffset, out var vector, out _) ? vector : null;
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
            using var fs = new FileStream(data2BinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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

            using var fs = new FileStream(data2BinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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
        /// 按分片并行批量读取所有条目的源文本（多线程加速）
        /// 
        /// 适用场景：导出全库文本 / 批量预热等需要一次性读取大量条目文本的场景。
        /// 
        /// 性能优化要点：
        /// 1. 按 ShardId 分组，每分片只读一次 offset.index、只打开一次 data2.bin
        /// 2. 不同分片之间用 Task.Run 并行（分片 IO 互不干扰）
        /// 3. 同分片内顺序 seek 读取（共享文件句柄无法并行 seek）
        /// 4. 通过 SemaphoreSlim 限制并发，避免对机械盘/网络盘造成过载
        /// </summary>
        /// <param name="entries">要读取的条目摘要列表（任意顺序，自动按 ShardId 分组）</param>
        /// <param name="maxShardConcurrency">最大并行分片数（null=自动按 CPU/内存估算，默认 8）</param>
        /// <returns>EntryId → 文本 的字典</returns>
        public async Task<Dictionary<string, string>> BatchReadSourceTextByShardsAsync(
            IEnumerable<KbEntrySummary> entries,
            int? maxShardConcurrency = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new Dictionary<string, string>();

            if (entries == null) return result;

            // 1. 按 ShardId 分组
            var byShard = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var e in entries)
            {
                if (string.IsNullOrEmpty(e?.ShardId) || string.IsNullOrEmpty(e.EntryId))
                    continue;
                if (!byShard.TryGetValue(e.ShardId, out var list))
                {
                    list = new List<string>();
                    byShard[e.ShardId] = list;
                }
                list.Add(e.EntryId);
            }

            if (byShard.Count == 0) return result;

            // 2. 决定并发度（默认 min(分片数, CPU核数*2, 8)）
            int concurrency = maxShardConcurrency ?? Math.Min(
                byShard.Count,
                Math.Min(Math.Max(Environment.ProcessorCount * 2, 4), 8));
            if (concurrency < 1) concurrency = 1;

            CuteLog.WriteLine($"[ShardManager] 并行批量读文本: {byShard.Count} 个分片, 并发={concurrency}, " +
                $"总条目={byShard.Sum(kv => kv.Value.Count)}");

            // 3. 用 SemaphoreSlim 控制并发，对每个分片启动一个 Task 调用 BatchReadSourceText
            using var sem = new SemaphoreSlim(concurrency, concurrency);
            var tasks = new List<Task<KeyValuePair<string, Dictionary<string, string>>>>(byShard.Count);

            foreach (var (shardId, ids) in byShard)
            {
                var capturedShard = shardId;
                var capturedIds = ids;
                tasks.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync();
                    try
                    {
                        var sw1 = System.Diagnostics.Stopwatch.StartNew();
                        var dict = BatchReadSourceText(capturedShard, capturedIds);
                        sw1.Stop();
                        CuteLog.WriteLine($"[ShardManager] 分片 {capturedShard}: 读 {capturedIds.Count} 条 → " +
                            $"{dict.Count} 条, 耗时 {sw1.ElapsedMilliseconds}ms");
                        return new KeyValuePair<string, Dictionary<string, string>>(capturedShard, dict);
                    }
                    finally
                    {
                        sem.Release();
                    }
                }));
            }

            var shardResults = await Task.WhenAll(tasks);
            foreach (var (_, dict) in shardResults)
            {
                foreach (var kv in dict)
                {
                    result[kv.Key] = kv.Value;
                }
            }

            sw.Stop();
            CuteLog.WriteLine($"[ShardManager] 并行批量读文本完成: {result.Count} 条, 总耗时 {sw.ElapsedMilliseconds}ms");
            return result;
        }

        /// <summary>
        /// 批量读取向量（单次打开 data.bin，按偏移 Seek 读取指定条目）
        /// 用于 FTS 混合检索：先 FTS 选出候选，再按需加载向量计算相似度
        /// 避免全量加载向量，大幅减少 IO
        /// </summary>
        public List<SearchCandidate> BatchReadVectors(string shardId, IEnumerable<string> entryIds)
        {
            var result = new List<SearchCandidate>();
            string shardPath = Path.Combine(_ragRoot, shardId);
            var offsetIndex = LoadOffsetIndexFromPath(shardPath);
            string dataBinPath = Path.Combine(shardPath, "data.bin");

            if (!File.Exists(dataBinPath))
                return result;

            using var fs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            foreach (var entryId in entryIds)
            {
                if (!offsetIndex.Entries.TryGetValue(entryId, out var entry))
                    continue;
                if (entry.IsDeleted)
                    continue;

                // 统一走带标头识别的读取，并记录向量类型与关联组，供检索时按类型过滤
                if (!TryReadVectorRecord(fs, entry.DataOffset, out var vector, out var kind))
                    continue;

                result.Add(new SearchCandidate
                {
                    Id = entryId,
                    Vector = vector,
                    Kind = kind,
                    GroupId = entry.Metadata?.GroupId ?? ""
                });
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
            return Recall(queryVector, null, topK, threshold, useCache: true, tags: null);
        }

        /// <summary>
        /// 向量召回（带缓存 + 多线程加速 + 标签筛选）
        /// </summary>
        /// <param name="queryVector">查询向量</param>
        /// <param name="queryText">查询文本（用于缓存，可为 null）</param>
        /// <param name="topK">返回条数</param>
        /// <param name="threshold">最低相似度阈值</param>
        /// <param name="useCache">是否使用缓存（默认 true，深度查询时设为 false）</param>
        /// <param name="cacheThreshold">缓存命中阈值（默认 0.85，相似查询直接返回缓存）</param>
        /// <param name="tags">标签筛选：只返回包含任意一个指定标签的条目（null 不过滤）</param>
        /// <returns>按相似度降序排列的结果列表（含文本）</returns>
        public List<SearchResult> Recall(
            float[] queryVector,
            string? queryText,
            int topK = 5,
            float threshold = 0.0f,
            bool useCache = true,
            float cacheThreshold = 0.85f,
            List<string>? tags = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            bool isShortQuery = !string.IsNullOrWhiteSpace(queryText) && queryText!.Length <= ConfigManager.GetEnvInt("RAG_FTS_SHORT_QUERY_LEN", 8);
            bool useFTS = _ftsIndex != null && !string.IsNullOrWhiteSpace(queryText);

            // ── 阶段0: 短查询优先 FTS 查缓存（快速路径）──
            if (useCache && useFTS && isShortQuery && _queryCache != null)
            {
                var ftsCacheHits = _queryCache.QueryCacheFTS(queryText!, topK);
                if (ftsCacheHits.Count > 0)
                {
                    sw.Stop();
                    CuteLog.WriteLine($"[Recall] FTS 缓存命中(短查询): {ftsCacheHits.Count} 条, 耗时 {sw.ElapsedMilliseconds}ms");
                    return ftsCacheHits[0].CacheEntry.Results.Select(cr => new SearchResult
                    {
                        Id = cr.Id,
                        Score = cr.Score,
                        Text = cr.Text
                    }).ToList();
                }
            }

            // ── 阶段1: 查询缓存（向量相似度）──
            if (useCache && queryText != null && _queryCache != null)
            {
                var cacheHits = _queryCache.QueryCache(queryVector, topK, cacheThreshold);
                if (cacheHits.Count > 0)
                {
                    sw.Stop();
                    CuteLog.WriteLine($"[Recall] 缓存命中: {cacheHits.Count} 条, 耗时 {sw.ElapsedMilliseconds}ms, 相似度 {cacheHits[0].Score:F3}");
                    return cacheHits[0].Results.Select(cr => new SearchResult
                    {
                        Id = cr.Id,
                        Score = cr.Score,
                        Text = cr.Text
                    }).ToList();
                }
            }

            // ── 阶段2: 混合检索（FTS 筛选 → 按需加载向量 → 相似度计算）──
            var masterIndex = GetMasterIndex();
            List<SearchCandidate> allCandidates;
            bool usedFtsFilter = false;

            if (useFTS && _ftsIndex != null)
            {
                int ftsTopK = isShortQuery ? Math.Max(topK * 20, 100) : Math.Max(topK * 10, 50);
                var ftsResults = _ftsIndex!.Search(queryText!, ftsTopK, 0.0);

                if (ftsResults.Count > 0)
                {
                    usedFtsFilter = true;
                    CuteLog.WriteLine($"[Recall] FTS 召回候选: {ftsResults.Count} 条 (短查询={isShortQuery})");

                    var ftsDocIds = ftsResults.Select(r => r.DocId).ToHashSet();

                    var ftsIdsByShard = new Dictionary<string, List<string>>();
                    foreach (var shard in masterIndex.Shards)
                    {
                        var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                        var shardIds = new List<string>();
                        foreach (var docId in ftsDocIds)
                        {
                            if (offsetIndex.Entries.ContainsKey(docId))
                                shardIds.Add(docId);
                        }
                        if (shardIds.Count > 0)
                            ftsIdsByShard[shard.Id] = shardIds;
                    }

                    allCandidates = new List<SearchCandidate>();
                    var shardStats = new List<(string id, int count)>();
                    foreach (var (shardId, ids) in ftsIdsByShard)
                    {
                        var sw_shard = System.Diagnostics.Stopwatch.StartNew();
                        var candidates = BatchReadVectors(shardId, ids);
                        sw_shard.Stop();
                        shardStats.Add((shardId, candidates.Count));
                        allCandidates.AddRange(candidates);
                        CuteLog.WriteLine($"[Recall] 分片 {shardId}: FTS 选中 {ids.Count} 条, 实际加载向量 {candidates.Count} 条, 耗时 {sw_shard.ElapsedMilliseconds}ms");
                    }

                    CuteLog.WriteLine($"[Recall] 总计: {ftsIdsByShard.Count} 个分片, {allCandidates.Count} 条候选向量 (FTS 过滤后)");
                }
                else
                {
                    allCandidates = new List<SearchCandidate>();
                    CuteLog.WriteLine($"[Recall] FTS 无候选，降级全量检索");
                }
            }
            else
            {
                allCandidates = new List<SearchCandidate>();
            }

            if (allCandidates.Count == 0 && usedFtsFilter)
            {
                CuteLog.WriteLine($"[Recall] FTS 过滤后无候选，降级为全量向量检索");
                allCandidates = new List<SearchCandidate>();
                foreach (var shard in masterIndex.Shards)
                {
                    allCandidates.AddRange(GetShardCandidates(shard.Id));
                }
                usedFtsFilter = false;
                CuteLog.WriteLine($"[Recall] 降级后候选数: {allCandidates.Count}");
            }
            else if (allCandidates.Count == 0 && !usedFtsFilter)
            {
                allCandidates = new List<SearchCandidate>();
                foreach (var shard in masterIndex.Shards)
                {
                    allCandidates.AddRange(GetShardCandidates(shard.Id));
                }
                CuteLog.WriteLine($"[Recall] 全量加载: {masterIndex.Shards.Count} 个分片, {allCandidates.Count} 条候选向量");
            }

            if (allCandidates.Count == 0)
                return new List<SearchResult>();

            // 文本检索不检索图片向量：只保留文本类型的候选（图片向量带标头，Kind=image）
            if (allCandidates.Any(c => !string.Equals(c.Kind, KindText, StringComparison.OrdinalIgnoreCase)))
            {
                var beforeKindFilter = allCandidates.Count;
                allCandidates = allCandidates
                    .Where(c => string.Equals(c.Kind, KindText, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                RagLog.WriteLine($"[Recall] 文本检索过滤图片向量: {beforeKindFilter} → {allCandidates.Count} 条");
            }

            if (allCandidates.Count == 0)
                return new List<SearchResult>();

            // 标签筛选：只保留包含任意指定标签的条目
            if (tags != null && tags.Count > 0)
            {
                var tagSet = new HashSet<string>(tags.Where(t => !string.IsNullOrWhiteSpace(t)));
                if (tagSet.Count > 0)
                {
                    var candidateIds = new HashSet<string>(allCandidates.Select(c => c.Id));
                    var filtered = new List<SearchCandidate>();

                    foreach (var shard in masterIndex.Shards)
                    {
                        var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                        foreach (var candidate in allCandidates)
                        {
                            if (offsetIndex.Entries.TryGetValue(candidate.Id, out var entry))
                            {
                                var entryTags = entry.Metadata?.Tags;
                                if (entryTags != null && entryTags.Any(t => tagSet.Contains(t)))
                                {
                                    filtered.Add(candidate);
                                }
                            }
                        }
                    }

                    CuteLog.WriteLine($"[Recall] 标签筛选: {allCandidates.Count} → {filtered.Count} 条 (标签: {string.Join(",", tags)})");
                    allCandidates = filtered;
                }
            }

            if (allCandidates.Count == 0)
                return new List<SearchResult>();

            // 向量搜索 Top-K
            var sw_search = System.Diagnostics.Stopwatch.StartNew();
            var results = VectorIndex.Search(queryVector, allCandidates, topK, threshold, useParallel: true);
            sw_search.Stop();

            CuteLog.WriteLine($"[Recall] 向量搜索: 命中 {results.Count} 条, 搜索耗时 {sw_search.ElapsedMilliseconds}ms (并行={allCandidates.Count >= ConfigManager.GetEnvInt("RAG_SEARCH_PARALLEL_THRESHOLD", 50)})");

            if (results.Count == 0)
                return results;

            // 3. 按需从 data2.bin 批量加载文本，并填充分片、元数据、向量类型与关联组
            FillResultDetails(results);

            sw.Stop();
            RagLog.WriteLine($"[Recall] 全量检索完成: {results.Count} 条结果, 总耗时 {sw.ElapsedMilliseconds}ms");

            // 打印结果分布
            var resultShardDist = results.GroupBy(r => r.ShardId).Select(g => $"{g.Key}: {g.Count()}条");
            RagLog.WriteLine($"[Recall] 结果分布: {string.Join(", ", resultShardDist)}");

            // 诊断日志：空文本结果数
            var emptyTextCount = results.Count(r => string.IsNullOrEmpty(r.Text));
            if (emptyTextCount > 0)
                RagLog.WriteLine($"[Recall] ⚠️ 空文本结果数: {emptyTextCount}");

            // ── 阶段3: 写入缓存（如果启用）──
            if (useCache && queryText != null && results.Count > 0 && _queryCache != null)
            {
                Task.Run(() =>
                {
                    try
                    {
                        _queryCache.CacheQueryResult(queryText, queryVector, results);
                    }
                    catch (Exception ex)
                    {
                        CuteLog.WriteLine($"[Recall] 缓存写入失败: {ex.Message}");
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

        /// <summary>
        /// 列出知识库所有未删除条目的元数据（entry_id, shard_id, timestamp, source, category, tags, chunk_index, total_chunks）
        /// 用于数据浏览页面的分页展示。按 timestamp 降序排序（最新在前）。
        /// </summary>
        public List<KbEntrySummary> ListAllEntrySummaries()
        {
            var result = new List<KbEntrySummary>();
            if (_masterIndex == null) return result;

            foreach (var shard in _masterIndex.Shards)
            {
                try
                {
                    var offsetIndex = LoadOffsetIndexByShardId(shard.Id);
                    if (offsetIndex?.Entries == null) continue;

                    foreach (var kv in offsetIndex.Entries)
                    {
                        var entry = kv.Value;
                        if (entry.IsDeleted) continue;

                        result.Add(new KbEntrySummary
                        {
                            EntryId = kv.Key,
                            ShardId = shard.Id,
                            Timestamp = entry.Timestamp,
                            Hash = entry.Hash,
                            Source = entry.Metadata?.Source ?? "",
                            Category = entry.Metadata?.Category ?? "",
                            Tags = entry.Metadata?.Tags ?? new List<string>(),
                            ChunkIndex = entry.Metadata?.ChunkIndex ?? 0,
                            TotalChunks = entry.Metadata?.TotalChunks ?? 0,
                            TextLength = entry.Data2Length,
                            Kind = string.IsNullOrEmpty(entry.Metadata?.VectorKind) ? KindText : entry.Metadata!.VectorKind,
                            GroupId = entry.Metadata?.GroupId ?? "",
                            ImageName = entry.Metadata?.ImageName ?? "",
                            ImageMime = entry.Metadata?.ImageMime ?? "",
                            ImageWidth = entry.Metadata?.ImageWidth ?? 0,
                            ImageHeight = entry.Metadata?.ImageHeight ?? 0,
                            ImageBytes = entry.Metadata?.ImageSize ?? 0
                        });
                    }
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[ShardManager] 列出分片 {shard.Id} 条目失败: {ex.Message}");
                }
            }

            // 按 timestamp 降序（最新在前），空值排到最后
            result.Sort((a, b) =>
            {
                if (string.IsNullOrEmpty(a.Timestamp) && string.IsNullOrEmpty(b.Timestamp)) return 0;
                if (string.IsNullOrEmpty(a.Timestamp)) return 1;
                if (string.IsNullOrEmpty(b.Timestamp)) return -1;
                return string.Compare(b.Timestamp, a.Timestamp, StringComparison.Ordinal);
            });

            return result;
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

                // 同步删除 FTS 索引
                _ftsIndex?.RemoveDocument(entryId);

                return true;
            }
        }

        #endregion

        #region FTS 全文索引

        /// <summary>
        /// 检查 FTS 索引是否需要重建（数据量不一致时重建）
        /// </summary>
        private void RebuildFTSIndexIfNeeded()
        {
            if (_ftsIndex == null || _masterIndex == null)
                return;

            var stats = _ftsIndex.GetStats();
            // FTS 只收录文本条目，因此与“未删除的文本条目数”比较（图片条目不进倒排索引）
            int totalEntries = CountTextEntries();

            if (stats.DocCount == totalEntries && totalEntries > 0)
            {
                CuteLog.WriteLine($"[FTS] 索引有效: {stats.DocCount} 篇文档, {stats.TermCount} 个词条");
                return;
            }

            CuteLog.WriteLine($"[FTS] 索引需要重建: FTS={stats.DocCount} 条, 实际={totalEntries} 条");
            RebuildFTSIndex();
        }

        /// <summary>
        /// 从所有分片重建 FTS 索引（并行加速 + 进度条）
        /// </summary>
        public void RebuildFTSIndex()
        {
            if (_ftsIndex == null || _masterIndex == null)
                return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            _ftsIndex.Clear();

            int totalDocs = 0;
            int totalEntries = _masterIndex.TotalEntries;
            int processed = 0;
            int lastProgress = -1;
            var progressLock = new object();

            RagLog.WriteLine();
            CuteLog.WriteLine($"[FTS] 开始全量重建索引，共 {totalEntries} 条文档喵~");

            foreach (var shard in _masterIndex.Shards)
            {
                try
                {
                    string shardPath = Path.Combine(_ragRoot, shard.Id);
                    var offsetIndex = LoadOffsetIndexFromPath(shardPath);

                    var validEntries = offsetIndex.Entries
                        .Where(kv => !kv.Value.IsDeleted && !IsImageEntry(kv.Value))
                        .ToList();

                    if (validEntries.Count == 0) continue;

                    var ids = validEntries.Select(kv => kv.Key).ToList();
                    var texts = BatchReadSourceText(shard.Id, ids);

                    var docs = new Dictionary<string, string>();
                    foreach (var (id, text) in texts)
                    {
                        if (!string.IsNullOrEmpty(text))
                            docs[id] = text;
                    }

                    if (docs.Count > 0)
                    {
                        _ftsIndex.IndexDocuments(docs);
                        totalDocs += docs.Count;
                    }

                    processed += validEntries.Count;

                    lock (progressLock)
                    {
                        int progress = totalEntries > 0 ? (int)(processed * 100.0 / totalEntries) : 100;
                        if (progress != lastProgress)
                        {
                            lastProgress = progress;
                            PrintProgressBar(progress, processed, totalEntries, sw.Elapsed);
                        }
                    }

                    CuteLog.WriteLine($"\n[FTS] 分片 {shard.Id}: 索引 {docs.Count} 篇文档");
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[FTS] 分片 {shard.Id} 索引失败: {ex.Message}");
                }
            }

            _ftsIndex.Flush();
            sw.Stop();

            PrintProgressBar(100, totalDocs, totalDocs, sw.Elapsed);
            RagLog.WriteLine();
            CuteLog.WriteLine($"[FTS] 全量重建完成: {totalDocs} 篇文档, 耗时 {FormatDuration(sw.Elapsed)}");
            RagLog.WriteLine();
        }

        /// <summary>
        /// 打印控制台进度条
        /// </summary>
        private static void PrintProgressBar(int percent, int processed, int total, TimeSpan elapsed)
        {
            int barWidth = 40;
            int filled = (int)(barWidth * percent / 100.0);
            string bar = new string('█', filled) + new string('░', barWidth - filled);

            string speed = elapsed.TotalSeconds > 0
                ? $"{processed / elapsed.TotalSeconds:F0} 条/秒"
                : "计算中...";

            string eta = percent > 0 && percent < 100
                ? $"ETA {FormatDuration(TimeSpan.FromSeconds(elapsed.TotalSeconds * (100 - percent) / percent))}"
                : "";

            RagLog.Write($"\r  {bar} {percent,3}%  {processed}/{total}  {speed}  {eta}");
        }

        /// <summary>
        /// 格式化时间跨度为易读字符串
        /// </summary>
        private static string FormatDuration(TimeSpan ts)
        {
            if (ts.TotalMinutes < 1)
                return $"{ts.Seconds}s";
            if (ts.TotalHours < 1)
                return $"{(int)ts.TotalMinutes}m{ts.Seconds}s";
            return $"{(int)ts.TotalHours}h{(int)ts.Minutes}m";
        }

        /// <summary>
        /// 获取 FTS 索引统计信息
        /// </summary>
        public FTSStats GetFTSStats()
        {
            return _ftsIndex?.GetStats() ?? new FTSStats();
        }

        /// <summary>
        /// 直接使用 FTS 全文检索（不含向量重排）
        /// </summary>
        public List<SearchResult> SearchFTS(string query, int topK = 10)
        {
            if (_ftsIndex == null || string.IsNullOrWhiteSpace(query))
                return new List<SearchResult>();

            var ftsResults = _ftsIndex.Search(query, topK, 0.0);
            if (ftsResults.Count == 0)
                return new List<SearchResult>();

            var results = new List<SearchResult>();
            var masterIndex = GetMasterIndex();

            foreach (var fr in ftsResults)
            {
                string? text = null;
                string? shardId = null;

                foreach (var shard in masterIndex.Shards)
                {
                    string shardPath = Path.Combine(_ragRoot, shard.Id);
                    var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                    if (offsetIndex.Entries.ContainsKey(fr.DocId))
                    {
                        shardId = shard.Id;
                        text = ReadSourceText(shard.Id, fr.DocId);
                        break;
                    }
                }

                if (text != null)
                {
                    results.Add(new SearchResult
                    {
                        Id = fr.DocId,
                        Score = (float)fr.Score,
                        Text = text,
                        ShardId = shardId ?? ""
                    });
                }
            }

            return results;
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
                // 图片条目不参与文本去重
                if (offsetIndex.Entries.Values.Any(e => !e.IsDeleted && !IsImageEntry(e) && e.Hash == hash))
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
                    CuteLog.WriteLine($"[ShardManager] 分片 {shardId} 的二进制文件不存在，无法重建");
                    SaveOffsetIndex(shardPath, newIndex);
                    return newIndex;
                }

                // 流式遍历 data.bin 和 data2.bin，逐条重建索引；图片条目同时从 C 库（data3.bin）恢复图片属性
                using var dataFs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dataBr = new BinaryReader(dataFs, Encoding.UTF8, false);
                using var srcFs = new FileStream(data2BinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var srcBr = new BinaryReader(srcFs, Encoding.UTF8, false);

                var data3BinPath = Path.Combine(shardPath, ImageLibraryFileName);
                using var imgFs = File.Exists(data3BinPath)
                    ? new FileStream(data3BinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
                    : null;
                using var imgBr = imgFs != null ? new BinaryReader(imgFs, Encoding.UTF8, false) : null;

                while (dataFs.Position < dataFs.Length && srcFs.Position < srcFs.Length)
                {
                    string entryId = Guid.NewGuid().ToString("N");

                    // 读取 data.bin 中一条（先判断是否带图片向量标头）
                    long dataOffset = dataFs.Position;
                    byte[] head = dataBr.ReadBytes(4);
                    if (head.Length < 4) break;

                    bool isImage = head[0] == 0xFF && head[1] == (byte)'C' && head[2] == (byte)'A' && head[3] == (byte)'T';
                    if (isImage)
                    {
                        byte[] headerRest = dataBr.ReadBytes(VectorHeaderSize - 4);
                        if (headerRest.Length < VectorHeaderSize - 4) break;
                    }

                    int dim = dataBr.ReadInt32();
                    if (dim <= 0 || dim > MaxVectorDimension) break;
                    dataBr.ReadBytes(dim * 4);
                    int dataLength = (int)(dataFs.Position - dataOffset);

                    // 读取 data2.bin 中一条
                    long data2Offset = srcFs.Position;
                    int textLen = srcBr.ReadInt32();
                    if (textLen < 0) break;
                    byte[] textBytes = srcBr.ReadBytes(textLen);
                    int data2Length = (int)(srcFs.Position - data2Offset);
                    string text = Encoding.UTF8.GetString(textBytes);

                    // 读取 C 库中对应的一条图片记录（按顺序一一对应）
                    long data3Offset = 0;
                    int data3Length = 0;
                    int imageSize = 0;
                    ImageRecordMeta? imageMeta = null;
                    if (isImage && imgFs != null && imgBr != null)
                    {
                        data3Offset = imgFs.Position;
                        int metaLen = imgBr.ReadInt32();
                        byte[] metaBytes = imgBr.ReadBytes(metaLen);
                        imageSize = imgBr.ReadInt32();
                        imgBr.ReadBytes(imageSize);
                        data3Length = (int)(imgFs.Position - data3Offset);

                        try
                        {
                            imageMeta = JsonSerializer.Deserialize<ImageRecordMeta>(Encoding.UTF8.GetString(metaBytes));
                        }
                        catch (JsonException)
                        {
                            imageMeta = null;
                        }
                    }

                    newIndex.Entries[entryId] = new OffsetEntry
                    {
                        DataOffset = dataOffset,
                        DataLength = dataLength,
                        Data2Offset = data2Offset,
                        Data2Length = data2Length,
                        Data3Offset = data3Offset,
                        Data3Length = data3Length,
                        Hash = ComputeHash(text),
                        Timestamp = Now(),
                        IsDeleted = false,
                        Metadata = new EntryMetadata
                        {
                            VectorKind = isImage ? KindImage : KindText,
                            GroupId = imageMeta?.GroupId ?? "",
                            ImageName = imageMeta?.Name ?? "",
                            ImageMime = imageMeta?.Mime ?? "",
                            ImageWidth = imageMeta?.Width ?? 0,
                            ImageHeight = imageMeta?.Height ?? 0,
                            ImageSize = imageSize,
                            ImageSha256 = imageMeta?.Sha256 ?? ""
                        }
                    };
                }

                SaveOffsetIndex(shardPath, newIndex);
                UpdateShardCount(shardId, newIndex);

                CuteLog.WriteLine($"[ShardManager] 分片 {shardId} 重建完成: {newIndex.Entries.Count} 条");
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
            RagLog.WriteLine("[ShardManager] 全部分片索引重建完成");
        }

        #endregion

        #region 内部 IO 方法

        private void UpdateShardCount(string shardId, OffsetIndex offsetIndex)
        {
            int activeCount = offsetIndex.Entries.Values.Count(e => !e.IsDeleted);
            int deletedCount = offsetIndex.Entries.Values.Count(e => e.IsDeleted);
            var shardInfo = _masterIndex!.Shards.FirstOrDefault(s => s.Id == shardId);
            if (shardInfo != null)
            {
                shardInfo.EntryCount = activeCount;
                shardInfo.DeletedCount = deletedCount;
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
            WriteAllTextShared(_indexPath, json);
        }

        private OffsetIndex LoadOffsetIndexFromPath(string shardPath)
        {
            string path = Path.Combine(shardPath, "offset.index");
            if (!File.Exists(path))
                return new OffsetIndex { ShardId = Path.GetFileName(shardPath), CreatedAt = Now(), UpdatedAt = Now() };

            string json = ReadAllTextShared(path);
            return JsonSerializer.Deserialize<OffsetIndex>(json) ?? new OffsetIndex();
        }

        private void SaveOffsetIndex(string shardPath, OffsetIndex offsetIndex)
        {
            string path = Path.Combine(shardPath, "offset.index");
            string json = JsonSerializer.Serialize(offsetIndex, JsonOpts.Indented);
            WriteAllTextShared(path, json);
        }

        /// <summary>
        /// 以共享读写方式写入文本文件，避免与备份读取冲突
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

        #region 分片写入队列

        /// <summary>
        /// 分片写入队列 - 批量合并写入，减少文件打开/关闭次数
        /// 解决并发写入导致的文件锁定问题
        /// </summary>
        private class ShardWriteQueue
        {
            private readonly ShardManager _manager;
            private readonly string _shardId;
            private readonly object _queueLock = new();
            private readonly Queue<PendingWriteItem> _pendingQueue = new();
            private bool _isProcessing = false;

            public ShardWriteQueue(ShardManager manager, string shardId)
            {
                _manager = manager;
                _shardId = shardId;
            }

            public Task<List<string>> EnqueueAsync(
                List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)> items)
            {
                var tcs = new TaskCompletionSource<List<string>>();
                var item = new PendingWriteItem { Items = items, Tcs = tcs };

                bool shouldStartProcessing = false;

                lock (_queueLock)
                {
                    _pendingQueue.Enqueue(item);
                    if (!_isProcessing)
                    {
                        _isProcessing = true;
                        shouldStartProcessing = true;
                    }
                }

                if (shouldStartProcessing)
                {
                    _ = Task.Run(ProcessQueueAsync);
                }

                return tcs.Task;
            }

            private async Task ProcessQueueAsync()
            {
                var allItems = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>();
                var allTcs = new List<(TaskCompletionSource<List<string>> tcs, int itemCount)>();

                lock (_queueLock)
                {
                    while (_pendingQueue.Count > 0)
                    {
                        var item = _pendingQueue.Dequeue();
                        allItems.AddRange(item.Items);
                        allTcs.Add((item.Tcs, item.Items.Count));
                    }
                }

                if (allItems.Count == 0)
                {
                    lock (_queueLock)
                    {
                        _isProcessing = false;
                    }
                    return;
                }

                try
                {
                    var shardLockObj = _shardWriteLocks.GetOrAdd(_shardId, _ => new object());
                    List<string> allEntryIds = new List<string>();

                    await Task.Run(() =>
                    {
                        lock (shardLockObj)
                        {
                            const int maxRetries = 10;
                            Exception? lastException = null;

                            for (int attempt = 0; attempt <= maxRetries; attempt++)
                            {
                                try
                                {
                                    allEntryIds = _manager.AddEntriesExCore(_shardId, allItems);
                                    return;
                                }
                                catch (IOException ex) when (attempt < maxRetries && IsFileLockErrorStatic(ex))
                                {
                                    lastException = ex;
                                    int baseDelay = (int)Math.Pow(2, Math.Min(attempt, 6)) * 50;
                                    int jitter = Random.Shared.Next(0, 50);
                                    int delayMs = baseDelay + jitter;
                                    CuteLog.WriteLine($"[ShardManager] ⚠️ 文件锁定，{delayMs}ms 后重试 ({attempt + 1}/{maxRetries}): {ex.Message}");
                                    Thread.Sleep(delayMs);
                                }
                            }

                            throw new IOException($"写入分片 {_shardId} 失败，已重试 {maxRetries} 次，上次错误: {lastException?.Message}");
                        }
                    });

                    int offset = 0;
                    foreach (var (tcs, count) in allTcs)
                    {
                        tcs.SetResult(allEntryIds.Skip(offset).Take(count).ToList());
                        offset += count;
                    }
                }
                catch (Exception ex)
                {
                    foreach (var (tcs, _) in allTcs)
                    {
                        tcs.SetException(ex);
                    }
                }
                finally
                {
                    bool hasMore = false;
                    lock (_queueLock)
                    {
                        if (_pendingQueue.Count > 0)
                        {
                            hasMore = true;
                        }
                        else
                        {
                            _isProcessing = false;
                        }
                    }

                    if (hasMore)
                    {
                        _ = Task.Run(ProcessQueueAsync);
                    }
                }
            }

            private static bool IsFileLockErrorStatic(IOException ex)
            {
                int hresult = System.Runtime.InteropServices.Marshal.GetHRForException(ex);
                // ERROR_SHARING_VIOLATION = 0x80070020
                // ERROR_LOCK_VIOLATION = 0x80070021
                return hresult == unchecked((int)0x80070020) || hresult == unchecked((int)0x80070021);
            }

            private class PendingWriteItem
            {
                public List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)> Items { get; set; } = new();
                public TaskCompletionSource<List<string>> Tcs { get; set; } = new();
            }
        }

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

        [JsonPropertyName("deleted_count")]
        public int DeletedCount { get; set; } = 0;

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

        /// <summary>在 C 库（data3.bin，图片二进制库）中的偏移量；无图片时为 0</summary>
        [JsonPropertyName("data3_offset")]
        public long Data3Offset { get; set; }

        /// <summary>在 C 库中的记录长度（含元信息头）；无图片时为 0</summary>
        [JsonPropertyName("data3_length")]
        public int Data3Length { get; set; }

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

        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new();

        [JsonPropertyName("chunk_index")]
        public int ChunkIndex { get; set; }

        [JsonPropertyName("total_chunks")]
        public int TotalChunks { get; set; }

        /// <summary>向量类型：text（默认，旧数据为空亦视为 text）或 image；与 data.bin 中的向量标头一致</summary>
        [JsonPropertyName("vector_kind")]
        public string VectorKind { get; set; } = "";

        /// <summary>关联组 ID：同一批次入库的文本与图片共享，用于双向关联检索</summary>
        [JsonPropertyName("group_id")]
        public string GroupId { get; set; } = "";

        /// <summary>图片名称（仅图片条目）</summary>
        [JsonPropertyName("image_name")]
        public string ImageName { get; set; } = "";

        /// <summary>图片 MIME 类型（仅图片条目）</summary>
        [JsonPropertyName("image_mime")]
        public string ImageMime { get; set; } = "";

        /// <summary>图片宽度（像素）</summary>
        [JsonPropertyName("image_width")]
        public int ImageWidth { get; set; }

        /// <summary>图片高度（像素）</summary>
        [JsonPropertyName("image_height")]
        public int ImageHeight { get; set; }

        /// <summary>图片二进制字节数（不含 C 库记录头）</summary>
        [JsonPropertyName("image_size")]
        public int ImageSize { get; set; }

        /// <summary>图片二进制 SHA256（十六进制小写）</summary>
        [JsonPropertyName("image_sha256")]
        public string ImageSha256 { get; set; } = "";
    }

    /// <summary>搜索候选条目</summary>
    public class SearchCandidate
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public float[] Vector { get; set; } = Array.Empty<float>();

        /// <summary>向量类型：text 或 image（由向量记录标头识别）</summary>
        public string Kind { get; set; } = "text";

        /// <summary>关联组 ID</summary>
        public string GroupId { get; set; } = "";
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
        public List<string> Tags { get; set; } = new();
        public int ChunkIndex { get; set; }
        public int TotalChunks { get; set; }
        public string Timestamp { get; set; } = "";

        /// <summary>条目类型：text 或 image</summary>
        public string Kind { get; set; } = "text";

        /// <summary>关联组 ID</summary>
        public string GroupId { get; set; } = "";

        /// <summary>图片名称（仅图片条目）</summary>
        public string ImageName { get; set; } = "";

        /// <summary>图片 MIME 类型（仅图片条目）</summary>
        public string ImageMime { get; set; } = "";

        /// <summary>图片宽度（像素）</summary>
        public int ImageWidth { get; set; }

        /// <summary>图片高度（像素）</summary>
        public int ImageHeight { get; set; }

        /// <summary>图片二进制字节数（仅图片条目）</summary>
        public int ImageBytes { get; set; }
    }

    /// <summary>知识库条目摘要（数据浏览页用）</summary>
    public class KbEntrySummary
    {
        public string EntryId { get; set; } = "";
        public string ShardId { get; set; } = "";
        public string Timestamp { get; set; } = "";
        public string Hash { get; set; } = "";
        public string Source { get; set; } = "";
        public string Category { get; set; } = "";
        public List<string> Tags { get; set; } = new();
        public int ChunkIndex { get; set; }
        public int TotalChunks { get; set; }
        public int TextLength { get; set; }

        /// <summary>条目类型：text 或 image</summary>
        public string Kind { get; set; } = "text";

        /// <summary>关联组 ID</summary>
        public string GroupId { get; set; } = "";

        /// <summary>图片名称（仅图片条目）</summary>
        public string ImageName { get; set; } = "";

        /// <summary>图片 MIME 类型（仅图片条目）</summary>
        public string ImageMime { get; set; } = "";

        /// <summary>图片宽度（像素）</summary>
        public int ImageWidth { get; set; }

        /// <summary>图片高度（像素）</summary>
        public int ImageHeight { get; set; }

        /// <summary>图片二进制字节数（仅图片条目）</summary>
        public int ImageBytes { get; set; }
    }

    #endregion
}
