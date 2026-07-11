#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;
using RagSystem.Embedding;
using RagSystem.KB;
using RagSystem.Shard;
using RagSystem.Threading;
using RagSystem.Ws;

namespace RagSystem.Ingest
{
    /// <summary>
    /// 数据入库模块 (trdata) —— 多线程并行版
    /// 
    /// 流程：文本分块 → 并行 Embedding → 批量写入分片
    /// 
    /// 并行策略：
    /// - Embedding API 调用：并行（受线程管理器并发控制）
    /// - 磁盘写入：通过线程管理器的写锁串行，防止冲突
    /// - 去重检查：在写锁内执行，保证一致性
    /// </summary>
    public class IngestService
    {
        private static readonly Lazy<IngestService> _instance =
            new Lazy<IngestService>(() => new IngestService());
        public static IngestService Instance => _instance.Value;

        private IngestService() { }

        /// <summary>
        /// 单条文本入库（不分块）
        /// </summary>
        public async Task<IngestResult> IngestSingleAsync(string text, WsClientContext? client = null)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("入库文本不能为空");

            string taskId = $"ingest_single_{DateTime.Now:HHmmss}_{Guid.NewGuid():N}"[..32];

            return await ThreadPoolManager.Instance.ExecuteWriteAsync(taskId, "单条入库",
                async ct =>
                {
                    await ProgressAsync(client, "ingest", "正在检查重复...");
                    if (ShardManager.Instance.IsDuplicate(text))
                    {
                        return new IngestResult
                        {
                            Success = false,
                            Message = "该文本已存在（哈希重复），跳过入库",
                            Skipped = 1
                        };
                    }

                    await ProgressAsync(client, "ingest", "正在生成向量...");
                    ct.ThrowIfCancellationRequested();
                    float[] vector = await EmbeddingService.Instance.GetEmbeddingAsync(text);

                    await ProgressAsync(client, "ingest", "正在写入分片...");
                    var shard = ShardManager.Instance.GetOrCreateActiveShard();
                    string entryId = ShardManager.Instance.AddEntryWithRetry(shard.Id, vector, text);

                    return new IngestResult
                    {
                        Success = true,
                        Message = "入库成功",
                        Inserted = 1,
                        Entries = new List<IngestedEntry>
                        {
                            new IngestedEntry
                            {
                                Id = entryId,
                                Shard = shard.Id,
                                VectorDimension = vector.Length,
                                TextLength = text.Length,
                                Hash = ShardManager.ComputeHash(text)
                            }
                        }
                    };
                },
                async msg => await ProgressAsync(client, "ingest", msg));
        }

        /// <summary>
        /// 文本入库（自动分块 + 全量并行 Embedding + 熔断保护 + 批量写入）
        /// 
        /// 流程：
        ///   阶段0: 预检查 Embedding 服务可用性
        ///   阶段1: 切片（自动分块 + 重叠）
        ///   阶段2: 全部结果缓存到内存（去重过滤）
        ///   阶段3: 一次性批量写入磁盘（单次文件打开 + 重试）
        /// 
        /// 大数据量时自动按内存阈值分批写入，防止 OOM
        /// </summary>
        public async Task<IngestResult> IngestWithChunksAsync(string text, string source = "direct",
            List<string>? tags = null, string kbId = "default", WsClientContext? client = null,
            int chunkSize = 0, int chunkOverlap = 0)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("入库文本不能为空");

            var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
            if (shardMgr == null)
            {
                return new IngestResult
                {
                    Success = false,
                    Message = $"知识库不存在: {kbId}"
                };
            }

            // 优先使用调用方传入的分块参数，未传入（<=0）时回退到环境变量配置
            if (chunkSize <= 0) chunkSize = ConfigManager.GetEnvInt("RAG_CHUNK_SIZE", 500);
            if (chunkOverlap <= 0) chunkOverlap = ConfigManager.GetEnvInt("RAG_CHUNK_OVERLAP", 50);

            // ═══════════════════════════════════════════
            // 阶段0: 预检查 Embedding 服务
            // ═══════════════════════════════════════════
            await ProgressAsync(client, "ingest", "🔍 检查 Embedding 服务...");
            try
            {
                var testResult = await EmbeddingService.Instance.TestConnectionAsync();
                if (!testResult.Success)
                {
                    return new IngestResult
                    {
                        Success = false,
                        Message = $"Embedding 服务不可用: {testResult.Message}\n请确保服务已启动后重试。"
                    };
                }
                Console.WriteLine($"[Ingest] Embedding 服务正常: {testResult.Message}");
            }
            catch (Exception ex)
            {
                return new IngestResult
                {
                    Success = false,
                    Message = $"Embedding 服务连接测试失败: {ex.Message}\n请确保服务已启动后重试。"
                };
            }

            // ═══════════════════════════════════════════
            // 阶段1: 切片
            // ═══════════════════════════════════════════
            await ProgressAsync(client, "ingest", $"正在分块（块大小={chunkSize}，重叠={chunkOverlap}）...");
            var chunks = ChunkText(text, chunkSize, chunkOverlap);

            if (chunks.Count == 0)
            {
                return new IngestResult
                {
                    Success = false,
                    Message = "分块结果为空，文本可能太短"
                };
            }

            await ProgressAsync(client, "ingest", $"分为 {chunks.Count} 个块，开始全量并行 Embedding...");

            string taskId = $"ingest_chunk_{DateTime.Now:HHmmss}_{Guid.NewGuid():N}"[..32];

            // 准备带索引的块数据
            var indexedChunks = chunks.Select((chunk, idx) => new ChunkWithIndex
            {
                Text = chunk,
                Index = idx,
                TotalChunks = chunks.Count
            }).ToList();

            // ═══════════════════════════════════════════
            // 阶段2: 全量并行 Embedding + 内存缓存 + 熔断保护
            // ═══════════════════════════════════════════
            int inserted = 0;
            int skipped = 0;
            int failed = 0;  // 失败计数
            int totalChunks = chunks.Count;
            int completedChunks = 0;

            // 并发度控制：默认使用 CPU 核心数 × 2，可通过配置调整
            int maxConcurrency = ConfigManager.GetEnvInt("RAG_EMBED_CONCURRENCY", Environment.ProcessorCount * 2);
            // 熔断阈值：连续失败超过此数量，停止任务
            int failureThreshold = ConfigManager.GetEnvInt("RAG_EMBED_FAILURE_THRESHOLD", 5);
            
            var semaphore = new SemaphoreSlim(maxConcurrency);
            var cts = new CancellationTokenSource();  // 用于熔断取消

            // 内存写入缓冲区（所有 Embedding 结果先缓存到这里）
            var writeBuffer = new ConcurrentBag<(float[] vector, string text, int chunkIndex, int totalChunks)>();

            await ThreadPoolManager.Instance.ExecuteWriteAsync(taskId,
                $"分块入库({totalChunks}块)",
                async ct =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();

                    // ── 阶段2: 全量并行 Embedding（带熔断保护）──
                    // 所有切片同时发射 Embedding 请求，通过 Semaphore 控制并发度
                    var embeddingTasks = indexedChunks.Select(async chunk =>
                    {
                        // 熔断检查：如果已有太多失败，跳过剩余任务
                        if (cts.IsCancellationRequested)
                        {
                            return (chunk, vec: Array.Empty<float>());
                        }

                        await semaphore.WaitAsync(ct);
                        try
                        {
                            // 再次检查熔断状态
                            if (cts.IsCancellationRequested)
                            {
                                return (chunk, vec: Array.Empty<float>());
                            }

                            float[] vec = await EmbeddingService.Instance.GetEmbeddingAsync(chunk.Text);
                            
                            // 成功：重置失败计数
                            Interlocked.Exchange(ref failed, 0);

                            // 实时进度更新（每完成 10% 报告一次）
                            int done = Interlocked.Increment(ref completedChunks);
                            if (done % Math.Max(1, totalChunks / 10) == 0 || done == totalChunks)
                            {
                                await ProgressAsync(client, "ingest",
                                    $"🚀 Embedding 进度: {done}/{totalChunks} ({done * 100 / totalChunks}%)");
                            }

                            return (chunk, vec);
                        }
                        catch (Exception ex)
                        {
                            // 失败：增加失败计数
                            int currentFailed = Interlocked.Increment(ref failed);
                            Console.WriteLine($"[Ingest] Embedding 失败 ({currentFailed}/{failureThreshold}): {ex.Message}");

                            // 熔断：连续失败超过阈值，取消所有任务
                            if (currentFailed >= failureThreshold)
                            {
                                Console.WriteLine($"[Ingest] ⚠️ 触发熔断：连续失败 {currentFailed} 次，停止任务");
                                cts.Cancel();
                                await ProgressAsync(client, "ingest",
                                    $"⚠️ Embedding 服务异常，连续失败 {currentFailed} 次，已停止任务");
                            }

                            return (chunk, vec: Array.Empty<float>());
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    });

                    // 等待全部完成（或被熔断取消）
                    var embedded = await Task.WhenAll(embeddingTasks);

                    sw.Stop();
                    
                    // 检查是否被熔断
                    if (cts.IsCancellationRequested)
                    {
                        Console.WriteLine($"[Ingest] ❌ 任务被熔断取消，已完成 {completedChunks}/{totalChunks}");
                        throw new Exception($"Embedding 服务异常，连续失败超过 {failureThreshold} 次，任务已取消");
                    }

                    Console.WriteLine($"[Ingest] Embedding 完成: {embedded.Length} 块, " +
                        $"耗时 {sw.ElapsedMilliseconds}ms, 并发度 {maxConcurrency}");

                    await ProgressAsync(client, "ingest",
                        $"✅ Embedding 全部完成: {embedded.Length} 块, 耗时 {sw.ElapsedMilliseconds}ms");

                    // ── 阶段2.5: 去重过滤 + 写入内存缓存 ──
                    await ProgressAsync(client, "ingest", $"🔍 去重过滤中...");

                    foreach (var (chunk, vector) in embedded)
                    {
                        ct.ThrowIfCancellationRequested();

                        // 跳过失败的 Embedding（空向量）
                        if (vector.Length == 0)
                        {
                            continue;
                        }

                        if (shardMgr.IsDuplicate(chunk.Text))
                        {
                            Interlocked.Increment(ref skipped);
                            continue;
                        }

                        writeBuffer.Add((vector, chunk.Text, chunk.Index, chunk.TotalChunks));
                    }

                    Console.WriteLine($"[Ingest] 去重完成: {writeBuffer.Count} 条待写入, {skipped} 条重复跳过");
                    await ProgressAsync(client, "ingest",
                        $"📋 去重完成: {writeBuffer.Count} 条待写入, {skipped} 条重复跳过");

                    // ═══════════════════════════════════════════
                    // 阶段3: 批量写入磁盘
                    // ═══════════════════════════════════════════
                    if (writeBuffer.IsEmpty)
                    {
                        await ProgressAsync(client, "ingest", "⚠️ 没有新数据需要写入（全部重复）");
                        return true;
                    }

                    // 内存阈值：超过此数量时分批写入磁盘，防止 OOM
                    // 默认 50000 条（约 50000 × (1024维 × 4字节 + 文本) ≈ 200MB+）
                    int memThreshold = ConfigManager.GetEnvInt("RAG_WRITE_BUFFER_THRESHOLD", 50000);
                    var bufferList = writeBuffer.ToList();

                    if (bufferList.Count <= memThreshold)
                    {
                        // ── 小数据量：一次性全部写入 ──
                        await ProgressAsync(client, "ingest",
                            $"💾 一次性写入 {bufferList.Count} 条到磁盘...");

                        var shard = shardMgr.GetOrCreateActiveShard();
                        var writeItems = bufferList.Select(b =>
                            (b.vector, b.text, (string?)null, (string?)source, tags, b.chunkIndex, b.totalChunks)).ToList();

                        var entryIds = await shardMgr.AddEntriesExAsync(shard.Id, writeItems);
                        inserted = entryIds.Count;
                    }
                    else
                    {
                        // ── 大数据量：按阈值分批写入，防止 OOM ──
                        int totalBatches = (bufferList.Count + memThreshold - 1) / memThreshold;
                        Console.WriteLine($"[Ingest] 数据量 {bufferList.Count} 超过阈值 {memThreshold}，分 {totalBatches} 批写入");

                        for (int b = 0; b < totalBatches; b++)
                        {
                            ct.ThrowIfCancellationRequested();

                            int start = b * memThreshold;
                            int count = Math.Min(memThreshold, bufferList.Count - start);
                            var batch = bufferList.GetRange(start, count);

                            await ProgressAsync(client, "ingest",
                                $"💾 分批写入 {b + 1}/{totalBatches}: {count} 条...");

                            var shard = shardMgr.GetOrCreateActiveShard();
                            var writeItems = batch.Select(item =>
                                (item.vector, item.text, (string?)null, (string?)source, tags, item.chunkIndex, item.totalChunks)).ToList();

                            var entryIds = await shardMgr.AddEntriesExAsync(shard.Id, writeItems);
                            Interlocked.Add(ref inserted, entryIds.Count);
                        }
                    }

                    return true;
                },
                async msg => await ProgressAsync(client, "ingest", msg));

            // 构建入库结果
            var entries = writeBuffer
                .Select((item, i) => new IngestedEntry
                {
                    Id = $"entry_{i}",
                    Shard = "",
                    VectorDimension = item.vector.Length,
                    TextLength = item.text.Length,
                    Hash = ShardManager.ComputeHash(item.text),
                    ChunkIndex = item.chunkIndex,
                    TotalChunks = item.totalChunks
                })
                .ToList();

            return new IngestResult
            {
                Success = true,
                Message = $"入库完成：{inserted} 条入库，{skipped} 条重复跳过，共 {totalChunks} 块",
                Inserted = inserted,
                Skipped = skipped,
                TotalChunks = totalChunks,
                Source = source,
                Entries = entries
            };
        }

        /// <summary>
        /// 批量独立文本入库（全量并行 + 熔断保护）
        /// 
        /// 流程：
        ///   阶段0: 预检查 Embedding 服务可用性
        ///   阶段1: 全量并行 Embedding（熔断：连续失败 5 次停止）
        ///   阶段2: 全部结果缓存到内存（去重过滤）
        ///   阶段3: 一次性批量写入磁盘
        /// </summary>
        public async Task<IngestResult> IngestBatchAsync(List<string> texts, string source = "direct",
            WsClientContext? client = null)
        {
            if (texts == null || texts.Count == 0)
                throw new ArgumentException("文本列表不能为空");

            string taskId = $"ingest_batch_{DateTime.Now:HHmmss}_{Guid.NewGuid():N}"[..32];

            // 过滤空文本
            var validTexts = texts.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            int emptySkipped = texts.Count - validTexts.Count;

            if (validTexts.Count == 0)
            {
                return new IngestResult
                {
                    Success = false,
                    Message = "没有有效文本需要入库（全部为空）"
                };
            }

            // ═══════════════════════════════════════════
            // 阶段0: 预检查 Embedding 服务
            // ═══════════════════════════════════════════
            await ProgressAsync(client, "ingest_batch", "🔍 检查 Embedding 服务...");
            try
            {
                var testResult = await EmbeddingService.Instance.TestConnectionAsync();
                if (!testResult.Success)
                {
                    return new IngestResult
                    {
                        Success = false,
                        Message = $"Embedding 服务不可用: {testResult.Message}\n请确保服务已启动后重试。"
                    };
                }
                Console.WriteLine($"[IngestBatch] Embedding 服务正常: {testResult.Message}");
            }
            catch (Exception ex)
            {
                return new IngestResult
                {
                    Success = false,
                    Message = $"Embedding 服务连接测试失败: {ex.Message}\n请确保服务已启动后重试。"
                };
            }

            await ProgressAsync(client, "ingest_batch",
                $"批量入库: {validTexts.Count} 条有效文本，开始全量并行处理...");

            // ═══════════════════════════════════════════
            // 阶段1: 全量并行 Embedding + 熔断保护
            // ═══════════════════════════════════════════
            var results = new ConcurrentBag<IngestedEntry>();
            int inserted = 0;
            int skipped = 0;
            int failed = 0;
            int completedCount = 0;
            int totalCount = validTexts.Count;

            int maxConcurrency = ConfigManager.GetEnvInt("RAG_EMBED_CONCURRENCY", Environment.ProcessorCount * 2);
            int failureThreshold = ConfigManager.GetEnvInt("RAG_EMBED_FAILURE_THRESHOLD", 5);
            
            var semaphore = new SemaphoreSlim(maxConcurrency);
            var cts = new CancellationTokenSource();

            // 内存缓存：存储所有 Embedding 结果
            var writeBuffer = new ConcurrentBag<(float[] vector, string text)>();

            await ThreadPoolManager.Instance.ExecuteWriteAsync(taskId,
                $"批量入库({validTexts.Count}条)",
                async ct =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();

                    // 全量并行 Embedding（带熔断保护）
                    var embeddingTasks = validTexts.Select(async text =>
                    {
                        // 熔断检查
                        if (cts.IsCancellationRequested)
                        {
                            return (text, vec: Array.Empty<float>());
                        }

                        await semaphore.WaitAsync(ct);
                        try
                        {
                            if (cts.IsCancellationRequested)
                            {
                                return (text, vec: Array.Empty<float>());
                            }

                            float[] vec = await EmbeddingService.Instance.GetEmbeddingAsync(text);
                            
                            // 成功：重置失败计数
                            Interlocked.Exchange(ref failed, 0);

                            // 进度更新（每完成 10% 报告一次）
                            int done = Interlocked.Increment(ref completedCount);
                            if (done % Math.Max(1, totalCount / 10) == 0 || done == totalCount)
                            {
                                await ProgressAsync(client, "ingest_batch",
                                    $"🚀 Embedding 进度: {done}/{totalCount} ({done * 100 / totalCount}%)");
                            }

                            return (text, vec);
                        }
                        catch (Exception ex)
                        {
                            int currentFailed = Interlocked.Increment(ref failed);
                            Console.WriteLine($"[IngestBatch] Embedding 失败 ({currentFailed}/{failureThreshold}): {ex.Message}");

                            if (currentFailed >= failureThreshold)
                            {
                                Console.WriteLine($"[IngestBatch] ⚠️ 触发熔断：连续失败 {currentFailed} 次，停止任务");
                                cts.Cancel();
                                await ProgressAsync(client, "ingest_batch",
                                    $"⚠️ Embedding 服务异常，连续失败 {currentFailed} 次，已停止任务");
                            }

                            return (text, vec: Array.Empty<float>());
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    });

                    var embedded = await Task.WhenAll(embeddingTasks);

                    sw.Stop();

                    // 检查是否被熔断
                    if (cts.IsCancellationRequested)
                    {
                        throw new Exception($"Embedding 服务异常，连续失败超过 {failureThreshold} 次，任务已取消");
                    }

                    Console.WriteLine($"[IngestBatch] Embedding 完成: {embedded.Length} 条, " +
                        $"耗时 {sw.ElapsedMilliseconds}ms, 并发度 {maxConcurrency}");

                    await ProgressAsync(client, "ingest_batch",
                        $"✅ Embedding 全部完成: {embedded.Length} 条, 耗时 {sw.ElapsedMilliseconds}ms");

                    // ═══════════════════════════════════════════
                    // 阶段2: 去重过滤 + 写入内存缓存
                    // ═══════════════════════════════════════════
                    await ProgressAsync(client, "ingest_batch", "🔍 去重过滤中...");

                    foreach (var (text, vector) in embedded)
                    {
                        ct.ThrowIfCancellationRequested();

                        // 跳过失败的 Embedding（空向量）
                        if (vector.Length == 0)
                        {
                            continue;
                        }

                        if (ShardManager.Instance.IsDuplicate(text))
                        {
                            Interlocked.Increment(ref skipped);
                            continue;
                        }

                        writeBuffer.Add((vector, text));
                    }

                    Console.WriteLine($"[IngestBatch] 去重完成: {writeBuffer.Count} 条待写入, {skipped} 条重复跳过");
                    await ProgressAsync(client, "ingest_batch",
                        $"📋 去重完成: {writeBuffer.Count} 条待写入, {skipped} 条重复跳过");

                    // ═══════════════════════════════════════════
                    // 阶段3: 批量写入磁盘
                    // ═══════════════════════════════════════════
                    if (writeBuffer.IsEmpty)
                    {
                        await ProgressAsync(client, "ingest_batch", "⚠️ 没有新数据需要写入（全部重复）");
                        return true;
                    }

                    int memThreshold = ConfigManager.GetEnvInt("RAG_WRITE_BUFFER_THRESHOLD", 50000);
                    var bufferList = writeBuffer.ToList();

                    if (bufferList.Count <= memThreshold)
                    {
                        // 小数据量：一次性全部写入
                        await ProgressAsync(client, "ingest_batch",
                            $"💾 一次性写入 {bufferList.Count} 条到磁盘...");

                        var shard = ShardManager.Instance.GetOrCreateActiveShard();
                        var writeItems = bufferList.Select(b =>
                            (b.vector, b.text, (string?)null, (string?)source, (List<string>?)null, 0, 0)).ToList();

                        var entryIds = await ShardManager.Instance.AddEntriesExAsync(shard.Id, writeItems);
                        inserted = entryIds.Count;
                    }
                    else
                    {
                        // 大数据量：按阈值分批写入
                        int totalBatches = (bufferList.Count + memThreshold - 1) / memThreshold;
                        Console.WriteLine($"[IngestBatch] 数据量 {bufferList.Count} 超过阈值 {memThreshold}，分 {totalBatches} 批写入");

                        for (int b = 0; b < totalBatches; b++)
                        {
                            ct.ThrowIfCancellationRequested();

                            int start = b * memThreshold;
                            int count = Math.Min(memThreshold, bufferList.Count - start);
                            var batch = bufferList.GetRange(start, count);

                            await ProgressAsync(client, "ingest_batch",
                                $"💾 分批写入 {b + 1}/{totalBatches}: {count} 条...");

                            var shard = ShardManager.Instance.GetOrCreateActiveShard();
                            var writeItems = batch.Select(item =>
                                (item.vector, item.text, (string?)null, (string?)source, (List<string>?)null, 0, 0)).ToList();

                            var entryIds = await ShardManager.Instance.AddEntriesExAsync(shard.Id, writeItems);
                            Interlocked.Add(ref inserted, entryIds.Count);
                        }
                    }

                    return true;
                },
                async msg => await ProgressAsync(client, "ingest_batch", msg));

            int totalSkipped = skipped + emptySkipped;

            return new IngestResult
            {
                Success = true,
                Message = $"批量入库完成：{inserted} 条入库，{totalSkipped} 条跳过",
                Inserted = inserted,
                Skipped = totalSkipped,
                Source = source,
                Entries = results.ToList()
            };
        }

        /// <summary>
        /// 取消正在执行的入库任务
        /// </summary>
        public bool CancelIngestTask(string taskId)
        {
            return ThreadPoolManager.Instance.CancelTask(taskId);
        }

        /// <summary>
        /// 获取入库任务状态
        /// </summary>
        public List<TaskInfo> GetIngestTaskStatuses()
        {
            return ThreadPoolManager.Instance.GetTaskStatuses()
                .Where(t => t.Type == "Write")
                .ToList();
        }

        #region 工具方法

        /// <summary>
        /// 文本分块：按 chunk_size 切割，相邻块有 chunk_overlap 重叠
        /// </summary>
        /// <summary>
        /// 智能文本分块：优先按段落边界切，超长段落降级按句子切，超长句子兜底硬切
        /// 保持语义完整性，不会在词中间断开
        /// 
        /// 分块优先级：
        ///   段落(\n\n / \n) -> 句子(。？！.?!) -> 硬切（兜底）
        /// 
        /// 重叠策略：取前一块尾部 chunkOverlap 个字符拼到下一块开头，保证上下文连贯
        /// </summary>
        public static List<string> ChunkText(string text, int chunkSize, int chunkOverlap)
        {
            if (string.IsNullOrEmpty(text))
                return new List<string>();

            // Step 1: 按段落拆分
            var paragraphs = SplitParagraphs(text);

            // Step 2: 合并小段落 / 拆分大段落
            var rawChunks = new List<string>();
            var currentBuffer = new StringBuilder();

            foreach (var para in paragraphs)
            {
                string trimmed = para.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                if (trimmed.Length > chunkSize)
                {
                    // 当前缓冲区先结算
                    if (currentBuffer.Length > 0)
                    {
                        rawChunks.Add(currentBuffer.ToString().Trim());
                        currentBuffer.Clear();
                    }

                    // 超大段落：降级按句子拆分
                    var sentenceChunks = SplitBySentences(trimmed, chunkSize);
                    rawChunks.AddRange(sentenceChunks);
                }
                else if (currentBuffer.Length + trimmed.Length + 2 > chunkSize)
                {
                    // 合并后会超限 -> 先结算当前缓冲区
                    if (currentBuffer.Length > 0)
                    {
                        rawChunks.Add(currentBuffer.ToString().Trim());
                        currentBuffer.Clear();
                    }
                    currentBuffer.Append(trimmed);
                }
                else
                {
                    // 合并到当前缓冲区
                    if (currentBuffer.Length > 0)
                        currentBuffer.Append("\n\n");
                    currentBuffer.Append(trimmed);
                }
            }

            // 最后剩余的缓冲区结算
            if (currentBuffer.Length > 0)
                rawChunks.Add(currentBuffer.ToString().Trim());

            // Step 3: 添加重叠上下文
            if (chunkOverlap <= 0 || rawChunks.Count <= 1)
                return rawChunks;

            var finalChunks = new List<string>();
            string prevTail = "";

            for (int i = 0; i < rawChunks.Count; i++)
            {
                string chunk = rawChunks[i];

                if (i > 0 && !string.IsNullOrEmpty(prevTail))
                {
                    // 取前一块尾部 overlap 字符作为上下文前缀
                    chunk = prevTail + "\n" + chunk;

                    // 加上前缀后如果超限，截断前缀（保留语义优先）
                    if (chunk.Length > chunkSize)
                    {
                        int overflow = chunk.Length - chunkSize;
                        string prefix = prevTail;
                        if (prefix.Length > overflow)
                        {
                            prefix = prefix.Substring(overflow);
                            chunk = prefix + "\n" + rawChunks[i];
                        }
                        else
                        {
                            chunk = rawChunks[i]; // 前缀太短没意义，放弃
                        }
                    }
                }

                finalChunks.Add(chunk.Trim());

                // 记录当前块尾部，供下一块使用
                if (chunk.Length > chunkOverlap)
                    prevTail = chunk.Substring(chunk.Length - chunkOverlap);
                else
                    prevTail = chunk;
            }

            return finalChunks;
        }

        /// <summary>
        /// 按段落拆分：优先双换行，回退单换行
        /// </summary>
        private static List<string> SplitParagraphs(string text)
        {
            // 统一换行符
            text = text.Replace("\r\n", "\n").Replace("\r", "\n");

            // 优先按双换行（段落分隔）
            if (text.Contains("\n\n"))
            {
                return text.Split(new[] { "\n\n" }, StringSplitOptions.None)
                           .Where(p => !string.IsNullOrWhiteSpace(p))
                           .ToList();
            }

            // 回退：按单换行
            return text.Split('\n')
                       .Where(p => !string.IsNullOrWhiteSpace(p))
                       .ToList();
        }

        /// <summary>
        /// 按句子拆分超长段落
        /// 支持中文句号、问号、感叹号和英文标点
        /// 如果单句也超过 chunkSize，兜底硬切
        /// </summary>
        private static List<string> SplitBySentences(string paragraph, int chunkSize)
        {
            // 中英文句子分隔符
            char[] sentenceDelimiters = new[] { '\u3002', '\uff1f', '\uff01', '.', '?', '!' };

            var sentences = new List<string>();
            int start = 0;

            for (int i = 0; i < paragraph.Length; i++)
            {
                if (sentenceDelimiters.Contains(paragraph[i]))
                {
                    // 包含标点本身
                    string sentence = paragraph.Substring(start, i - start + 1).Trim();
                    if (!string.IsNullOrEmpty(sentence))
                        sentences.Add(sentence);
                    start = i + 1;
                }
            }

            // 最后一段（可能没有标点结尾）
            if (start < paragraph.Length)
            {
                string tail = paragraph.Substring(start).Trim();
                if (!string.IsNullOrEmpty(tail))
                    sentences.Add(tail);
            }

            // 如果按句子切完后没有结果（纯无标点文本），直接兜底硬切
            if (sentences.Count == 0)
                return HardSplit(paragraph, chunkSize);

            // 合并小句子 + 硬切超大句子
            var result = new List<string>();
            var buffer = new StringBuilder();

            foreach (var sentence in sentences)
            {
                if (sentence.Length > chunkSize)
                {
                    // 先结算缓冲区
                    if (buffer.Length > 0)
                    {
                        result.Add(buffer.ToString().Trim());
                        buffer.Clear();
                    }
                    // 单句超限 -> 硬切
                    result.AddRange(HardSplit(sentence, chunkSize));
                }
                else if (buffer.Length + sentence.Length > chunkSize)
                {
                    result.Add(buffer.ToString().Trim());
                    buffer.Clear();
                    buffer.Append(sentence);
                }
                else
                {
                    buffer.Append(sentence);
                }
            }

            if (buffer.Length > 0)
                result.Add(buffer.ToString().Trim());

            return result;
        }

        /// <summary>
        /// 兜底硬切：按 chunkSize 强制切割（最后手段）
        /// 尽量在空格/标点处断开，避免切断词语
        /// </summary>
        private static List<string> HardSplit(string text, int chunkSize)
        {
            var chunks = new List<string>();
            int pos = 0;

            while (pos < text.Length)
            {
                int end = Math.Min(pos + chunkSize, text.Length);

                // 如果没到末尾，尝试在边界处断开
                if (end < text.Length)
                {
                    // 向前搜索最近的自然断点（空格、标点、换行）
                    int breakAt = -1;
                    for (int i = end; i >= pos + chunkSize / 2; i--)
                    {
                        char c = text[i];
                        if (c == ' ' || c == '\t' || c == '\n' ||
                            c == '\uff0c' || c == ',' || c == '\uff1b' || c == ';' ||
                            c == '\uff1a' || c == ':')
                        {
                            breakAt = i + 1;
                            break;
                        }
                    }
                    if (breakAt > pos)
                        end = breakAt;
                }

                string chunk = text.Substring(pos, end - pos).Trim();
                if (!string.IsNullOrEmpty(chunk))
                    chunks.Add(chunk);

                pos = end;
            }

            return chunks;
        }

        /// <summary>
        /// 获取数据库状态概览
        /// </summary>
        public DatabaseStatus GetStatus()
        {
            var master = ShardManager.Instance.GetMasterIndex();
            var ragRoot = ShardManager.Instance.GetRagRootPath();

            long diskUsage = 0;
            if (Directory.Exists(ragRoot))
            {
                foreach (var file in Directory.GetFiles(ragRoot, "*", SearchOption.AllDirectories))
                {
                    try { diskUsage += new FileInfo(file).Length; } catch { }
                }
            }

            return new DatabaseStatus
            {
                RagPath = ragRoot,
                TotalShards = master.TotalShards,
                TotalEntries = master.TotalEntries,
                DiskUsageBytes = diskUsage,
                Shards = master.Shards.Select(s => new ShardStatusInfo
                {
                    Id = s.Id,
                    EntryCount = s.EntryCount,
                    IsReadOnly = s.IsReadOnly,
                    CreatedAt = s.CreatedAt,
                    UpdatedAt = s.UpdatedAt
                }).ToList()
            };
        }

        private async Task ProgressAsync(WsClientContext? client, string action, string message)
        {
            Console.WriteLine($"[{action}] {message}");
            if (client != null)
                await client.SendProgressAsync(action, message);
        }

        #endregion
    }

    #region 内部辅助类

    internal class ChunkWithIndex
    {
        public string Text { get; set; } = "";
        public int Index { get; set; }
        public int TotalChunks { get; set; }
    }

    #endregion

    #region 结果模型

    public class IngestResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public int Inserted { get; set; }
        public int Skipped { get; set; }
        public int TotalChunks { get; set; }
        public string Source { get; set; } = "";
        public List<IngestedEntry> Entries { get; set; } = new();
    }

    public class IngestedEntry
    {
        public string Id { get; set; } = "";
        public string Shard { get; set; } = "";
        public int VectorDimension { get; set; }
        public int TextLength { get; set; }
        public string Hash { get; set; } = "";
        public int ChunkIndex { get; set; }
        public int TotalChunks { get; set; }
    }

    public class DatabaseStatus
    {
        public string RagPath { get; set; } = "";
        public int TotalShards { get; set; }
        public int TotalEntries { get; set; }
        public long DiskUsageBytes { get; set; }
        public List<ShardStatusInfo> Shards { get; set; } = new();
    }

    public class ShardStatusInfo
    {
        public string Id { get; set; } = "";
        public int EntryCount { get; set; }
        public bool IsReadOnly { get; set; }
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
    }

    #endregion
}
