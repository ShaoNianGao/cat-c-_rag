#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Shard;

namespace rag库
{
    /// <summary>
    /// 并发写入 + 备份测试工具
    /// 用于验证分片写入队列和快照备份是否能解决文件锁定问题
    /// </summary>
    internal static class ConcurrencyTest
    {
        public static async Task RunAsync(bool legacyBackup = false, bool noBackup = false)
        {
            await RunBasicAsync(legacyBackup, noBackup);
        }

        /// <summary>
        /// 基础并发测试：空分片 + 并发写入 + 备份
        /// </summary>
        public static async Task RunBasicAsync(bool legacyBackup = false, bool noBackup = false)
        {
            var testDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_rag_concurrency");
            try
            {
                if (Directory.Exists(testDir))
                    Directory.Delete(testDir, true);
                Directory.CreateDirectory(testDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Test] 清理测试目录失败: {ex.Message}");
                return;
            }

            Console.WriteLine($"[Test] 测试目录: {testDir}");
            if (noBackup)
                Console.WriteLine("[Test] 备份模式: 不运行备份（仅测试并发写入）");
            else
                Console.WriteLine($"[Test] 备份模式: {(legacyBackup ? "旧方式直接压缩（模拟问题）" : "快照复制（修复后）")}");

            var manager = new ShardManager(testDir);
            manager.Initialize();
            string shardId = manager.GetOrCreateActiveShard().Id;

            // 预检：单线程写入一次，确认基本写入功能正常
            Console.WriteLine("[Test] 预检：单线程写入 1 条...");
            try
            {
                var precheckItems = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>
                {
                    (new float[384], "precheck", "test", "precheck", new List<string> { "test" }, 0, 1)
                };
                var ids = await manager.AddEntriesExAsync(shardId, precheckItems);
                Console.WriteLine($"[Test] 预检成功: {ids.Count} 条，id={ids.FirstOrDefault()}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Test] 预检失败: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
                return;
            }

            int writeTasks = 5;
            int writesPerTask = 10;
            int itemsPerWrite = 2;
            int backupRounds = 10;

            long successCount = 0;
            long failCount = 0;
            long backupCount = 0;
            long backupFailCount = 0;
            var lockObj = new object();

            var stopwatch = Stopwatch.StartNew();
            var cts = new CancellationTokenSource();

            // 写入任务
            var writeTaskList = new List<Task>();
            for (int t = 0; t < writeTasks; t++)
            {
                int taskId = t;
                writeTaskList.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < writesPerTask; i++)
                    {
                        var items = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>();
                        for (int j = 0; j < itemsPerWrite; j++)
                        {
                            var vector = new float[384];
                            for (int k = 0; k < vector.Length; k++) vector[k] = Random.Shared.NextSingle();
                            items.Add((vector, $"task{taskId}_write{i}_item{j}", "test", "concurrency-test", new List<string> { "test" }, j, itemsPerWrite));
                        }

                        try
                        {
                            await manager.AddEntriesExAsync(shardId, items);
                            Interlocked.Increment(ref successCount);
                            Console.WriteLine($"[Test] 写入成功: task {taskId}, round {i + 1}/{writesPerTask}");
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failCount);
                            Console.WriteLine($"[Test] 写入失败: task {taskId}, round {i + 1}/{writesPerTask} - {ex.Message}");
                        }

                        await Task.Delay(Random.Shared.Next(50, 200));
                    }
                }, cts.Token));
            }

            // 备份模拟任务
            Task backupTask;
            if (noBackup)
            {
                backupTask = Task.CompletedTask;
            }
            else
            {
                backupTask = Task.Run(async () =>
                {
                    for (int i = 0; i < backupRounds; i++)
                    {
                        try
                        {
                            if (legacyBackup)
                                await LegacyCompressAsync(testDir);
                            else
                                await SnapshotCompressAsync(testDir);

                            Interlocked.Increment(ref backupCount);
                            Console.WriteLine($"[Test] 备份完成: round {i + 1}/{backupRounds}");
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref backupFailCount);
                            Console.WriteLine($"[Test] 备份失败: round {i + 1}/{backupRounds} - {ex.Message}");
                        }

                        await Task.Delay(Random.Shared.Next(100, 500));
                    }
                }, cts.Token);
            }

            await Task.WhenAll(writeTaskList);
            await backupTask;

            stopwatch.Stop();

            Console.WriteLine("\n========== 并发写入测试结果 ==========");
            Console.WriteLine($"总写入任务数: {writeTasks * writesPerTask}");
            Console.WriteLine($"成功: {successCount}");
            Console.WriteLine($"失败: {failCount}");
            Console.WriteLine($"备份次数: {backupCount}");
            Console.WriteLine($"备份失败: {backupFailCount}");
            Console.WriteLine($"总耗时: {stopwatch.Elapsed.TotalSeconds:F2}s");
            Console.WriteLine($"成功率: {(successCount * 100.0 / (writeTasks * writesPerTask)):F2}%");
            Console.WriteLine("=====================================\n");

            if (failCount == 0)
                Console.WriteLine("[Test] ✅ 全部写入成功，文件锁定问题已解决喵~ (=^･ω･^=)");
            else
                Console.WriteLine("[Test] ❌ 仍有写入失败，文件锁定问题未完全解决 QAQ");

            // 清理测试目录
            try
            {
                Directory.Delete(testDir, true);
            }
            catch { }
        }

        /// <summary>
        /// 旧方式备份：直接压缩原始文件（会长时间占用文件）
        /// </summary>
        private static async Task LegacyCompressAsync(string sourceDir)
        {
            await Task.Yield();
            var tempZip = Path.Combine(Path.GetTempPath(), $"test_legacy_backup_{Guid.NewGuid():N}.zip");
            try
            {
                using var zipStream = new FileStream(tempZip, FileMode.Create);
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
                foreach (var dir in Directory.GetDirectories(sourceDir))
                {
                    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        var entryName = file.Substring(sourceDir.Length).TrimStart(Path.DirectorySeparatorChar);
                        archive.CreateEntryFromFile(file, entryName);
                    }
                }
            }
            finally
            {
                try { File.Delete(tempZip); } catch { }
            }
        }

        /// <summary>
        /// 新方式备份：先复制快照再压缩（修复后的方式）
        /// </summary>
        private static async Task SnapshotCompressAsync(string sourceDir)
        {
            await Task.Yield();
            var snapshotDir = Path.Combine(Path.GetTempPath(), $"test_snapshot_backup_{Guid.NewGuid():N}");
            var tempZip = Path.Combine(Path.GetTempPath(), $"test_snapshot_backup_{Guid.NewGuid():N}.zip");
            try
            {
                Directory.CreateDirectory(snapshotDir);

                // 复制文件到快照目录（使用 FileShare.ReadWrite 允许并发写入）
                foreach (var dir in Directory.GetDirectories(sourceDir))
                {
                    var destDir = Path.Combine(snapshotDir, Path.GetFileName(dir));
                    CopyDirectoryShared(dir, destDir);
                }

                // 从快照创建 ZIP
                using var zipStream = new FileStream(tempZip, FileMode.Create);
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
                foreach (var dir in Directory.GetDirectories(snapshotDir))
                {
                    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        var entryName = file.Substring(snapshotDir.Length).TrimStart(Path.DirectorySeparatorChar);
                        archive.CreateEntryFromFile(file, entryName);
                    }
                }
            }
            finally
            {
                try { Directory.Delete(snapshotDir, true); } catch { }
                try { File.Delete(tempZip); } catch { }
            }
        }

        private static void CopyDirectoryShared(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var destPath = Path.Combine(destDir, Path.GetFileName(file));
                using var sourceStream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var destStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                sourceStream.CopyTo(destStream);
            }
            foreach (var subDir in Directory.GetDirectories(sourceDir))
            {
                var destSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
                CopyDirectoryShared(subDir, destSubDir);
            }
        }

        /// <summary>
        /// 真实场景并发测试：预填充分片 + 并发写入 + 并发读取（触发 VectorCache）+ 快照备份
        /// 更接近用户实际遇到的 82MB 分片 + 查询 + 入库 + 备份并发场景
        /// </summary>
        public static async Task RunRealisticAsync()
        {
            var testDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_rag_concurrency_realistic");
            try
            {
                if (Directory.Exists(testDir))
                    Directory.Delete(testDir, true);
                Directory.CreateDirectory(testDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RealisticTest] 清理测试目录失败: {ex.Message}");
                return;
            }

            Console.WriteLine($"[RealisticTest] 测试目录: {testDir}");
            Console.WriteLine("[RealisticTest] 模式: 预填充 + 并发读写 + 快照备份");

            var manager = new ShardManager(testDir);
            manager.Initialize();
            string shardId = manager.GetOrCreateActiveShard().Id;

            // 预填充：模拟一个已有大量数据的分片
            int preloadCount = 2000;
            int vectorDim = 384;
            Console.WriteLine($"[RealisticTest] 预填充 {preloadCount} 条记录...");
            var preloadItems = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>();
            for (int i = 0; i < preloadCount; i++)
            {
                var vector = new float[vectorDim];
                for (int k = 0; k < vectorDim; k++) vector[k] = Random.Shared.NextSingle();
                var text = $"预填充文档 {i}: " + string.Join(" ", Enumerable.Range(0, 50).Select(_ => $"word{Random.Shared.Next(10000)}"));
                preloadItems.Add((vector, text, "preload", "test", new List<string> { "preload" }, 0, 1));
            }

            try
            {
                var preloadIds = await manager.AddEntriesExAsync(shardId, preloadItems);
                Console.WriteLine($"[RealisticTest] 预填充完成: {preloadIds.Count} 条");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[RealisticTest] 预填充失败: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            // 先让 VectorCache 加载一次，模拟服务启动后的首次查询
            Console.WriteLine("[RealisticTest] 预加载 VectorCache...");
            _ = manager.GetShardCandidates(shardId);

            int writeTasks = 5;
            int writesPerTask = 10;
            int itemsPerWrite = 2;
            int readTasks = 3;
            int readsPerTask = 20;
            int backupRounds = 10;

            long successCount = 0;
            long failCount = 0;
            long readSuccess = 0;
            long readFail = 0;
            long backupCount = 0;
            long backupFailCount = 0;

            var stopwatch = Stopwatch.StartNew();
            var cts = new CancellationTokenSource();

            // 写入任务
            var writeTaskList = new List<Task>();
            for (int t = 0; t < writeTasks; t++)
            {
                int taskId = t;
                writeTaskList.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < writesPerTask; i++)
                    {
                        var items = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>();
                        for (int j = 0; j < itemsPerWrite; j++)
                        {
                            var vector = new float[vectorDim];
                            for (int k = 0; k < vectorDim; k++) vector[k] = Random.Shared.NextSingle();
                            items.Add((vector, $"task{taskId}_write{i}_item{j} " + string.Join(" ", Enumerable.Range(0, 20).Select(_ => $"w{Random.Shared.Next(10000)}")), "test", "concurrency-test", new List<string> { "test" }, j, itemsPerWrite));
                        }

                        try
                        {
                            await manager.AddEntriesExAsync(shardId, items);
                            Interlocked.Increment(ref successCount);
                            Console.WriteLine($"[RealisticTest] 写入成功: task {taskId}, round {i + 1}/{writesPerTask}");
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failCount);
                            Console.WriteLine($"[RealisticTest] 写入失败: task {taskId}, round {i + 1}/{writesPerTask} - {ex.Message}");
                        }

                        await Task.Delay(Random.Shared.Next(50, 200));
                    }
                }, cts.Token));
            }

            // 读取任务：反复触发 VectorCache 加载/重载（模拟查询）
            var readTaskList = new List<Task>();
            for (int t = 0; t < readTasks; t++)
            {
                int taskId = t;
                readTaskList.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < readsPerTask; i++)
                    {
                        try
                        {
                            // 每次读取后让缓存失效，模拟真实查询后下一次写入使缓存失效再重新加载的循环
                            var candidates = manager.GetShardCandidates(shardId);
                            Interlocked.Increment(ref readSuccess);
                            Console.WriteLine($"[RealisticTest] 读取成功: task {taskId}, round {i + 1}/{readsPerTask}, count={candidates.Count}");

                            // 偶尔让缓存失效，触发重载
                            if (Random.Shared.NextDouble() < 0.3)
                            {
                                VectorMemoryCache.Invalidate(shardId);
                            }
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref readFail);
                            Console.WriteLine($"[RealisticTest] 读取失败: task {taskId}, round {i + 1}/{readsPerTask} - {ex.Message}");
                        }

                        await Task.Delay(Random.Shared.Next(50, 300));
                    }
                }, cts.Token));
            }

            // 快照备份任务
            Task backupTask = Task.Run(async () =>
            {
                for (int i = 0; i < backupRounds; i++)
                {
                    try
                    {
                        await SnapshotCompressAsync(testDir);
                        Interlocked.Increment(ref backupCount);
                        Console.WriteLine($"[RealisticTest] 备份完成: round {i + 1}/{backupRounds}");
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref backupFailCount);
                        Console.WriteLine($"[RealisticTest] 备份失败: round {i + 1}/{backupRounds} - {ex.Message}");
                    }

                    await Task.Delay(Random.Shared.Next(100, 500));
                }
            }, cts.Token);

            await Task.WhenAll(writeTaskList);
            await Task.WhenAll(readTaskList);
            await backupTask;

            stopwatch.Stop();

            Console.WriteLine("\n========== 真实场景并发测试结果 ==========");
            Console.WriteLine($"总写入任务数: {writeTasks * writesPerTask}");
            Console.WriteLine($"写入成功: {successCount}");
            Console.WriteLine($"写入失败: {failCount}");
            Console.WriteLine($"总读取任务数: {readTasks * readsPerTask}");
            Console.WriteLine($"读取成功: {readSuccess}");
            Console.WriteLine($"读取失败: {readFail}");
            Console.WriteLine($"备份次数: {backupCount}");
            Console.WriteLine($"备份失败: {backupFailCount}");
            Console.WriteLine($"总耗时: {stopwatch.Elapsed.TotalSeconds:F2}s");
            Console.WriteLine($"写入成功率: {(successCount * 100.0 / (writeTasks * writesPerTask)):F2}%");
            Console.WriteLine("==========================================\n");

            if (failCount == 0)
                Console.WriteLine("[RealisticTest] ✅ 全部写入成功，文件锁定问题已解决喵~ (=^･ω･^=)");
            else
                Console.WriteLine("[RealisticTest] ❌ 仍有写入失败，文件锁定问题未完全解决 QAQ");

            // 清理测试目录
            try
            {
                Directory.Delete(testDir, true);
            }
            catch { }
        }

        /// <summary>
        /// 双管理器并发测试：两个 ShardManager 实例指向同一目录，模拟
        /// ShardManager.Instance 与 KnowledgeBaseManager.GetShardManager("default")
        /// 同时写入默认知识库的真实场景。
        /// </summary>
        public static async Task RunDualManagerAsync()
        {
            var testDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_rag_concurrency_dual");
            try
            {
                if (Directory.Exists(testDir))
                    Directory.Delete(testDir, true);
                Directory.CreateDirectory(testDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DualManagerTest] 清理测试目录失败: {ex.Message}");
                return;
            }

            Console.WriteLine($"[DualManagerTest] 测试目录: {testDir}");
            Console.WriteLine("[DualManagerTest] 模式: 两个 ShardManager 实例并发写入同一目录 + 快照备份");

            // managerA 模拟 ShardManager.Instance，managerB 模拟 KBManager 创建的实例
            var managerA = new ShardManager(testDir);
            managerA.Initialize();
            var managerB = new ShardManager(testDir);
            managerB.Initialize();

            string shardId = managerA.GetOrCreateActiveShard().Id;
            int vectorDim = 384;

            // 预填充少量数据
            Console.WriteLine("[DualManagerTest] 预填充 100 条记录...");
            var preloadItems = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>();
            for (int i = 0; i < 100; i++)
            {
                var vector = new float[vectorDim];
                for (int k = 0; k < vectorDim; k++) vector[k] = Random.Shared.NextSingle();
                preloadItems.Add((vector, $"preload doc {i} content here", "preload", "test", new List<string> { "preload" }, 0, 1));
            }
            var preloadIds = await managerA.AddEntriesExAsync(shardId, preloadItems);
            Console.WriteLine($"[DualManagerTest] 预填充完成: {preloadIds.Count} 条");

            int tasksPerManager = 5;
            int writesPerTask = 10;
            int itemsPerWrite = 2;
            int backupRounds = 10;

            long successCount = 0;
            long failCount = 0;
            long backupCount = 0;
            long backupFailCount = 0;

            var stopwatch = Stopwatch.StartNew();
            var cts = new CancellationTokenSource();

            var allTasks = new List<Task>();

            // managerA 写入任务
            for (int t = 0; t < tasksPerManager; t++)
            {
                int taskId = t;
                allTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < writesPerTask; i++)
                    {
                        var items = CreateWriteItems(taskId, i, itemsPerWrite, vectorDim, "A");
                        try
                        {
                            await managerA.AddEntriesExAsync(shardId, items);
                            Interlocked.Increment(ref successCount);
                            Console.WriteLine($"[DualManagerTest] A 写入成功: task {taskId}, round {i + 1}/{writesPerTask}");
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failCount);
                            Console.WriteLine($"[DualManagerTest] A 写入失败: task {taskId}, round {i + 1}/{writesPerTask} - {ex.Message}");
                        }
                        await Task.Delay(Random.Shared.Next(50, 200));
                    }
                }, cts.Token));
            }

            // managerB 写入任务
            for (int t = 0; t < tasksPerManager; t++)
            {
                int taskId = t;
                allTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < writesPerTask; i++)
                    {
                        var items = CreateWriteItems(taskId, i, itemsPerWrite, vectorDim, "B");
                        try
                        {
                            await managerB.AddEntriesExAsync(shardId, items);
                            Interlocked.Increment(ref successCount);
                            Console.WriteLine($"[DualManagerTest] B 写入成功: task {taskId}, round {i + 1}/{writesPerTask}");
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failCount);
                            Console.WriteLine($"[DualManagerTest] B 写入失败: task {taskId}, round {i + 1}/{writesPerTask} - {ex.Message}");
                        }
                        await Task.Delay(Random.Shared.Next(50, 200));
                    }
                }, cts.Token));
            }

            // 快照备份任务
            allTasks.Add(Task.Run(async () =>
            {
                for (int i = 0; i < backupRounds; i++)
                {
                    try
                    {
                        await SnapshotCompressAsync(testDir);
                        Interlocked.Increment(ref backupCount);
                        Console.WriteLine($"[DualManagerTest] 备份完成: round {i + 1}/{backupRounds}");
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref backupFailCount);
                        Console.WriteLine($"[DualManagerTest] 备份失败: round {i + 1}/{backupRounds} - {ex.Message}");
                    }
                    await Task.Delay(Random.Shared.Next(100, 500));
                }
            }, cts.Token));

            await Task.WhenAll(allTasks);
            stopwatch.Stop();

            Console.WriteLine("\n========== 双管理器并发测试结果 ==========");
            Console.WriteLine($"总写入任务数: {tasksPerManager * 2 * writesPerTask}");
            Console.WriteLine($"写入成功: {successCount}");
            Console.WriteLine($"写入失败: {failCount}");
            Console.WriteLine($"备份次数: {backupCount}");
            Console.WriteLine($"备份失败: {backupFailCount}");
            Console.WriteLine($"总耗时: {stopwatch.Elapsed.TotalSeconds:F2}s");
            Console.WriteLine($"写入成功率: {(successCount * 100.0 / (tasksPerManager * 2 * writesPerTask)):F2}%");
            Console.WriteLine("==========================================\n");

            if (failCount == 0)
                Console.WriteLine("[DualManagerTest] ✅ 全部写入成功，文件锁定问题已解决喵~ (=^･ω･^=)");
            else
                Console.WriteLine("[DualManagerTest] ❌ 仍有写入失败，文件锁定问题未完全解决 QAQ");

            try
            {
                Directory.Delete(testDir, true);
            }
            catch { }
        }

        private static List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)> CreateWriteItems(int taskId, int round, int count, int dim, string managerTag)
        {
            var items = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>();
            for (int j = 0; j < count; j++)
            {
                var vector = new float[dim];
                for (int k = 0; k < dim; k++) vector[k] = Random.Shared.NextSingle();
                items.Add((vector, $"mgr{managerTag}_task{taskId}_round{round}_item{j} content", "test", "concurrency-test", new List<string> { "test" }, j, count));
            }
            return items;
        }

        /// <summary>
        /// 模拟真实日志场景：大分片 + 并发 ingest + 本地快照备份
        /// 用于复现 "The process cannot access the file because it is being used by another process"
        /// </summary>
        public static async Task RunIngestBackupAsync()
        {
            var testDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test_rag_ingest_backup");
            try
            {
                if (Directory.Exists(testDir))
                    Directory.Delete(testDir, true);
                Directory.CreateDirectory(testDir);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[IngestBackupTest] 清理测试目录失败: {ex.Message}");
                return;
            }

            Console.WriteLine($"[IngestBackupTest] 测试目录: {testDir}");
            Console.WriteLine("[IngestBackupTest] 模式: 大分片 + 并发 ingest + 快照备份");

            // 模拟 ShardManager.Instance 与 KnowledgeBaseManager.GetShardManager("default") 两个实例写入同一目录
            var managerA = new ShardManager(testDir);
            managerA.Initialize();
            var managerB = new ShardManager(testDir);
            managerB.Initialize();

            string shardId = managerA.GetOrCreateActiveShard().Id;
            int vectorDim = 384;

            // 预填充大分片，模拟用户已有的 80MB+ 分片
            int preloadCount = 8000;
            Console.WriteLine($"[IngestBackupTest] 预填充 {preloadCount} 条记录，模拟大分片...");
            var preloadItems = new List<(float[] vector, string text, string? category, string? source, List<string>? tags, int chunkIndex, int totalChunks)>();
            for (int i = 0; i < preloadCount; i++)
            {
                var vector = new float[vectorDim];
                for (int k = 0; k < vectorDim; k++) vector[k] = Random.Shared.NextSingle();
                var text = $"预填充文档 {i}: " + string.Join(" ", Enumerable.Range(0, 80).Select(_ => $"word{Random.Shared.Next(100000)}"));
                preloadItems.Add((vector, text, "preload", "test", new List<string> { "preload" }, 0, 1));
            }

            try
            {
                var preloadIds = await managerA.AddEntriesExAsync(shardId, preloadItems);
                Console.WriteLine($"[IngestBackupTest] 预填充完成: {preloadIds.Count} 条");

                var dataBinPath = Path.Combine(testDir, shardId, "data.bin");
                var data2BinPath = Path.Combine(testDir, shardId, "data2.bin");
                long dataBinSize = File.Exists(dataBinPath) ? new FileInfo(dataBinPath).Length : 0;
                long data2BinSize = File.Exists(data2BinPath) ? new FileInfo(data2BinPath).Length : 0;
                Console.WriteLine($"[IngestBackupTest] 分片大小: data.bin={dataBinSize / 1024.0 / 1024.0:F2}MB, data2.bin={data2BinSize / 1024.0 / 1024.0:F2}MB");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[IngestBackupTest] 预填充失败: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            // 预加载 VectorCache，模拟服务启动后的首次查询
            Console.WriteLine("[IngestBackupTest] 预加载 VectorCache...");
            _ = managerA.GetShardCandidates(shardId);

            int tasksPerManager = 4;
            int writesPerTask = 15;
            int itemsPerWrite = 2;
            int readTasks = 2;
            int readsPerTask = 30;
            int backupRounds = 12;

            long successCount = 0;
            long failCount = 0;
            long readSuccess = 0;
            long readFail = 0;
            long backupCount = 0;
            long backupFailCount = 0;

            var stopwatch = Stopwatch.StartNew();
            var cts = new CancellationTokenSource();
            var allTasks = new List<Task>();

            // managerA 写入任务
            for (int t = 0; t < tasksPerManager; t++)
            {
                int taskId = t;
                allTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < writesPerTask; i++)
                    {
                        var items = CreateWriteItems(taskId, i, itemsPerWrite, vectorDim, "A");
                        try
                        {
                            await managerA.AddEntriesExAsync(shardId, items);
                            Interlocked.Increment(ref successCount);
                            Console.WriteLine($"[IngestBackupTest] A 写入成功: task {taskId}, round {i + 1}/{writesPerTask}");
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failCount);
                            Console.WriteLine($"[IngestBackupTest] A 写入失败: task {taskId}, round {i + 1}/{writesPerTask} - {ex.Message}");
                        }
                        await Task.Delay(Random.Shared.Next(50, 200));
                    }
                }, cts.Token));
            }

            // managerB 写入任务
            for (int t = 0; t < tasksPerManager; t++)
            {
                int taskId = t;
                allTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < writesPerTask; i++)
                    {
                        var items = CreateWriteItems(taskId, i, itemsPerWrite, vectorDim, "B");
                        try
                        {
                            await managerB.AddEntriesExAsync(shardId, items);
                            Interlocked.Increment(ref successCount);
                            Console.WriteLine($"[IngestBackupTest] B 写入成功: task {taskId}, round {i + 1}/{writesPerTask}");
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failCount);
                            Console.WriteLine($"[IngestBackupTest] B 写入失败: task {taskId}, round {i + 1}/{writesPerTask} - {ex.Message}");
                        }
                        await Task.Delay(Random.Shared.Next(50, 200));
                    }
                }, cts.Token));
            }

            // 读取任务：反复触发 VectorCache
            for (int t = 0; t < readTasks; t++)
            {
                int taskId = t;
                allTasks.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < readsPerTask; i++)
                    {
                        try
                        {
                            var candidates = managerA.GetShardCandidates(shardId);
                            Interlocked.Increment(ref readSuccess);
                            Console.WriteLine($"[IngestBackupTest] 读取成功: task {taskId}, round {i + 1}/{readsPerTask}, count={candidates.Count}");
                            if (Random.Shared.NextDouble() < 0.3)
                            {
                                VectorMemoryCache.Invalidate(shardId);
                            }
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref readFail);
                            Console.WriteLine($"[IngestBackupTest] 读取失败: task {taskId}, round {i + 1}/{readsPerTask} - {ex.Message}");
                        }
                        await Task.Delay(Random.Shared.Next(100, 400));
                    }
                }, cts.Token));
            }

            // 本地快照备份任务
            allTasks.Add(Task.Run(async () =>
            {
                for (int i = 0; i < backupRounds; i++)
                {
                    try
                    {
                        await SnapshotCompressAsync(testDir);
                        Interlocked.Increment(ref backupCount);
                        Console.WriteLine($"[IngestBackupTest] 备份完成: round {i + 1}/{backupRounds}");
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref backupFailCount);
                        Console.WriteLine($"[IngestBackupTest] 备份失败: round {i + 1}/{backupRounds} - {ex.Message}");
                    }
                    await Task.Delay(Random.Shared.Next(200, 800));
                }
            }, cts.Token));

            await Task.WhenAll(allTasks);
            stopwatch.Stop();

            Console.WriteLine("\n========== 大分片 ingest + 备份测试结果 ==========");
            Console.WriteLine($"总写入任务数: {tasksPerManager * 2 * writesPerTask}");
            Console.WriteLine($"写入成功: {successCount}");
            Console.WriteLine($"写入失败: {failCount}");
            Console.WriteLine($"总读取任务数: {readTasks * readsPerTask}");
            Console.WriteLine($"读取成功: {readSuccess}");
            Console.WriteLine($"读取失败: {readFail}");
            Console.WriteLine($"备份次数: {backupCount}");
            Console.WriteLine($"备份失败: {backupFailCount}");
            Console.WriteLine($"总耗时: {stopwatch.Elapsed.TotalSeconds:F2}s");
            Console.WriteLine($"写入成功率: {(successCount * 100.0 / (tasksPerManager * 2 * writesPerTask)):F2}%");
            Console.WriteLine("==================================================\n");

            if (failCount == 0)
                Console.WriteLine("[IngestBackupTest] ✅ 全部写入成功，文件锁定问题已解决喵~ (=^･ω･^=)");
            else
                Console.WriteLine("[IngestBackupTest] ❌ 仍有写入失败，文件锁定问题未完全解决 QAQ");

            try
            {
                Directory.Delete(testDir, true);
            }
            catch { }
        }
    }
}
