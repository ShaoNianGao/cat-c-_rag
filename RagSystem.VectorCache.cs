#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;

namespace RagSystem.Shard
{
    /// <summary>
    /// 分片向量内存缓存管理器
    /// 
    /// 设计原则：
    ///   1. 按分片整体加载到内存（一次性顺序IO，远快于逐条Seek）
    ///   2. LRU 淘汰：总内存超限时淘汰最久未访问的分片
    ///   3. 线程安全：ConcurrentDictionary + lock 保护写操作
    ///   4. 共享读取：多个搜索线程共享同一份内存数据，零拷贝
    ///   5. 降级模式：内存不足时自动降级为磁盘逐条IO
    /// 
    /// 配置项（.env）：
    ///   RAG_VECTOR_CACHE_ENABLED       = true/false  （默认 true）
    ///   RAG_VECTOR_CACHE_MAX_MEMORY_MB  = 2048        （默认 2GB）
    /// </summary>
    public static class VectorMemoryCache
    {
        private static readonly ConcurrentDictionary<string, CachedShard> _cache = new();
        private static long _totalMemoryBytes;
        private static readonly object _evictLock = new();

        // 配置（延迟加载）
        private static bool _enabled = true;
        private static long _maxMemoryBytes = 2L * 1024 * 1024 * 1024; // 2GB
        private static int _idleTimeoutMinutes = 5; // 空闲超时（分钟）
        private static int _checkIntervalSeconds = 60; // 检查间隔（秒）
        private static bool _configLoaded = false;

        // 空闲监控定时器
        private static Timer? _idleMonitorTimer;
        private static readonly object _monitorLock = new();

        private static void EnsureConfig()
        {
            if (_configLoaded) return;
            _enabled = ConfigManager.GetEnv("RAG_VECTOR_CACHE_ENABLED", "true") != "false";
            int maxMB = ConfigManager.GetEnvInt("RAG_VECTOR_CACHE_MAX_MEMORY_MB", 2048);
            _maxMemoryBytes = (long)maxMB * 1024 * 1024;
            _idleTimeoutMinutes = ConfigManager.GetEnvInt("RAG_VECTOR_CACHE_IDLE_TIMEOUT_MINUTES", 5);
            _checkIntervalSeconds = ConfigManager.GetEnvInt("RAG_VECTOR_CACHE_CHECK_INTERVAL_SECONDS", 60);
            _configLoaded = true;
            Console.WriteLine($"[VectorCache] 配置: enabled={_enabled}, maxMemory={maxMB}MB, idleTimeout={_idleTimeoutMinutes}min");
        }

        /// <summary>
        /// 启动空闲监控定时器（定期检查并释放超时分片）
        /// </summary>
        public static void StartIdleMonitor()
        {
            EnsureConfig();

            if (!_enabled)
            {
                Console.WriteLine("[VectorCache] 缓存已禁用，跳过空闲监控");
                return;
            }

            lock (_monitorLock)
            {
                if (_idleMonitorTimer != null)
                    return;

                _idleMonitorTimer = new Timer(
                    CheckAndEvictIdleShards,
                    null,
                    TimeSpan.FromSeconds(_checkIntervalSeconds),
                    TimeSpan.FromSeconds(_checkIntervalSeconds)
                );

                Console.WriteLine($"[VectorCache] 空闲监控已启动: 每{_checkIntervalSeconds}s检查, >{_idleTimeoutMinutes}min无访问则释放");
            }
        }

        /// <summary>
        /// 停止空闲监控定时器
        /// </summary>
        public static void StopIdleMonitor()
        {
            lock (_monitorLock)
            {
                _idleMonitorTimer?.Dispose();
                _idleMonitorTimer = null;
            }
        }

        /// <summary>
        /// 检查并释放空闲超时的分片
        /// </summary>
        private static void CheckAndEvictIdleShards(object? state)
        {
            if (_cache.IsEmpty) return;

            var now = DateTime.UtcNow;
            int evictedCount = 0;

            foreach (var kv in _cache)
            {
                var idleMinutes = (now - kv.Value.LastAccess).TotalMinutes;
                if (idleMinutes >= _idleTimeoutMinutes)
                {
                    Invalidate(kv.Key);
                    evictedCount++;
                }
            }

            if (evictedCount > 0)
            {
                Console.WriteLine($"[VectorCache] 空闲淘汰: {evictedCount}个分片, 剩余内存 {Interlocked.Read(ref _totalMemoryBytes) / 1024 / 1024}MB");
            }
        }

        /// <summary>
        /// 获取分片的候选向量（优先从内存缓存读取，线程安全）
        /// 多个搜索线程可同时读取同一分片的缓存数据
        /// </summary>
        public static List<SearchCandidate> GetOrLoad(string shardId, string ragRoot)
        {
            EnsureConfig();

            if (!_enabled)
                return LoadFromDisk(shardId, ragRoot);

            // 1. 快速路径：缓存命中（无锁读取）
            if (_cache.TryGetValue(shardId, out var cached))
            {
                cached.LastAccess = DateTime.UtcNow;
                Interlocked.Increment(ref cached.HitCount);
                return cached.Candidates;
            }

            // 2. 缓存未命中：加载并缓存（需要锁）
            return LoadAndCache(shardId, ragRoot);
        }

        /// <summary>
        /// 从磁盘加载分片向量并缓存到内存
        /// </summary>
        private static List<SearchCandidate> LoadAndCache(string shardId, string ragRoot)
        {
            string shardPath = Path.Combine(ragRoot, shardId);
            string dataBinPath = Path.Combine(shardPath, "data.bin");
            string offsetIndexPath = Path.Combine(shardPath, "offset.index");

            // 检查文件是否存在
            if (!File.Exists(dataBinPath))
            {
                Console.WriteLine($"[VectorCache] 分片 {shardId} 的 data.bin 不存在: {dataBinPath}");
                return new List<SearchCandidate>();
            }
            if (!File.Exists(offsetIndexPath))
            {
                Console.WriteLine($"[VectorCache] 分片 {shardId} 的 offset.index 不存在: {offsetIndexPath}");
                return new List<SearchCandidate>();
            }

            // 读取 offset_index（使用共享读写+删除，避免与写入/替换冲突）
            OffsetIndex? offsetIndex;
            try
            {
                string json = ReadOffsetIndexJson(offsetIndexPath);
                offsetIndex = JsonSerializer.Deserialize<OffsetIndex>(json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[VectorCache] 分片 {shardId} 的 offset.index 读取失败: {ex.Message}");
                return new List<SearchCandidate>();
            }

            if (offsetIndex?.Entries == null || offsetIndex.Entries.Count == 0)
                return new List<SearchCandidate>();

            // 统计有效条目数
            int validCount = 0;
            foreach (var (_, entry) in offsetIndex.Entries)
            {
                if (!entry.IsDeleted)
                    validCount++;
            }

            if (validCount == 0)
                return new List<SearchCandidate>();

            // 先读一条获取维度
            int dim = 0;
            using (var probeFs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                foreach (var (_, entry) in offsetIndex.Entries)
                {
                    if (entry.IsDeleted) continue;
                    probeFs.Seek(entry.DataOffset, SeekOrigin.Begin);
                    byte[] dimBuf = new byte[4];
                    probeFs.Read(dimBuf, 0, 4);
                    dim = BitConverter.ToInt32(dimBuf, 0);
                    break;
                }
            }

            if (dim == 0)
                return new List<SearchCandidate>();

            // 估算内存占用（向量数据 + 对象开销 + 字符串）
            long estimatedMemory = (long)validCount * ((long)dim * 4 + 160);

            lock (_evictLock)
            {
                // 再次检查缓存（可能在等锁期间被其他线程加载了）
                if (_cache.TryGetValue(shardId, out var existing))
                {
                    existing.LastAccess = DateTime.UtcNow;
                    return existing.Candidates;
                }

                // 尝试淘汰旧数据腾出空间
                int evictCount = 0;
                while (_totalMemoryBytes + estimatedMemory > _maxMemoryBytes && _cache.Count > 0)
                {
                    EvictOldest();
                    evictCount++;
                }

                if (_totalMemoryBytes + estimatedMemory > _maxMemoryBytes)
                {
                    // 内存不足，降级为磁盘IO模式
                    Console.WriteLine($"[VectorCache] 内存不足 ({_totalMemoryBytes / 1024 / 1024}MB + {estimatedMemory / 1024 / 1024}MB > {_maxMemoryBytes / 1024 / 1024}MB)，分片 {shardId} 降级为磁盘IO");
                    return LoadFromDisk(shardId, ragRoot);
                }

                // ═══ 一次性顺序加载整个分片到内存 ═══
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var candidates = LoadAllVectorsSequential(dataBinPath, offsetIndex, dim);
                sw.Stop();

                _cache[shardId] = new CachedShard
                {
                    ShardId = shardId,
                    Candidates = candidates,
                    LastAccess = DateTime.UtcNow,
                    MemoryBytes = estimatedMemory,
                    HitCount = 1,
                    Dimension = dim
                };

                Interlocked.Add(ref _totalMemoryBytes, estimatedMemory);

                Console.WriteLine($"[VectorCache] 缓存分片 {shardId}: {candidates.Count} 条 × {dim}维, " +
                    $"耗时 {sw.ElapsedMilliseconds}ms, " +
                    $"占用 ~{estimatedMemory / 1024 / 1024}MB, " +
                    $"总缓存 {_totalMemoryBytes / 1024 / 1024}MB / {_maxMemoryBytes / 1024 / 1024}MB" +
                    (evictCount > 0 ? $", 淘汰 {evictCount} 个旧分片" : ""));

                return candidates;
            }
        }

        /// <summary>
        /// 一次性顺序加载整个分片的向量数据（高性能）
        /// 使用 Buffer.BlockCopy 批量转换，避免逐条 ReadSingle
        /// </summary>
        private static List<SearchCandidate> LoadAllVectorsSequential(
            string dataBinPath, OffsetIndex offsetIndex, int expectedDim)
        {
            var candidates = new List<SearchCandidate>(offsetIndex.Entries.Count);

            using var fs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // 预分配字节缓冲区（一次读取一条向量的原始字节）
            int headerSize = 4; // int32 dim
            int vectorByteSize = expectedDim * 4;
            byte[] headerBuf = new byte[headerSize];
            byte[] vecBuf = new byte[vectorByteSize];

            foreach (var (id, entry) in offsetIndex.Entries)
            {
                if (entry.IsDeleted) continue;

                fs.Seek(entry.DataOffset, SeekOrigin.Begin);

                // 读取维度头
                int read = fs.Read(headerBuf, 0, headerSize);
                if (read < headerSize) continue;
                int dim = BitConverter.ToInt32(headerBuf, 0);

                // 读取向量数据（批量字节拷贝，比逐条 ReadSingle 快 3-5 倍）
                int actualVecBytes = dim * 4;
                if (actualVecBytes > vecBuf.Length)
                    vecBuf = new byte[actualVecBytes]; // 扩容（罕见情况）

                int totalRead = 0;
                while (totalRead < actualVecBytes)
                {
                    int n = fs.Read(vecBuf, totalRead, actualVecBytes - totalRead);
                    if (n == 0) break;
                    totalRead += n;
                }

                if (totalRead < actualVecBytes) continue;

                // BlockCopy 批量转换字节到 float 数组
                float[] vector = new float[dim];
                Buffer.BlockCopy(vecBuf, 0, vector, 0, actualVecBytes);

                candidates.Add(new SearchCandidate
                {
                    Id = id,
                    Vector = vector
                });
            }

            return candidates;
        }

        /// <summary>
        /// 降级模式：从磁盘逐条流式加载（内存不足时使用，用完即弃）
        /// </summary>
        public static List<SearchCandidate> LoadFromDisk(string shardId, string ragRoot)
        {
            string shardPath = Path.Combine(ragRoot, shardId);
            string offsetIndexPath = Path.Combine(shardPath, "offset.index");
            string dataBinPath = Path.Combine(shardPath, "data.bin");

            var candidates = new List<SearchCandidate>();
            if (!File.Exists(dataBinPath)) return candidates;

            OffsetIndex? offsetIndex;
            try
            {
                string json = ReadOffsetIndexJson(offsetIndexPath);
                offsetIndex = JsonSerializer.Deserialize<OffsetIndex>(json);
            }
            catch { return candidates; }

            if (offsetIndex?.Entries == null) return candidates;

            using var fs = new FileStream(dataBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var br = new BinaryReader(fs, Encoding.UTF8, false);

            foreach (var (id, entry) in offsetIndex.Entries)
            {
                if (entry.IsDeleted) continue;
                fs.Seek(entry.DataOffset, SeekOrigin.Begin);
                int d = br.ReadInt32();
                float[] vector = new float[d];
                for (int i = 0; i < d; i++)
                    vector[i] = br.ReadSingle();
                candidates.Add(new SearchCandidate { Id = id, Vector = vector });
            }

            Console.WriteLine($"[VectorCache] 磁盘IO加载分片 {shardId}: {candidates.Count} 条（降级模式）");
            return candidates;
        }

        /// <summary>
        /// 使指定分片的缓存失效（当分片数据变更时调用）
        /// 线程安全，可并发调用
        /// </summary>
        public static void Invalidate(string shardId)
        {
            if (_cache.TryRemove(shardId, out var removed))
            {
                Interlocked.Add(ref _totalMemoryBytes, -removed.MemoryBytes);
                Console.WriteLine($"[VectorCache] 失效分片 {shardId}: 释放 ~{removed.MemoryBytes / 1024 / 1024}MB, " +
                    $"累计命中 {removed.HitCount} 次, 总缓存 {_totalMemoryBytes / 1024 / 1024}MB");
            }
        }

        /// <summary>
        /// 淘汰最久未使用的分片缓存（LRU）
        /// </summary>
        private static void EvictOldest()
        {
            string? oldestKey = null;
            DateTime oldestTime = DateTime.MaxValue;

            foreach (var kv in _cache)
            {
                if (kv.Value.LastAccess < oldestTime)
                {
                    oldestTime = kv.Value.LastAccess;
                    oldestKey = kv.Key;
                }
            }

            if (oldestKey != null && _cache.TryRemove(oldestKey, out var removed))
            {
                Interlocked.Add(ref _totalMemoryBytes, -removed.MemoryBytes);
                Console.WriteLine($"[VectorCache] LRU淘汰分片 {oldestKey}: 释放 ~{removed.MemoryBytes / 1024 / 1024}MB, " +
                    $"累计命中 {removed.HitCount} 次");
            }
        }

        /// <summary>
        /// 清空所有缓存
        /// </summary>
        public static void Clear()
        {
            lock (_evictLock)
            {
                int count = _cache.Count;
                long mem = Interlocked.Read(ref _totalMemoryBytes);
                _cache.Clear();
                Interlocked.Exchange(ref _totalMemoryBytes, 0);
                Console.WriteLine($"[VectorCache] 已清空所有缓存: {count} 个分片, ~{mem / 1024 / 1024}MB");
            }
        }

        /// <summary>
        /// 获取缓存统计信息
        /// </summary>
        public static CacheStats GetStats()
        {
            var shards = new List<ShardCacheInfo>();
            foreach (var kv in _cache)
            {
                shards.Add(new ShardCacheInfo
                {
                    ShardId = kv.Value.ShardId,
                    CandidateCount = kv.Value.Candidates.Count,
                    Dimension = kv.Value.Dimension,
                    MemoryMB = kv.Value.MemoryBytes / 1024 / 1024,
                    HitCount = kv.Value.HitCount,
                    LastAccess = kv.Value.LastAccess
                });
            }

            return new CacheStats
            {
                Enabled = _enabled,
                ShardCount = _cache.Count,
                TotalMemoryMB = Interlocked.Read(ref _totalMemoryBytes) / 1024 / 1024,
                MaxMemoryMB = _maxMemoryBytes / 1024 / 1024,
                Shards = shards.OrderByDescending(s => s.LastAccess).ToList()
            };
        }

        /// <summary>
        /// 以共享读写+删除方式读取 offset.index，避免与并发写入/替换冲突
        /// </summary>
        private static string ReadOffsetIndexJson(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        private class CachedShard
        {
            public string ShardId = "";
            public List<SearchCandidate> Candidates = new();
            public DateTime LastAccess;
            public long MemoryBytes;
            public int HitCount;
            public int Dimension;
        }
    }

    /// <summary>缓存统计信息</summary>
    public class CacheStats
    {
        public bool Enabled { get; set; }
        public int ShardCount { get; set; }
        public long TotalMemoryMB { get; set; }
        public long MaxMemoryMB { get; set; }
        public List<ShardCacheInfo> Shards { get; set; } = new();
    }

    /// <summary>单个分片的缓存信息</summary>
    public class ShardCacheInfo
    {
        public string ShardId { get; set; } = "";
        public int CandidateCount { get; set; }
        public int Dimension { get; set; }
        public long MemoryMB { get; set; }
        public int HitCount { get; set; }
        public DateTime LastAccess { get; set; }
    }
}
