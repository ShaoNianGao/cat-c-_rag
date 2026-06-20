#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;

namespace RagSystem.Threading
{
    /// <summary>
    /// 线程管理器 —— 动态分配线程 + 读写分离 + 自动回收
    /// 
    /// 核心功能：
    /// 1. 根据 CPU 核心数、内存、当前负载动态计算最大并发数
    /// 2. 入库任务排队 + 并发执行 + 进度回调
    /// 3. 读取（召回）与写入（入库）分离锁，互不阻塞
    /// 4. 任务完成/取消/超时后自动注销线程
    /// </summary>
    public class ThreadPoolManager
    {
        private static readonly Lazy<ThreadPoolManager> _instance =
            new Lazy<ThreadPoolManager>(() => new ThreadPoolManager());
        public static ThreadPoolManager Instance => _instance.Value;

        // ── 并发控制 ──
        private SemaphoreSlim _writeSemaphore;   // 写操作信号量（支持重建）
        private readonly SemaphoreSlim _readSemaphore;    // 读操作信号量
        
        // ── 任务追踪 ──
        private readonly ConcurrentDictionary<string, ManagedTask> _tasks = new();
        private int _activeWriteCount = 0;
        private int _activeReadCount = 0;

        // ── 动态参数 ──
        private int _maxWriteConcurrency;
        private int _maxReadConcurrency;

        // ── 资源监控 ──
        private readonly System.Timers.Timer _monitorTimer;
        private readonly Stopwatch _uptime = Stopwatch.StartNew();

        private ThreadPoolManager()
        {
            // 初始计算并发数
            CalculateConcurrency(out _maxWriteConcurrency, out _maxReadConcurrency);

            _writeSemaphore = new SemaphoreSlim(_maxWriteConcurrency, _maxWriteConcurrency);
            _readSemaphore = new SemaphoreSlim(_maxReadConcurrency, _maxReadConcurrency);
            
            Console.WriteLine($"[ThreadPool] 初始化: 写并发={_maxWriteConcurrency}, 读并发={_maxReadConcurrency}");
            Console.WriteLine($"[ThreadPool] CPU核心: {Environment.ProcessorCount}, 平台: {RuntimeInformation.OSDescription}");

            // 定时资源监控（每10秒）
            _monitorTimer = new System.Timers.Timer(10_000);
            _monitorTimer.Elapsed += (_, _) => MonitorResources();
            _monitorTimer.AutoReset = true;
            _monitorTimer.Start();
        }

        #region 动态并发计算

        /// <summary>
        /// 根据服务器实际资源动态计算并发数
        /// </summary>
        private void CalculateConcurrency(out int writeConcurrency, out int readConcurrency)
        {
            int cpuCores = Environment.ProcessorCount;
            long totalMemoryMB = GetTotalMemoryMB();
            long availableMemoryMB = GetAvailableMemoryMB();

            // 写操作（入库）：CPU密集 + IO密集
            // Embedding API 调用主要受网络限制，可以多一些并发
            // 但写入磁盘需要串行，所以不能太多
            int envWrite = ConfigManager.GetEnvInt("RAG_WRITE_CONCURRENCY", 0);
            if (envWrite > 0)
            {
                writeConcurrency = envWrite;
            }
            else
            {
                // 公式：min(CPU核心数, 可用内存/512MB, 8) ，至少2
                writeConcurrency = Math.Max(2, Math.Min(cpuCores, (int)(availableMemoryMB / 512)));
                writeConcurrency = Math.Min(writeConcurrency, 8);
            }

            // 读操作（召回）：主要是磁盘读取 + 向量计算
            // 可以比写入更多并发，因为不修改数据
            int envRead = ConfigManager.GetEnvInt("RAG_READ_CONCURRENCY", 0);
            if (envRead > 0)
            {
                readConcurrency = envRead;
            }
            else
            {
                // 公式：min(CPU核心数 * 2, 可用内存/256MB, 16)，至少4
                readConcurrency = Math.Max(4, Math.Min(cpuCores * 2, (int)(availableMemoryMB / 256)));
                readConcurrency = Math.Min(readConcurrency, 16);
            }
        }

        /// <summary>
        /// 定时监控资源，必要时动态调整
        /// </summary>
        private void MonitorResources()
        {
            long availMB = GetAvailableMemoryMB();
            int pendingTasks = _tasks.Count(t => t.Value.Status == TaskStatus.Pending);
            int activeWrites = Interlocked.CompareExchange(ref _activeWriteCount, 0, 0);
            int activeReads = Interlocked.CompareExchange(ref _activeReadCount, 0, 0);

            // 内存低于 500MB 时，记录警告（不再动态缩减信号量，避免槽位泄露）
            if (availMB < 500)
            {
                Console.WriteLine($"[ThreadPool] ⚠️ 内存偏低({availMB}MB)，请关注资源使用");
            }

            // 清理已完成超过5分钟的任务记录
            var expired = _tasks.Where(t =>
                (t.Value.Status == TaskStatus.Completed || t.Value.Status == TaskStatus.Cancelled)
                && (DateTime.Now - t.Value.CompletedAt).TotalMinutes > 5)
                .Select(t => t.Key)
                .ToList();

            foreach (var id in expired)
                _tasks.TryRemove(id, out _);

            if (expired.Count > 0 || pendingTasks > 0)
            {
                Console.WriteLine($"[ThreadPool] 监控: 写={activeWrites}/{_maxWriteConcurrency}, " +
                    $"读={activeReads}/{_maxReadConcurrency}, 排队={pendingTasks}, " +
                    $"清理={expired.Count}, 可用内存={availMB}MB");
            }
        }

        #endregion

        #region 写操作（入库）

        /// <summary>
        /// 执行写操作（自动获取写锁 + 排队 + 完成后释放）
        /// </summary>
        public async Task<T> ExecuteWriteAsync<T>(string taskId, string description,
            Func<CancellationToken, Task<T>> action,
            Func<string, Task>? onProgress = null,
            CancellationToken externalCancel = default)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancel);

            // 超时保护（单个任务最多30分钟）
            int timeoutMin = ConfigManager.GetEnvInt("RAG_TASK_TIMEOUT_MINUTES", 30);
            cts.CancelAfter(TimeSpan.FromMinutes(timeoutMin));

            var task = new ManagedTask
            {
                Id = taskId,
                Description = description,
                Type = TaskType.Write,
                Status = TaskStatus.Pending,
                CreatedAt = DateTime.Now,
                CancellationTokenSource = cts
            };
            _tasks[taskId] = task;

            if (onProgress != null) await onProgress($"⏳ 排队等待写入... (当前 {_activeWriteCount}/{_maxWriteConcurrency})");

            // 等待获取写信号量（带超时保护，防止永久阻塞）
            bool acquired = await _writeSemaphore.WaitAsync(TimeSpan.FromMinutes(timeoutMin), cts.Token);
            if (!acquired)
            {
                task.Status = TaskStatus.Failed;
                task.CompletedAt = DateTime.Now;
                task.ErrorMessage = "等待写信号量超时，可能存在信号量泄露";
                if (onProgress != null) await onProgress($"❌ 等待写入超时，尝试恢复信号量...");
                
                // 自动恢复：重建信号量
                RecoverWriteSemaphore();
                throw new TimeoutException("等待写信号量超时");
            }
            Interlocked.Increment(ref _activeWriteCount);
            task.Status = TaskStatus.Running;
            task.StartedAt = DateTime.Now;

            try
            {
                if (onProgress != null) await onProgress($"🚀 开始执行: {description}");
                var result = await action(cts.Token);
                task.Status = TaskStatus.Completed;
                task.CompletedAt = DateTime.Now;
                if (onProgress != null) await onProgress($"✅ 完成: {description}");
                return result;
            }
            catch (OperationCanceledException)
            {
                task.Status = TaskStatus.Cancelled;
                task.CompletedAt = DateTime.Now;
                if (onProgress != null) await onProgress($"⛔ 已取消: {description}");
                throw;
            }
            catch (Exception ex)
            {
                task.Status = TaskStatus.Failed;
                task.CompletedAt = DateTime.Now;
                task.ErrorMessage = ex.Message;
                if (onProgress != null) await onProgress($"❌ 失败: {description} - {ex.Message}");
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _activeWriteCount);
                _writeSemaphore.Release();
                // 注意：task 保留在 _tasks 中供查询，由 MonitorResources 定时清理
            }
        }

        /// <summary>
        /// 无返回值的写操作
        /// </summary>
        public async Task ExecuteWriteAsync(string taskId, string description,
            Func<CancellationToken, Task> action,
            Func<string, Task>? onProgress = null,
            CancellationToken externalCancel = default)
        {
            await ExecuteWriteAsync<object?>(taskId, description,
                async ct => { await action(ct); return null; },
                onProgress, externalCancel);
        }

        #endregion

        #region 读操作（召回）

        /// <summary>
        /// 执行读操作（获取读锁，多个读操作可并行）
        /// </summary>
        public async Task<T> ExecuteReadAsync<T>(string taskId, string description,
            Func<CancellationToken, Task<T>> action,
            Func<string, Task>? onProgress = null,
            CancellationToken externalCancel = default)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancel);
            cts.CancelAfter(TimeSpan.FromMinutes(5)); // 读操作5分钟超时

            var task = new ManagedTask
            {
                Id = taskId,
                Description = description,
                Type = TaskType.Read,
                Status = TaskStatus.Pending,
                CreatedAt = DateTime.Now,
                CancellationTokenSource = cts
            };
            _tasks[taskId] = task;

            await _readSemaphore.WaitAsync(cts.Token);
            Interlocked.Increment(ref _activeReadCount);
            task.Status = TaskStatus.Running;
            task.StartedAt = DateTime.Now;

            try
            {
                var result = await action(cts.Token);
                task.Status = TaskStatus.Completed;
                task.CompletedAt = DateTime.Now;
                return result;
            }
            catch (OperationCanceledException)
            {
                task.Status = TaskStatus.Cancelled;
                task.CompletedAt = DateTime.Now;
                throw;
            }
            catch (Exception ex)
            {
                task.Status = TaskStatus.Failed;
                task.CompletedAt = DateTime.Now;
                task.ErrorMessage = ex.Message;
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _activeReadCount);
                _readSemaphore.Release();
            }
        }

        #endregion

        #region 并行批处理

        /// <summary>
        /// 并行批处理：将数据分批，每批并行处理，控制总并发
        /// 适用于：批量 Embedding + 批量入库
        /// </summary>
        public async Task<BatchResult> ParallelBatchAsync<TInput, TOutput>(
            string taskId,
            string description,
            List<TInput> items,
            Func<TInput, CancellationToken, Task<TOutput>> processor,
            Action<int, int, string>? onProgress = null,
            int? batchSize = null,
            CancellationToken externalCancel = default)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancel);
            int timeoutMin = ConfigManager.GetEnvInt("RAG_TASK_TIMEOUT_MINUTES", 30);
            cts.CancelAfter(TimeSpan.FromMinutes(timeoutMin));

            int batch = batchSize ?? ConfigManager.GetEnvInt("RAG_BATCH_SIZE", 10);
            int totalBatches = (items.Count + batch - 1) / batch;
            var results = new ConcurrentBag<TOutput>();
            int processed = 0;
            int failed = 0;
            int skipped = 0;

            var managedTask = new ManagedTask
            {
                Id = taskId,
                Description = description,
                Type = TaskType.Write,
                Status = TaskStatus.Running,
                CreatedAt = DateTime.Now,
                StartedAt = DateTime.Now,
                CancellationTokenSource = cts
            };
            _tasks[taskId] = managedTask;

            Console.WriteLine($"[ThreadPool] 并行批处理: {description}, 共 {items.Count} 项, " +
                $"批次大小={batch}, 总批次={totalBatches}");

            try
            {
                for (int b = 0; b < totalBatches; b++)
                {
                    cts.Token.ThrowIfCancellationRequested();

                    int start = b * batch;
                    int count = Math.Min(batch, items.Count - start);
                    var batchItems = items.GetRange(start, count);

                    onProgress?.Invoke(processed, items.Count,
                        $"📦 批次 {b + 1}/{totalBatches}，处理 {count} 项...");

                    // 并行处理当前批次，限制并发数为写并发数
                    var batchTasks = batchItems.Select(async item =>
                    {
                        try
                        {
                            var result = await processor(item, cts.Token);
                            results.Add(result);
                            Interlocked.Increment(ref processed);
                            return true;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[ThreadPool] 批处理单项失败: {ex.Message}");
                            Interlocked.Increment(ref failed);
                            return false;
                        }
                    });

                    // 使用 SemaphoreSlim 控制实际并发数
                    var sem = new SemaphoreSlim(_maxWriteConcurrency);
                    var throttledTasks = batchTasks.Select(async bt =>
                    {
                        await sem.WaitAsync(cts.Token);
                        try { return await bt; }
                        finally { sem.Release(); }
                    });

                    var batchResults = await Task.WhenAll(throttledTasks);
                    skipped += batchResults.Count(r => !r);
                }

                managedTask.Status = TaskStatus.Completed;
                managedTask.CompletedAt = DateTime.Now;

                Console.WriteLine($"[ThreadPool] 批处理完成: {description}, " +
                    $"成功={processed}, 失败={failed}, 跳过={skipped}");

                return new BatchResult
                {
                    Total = items.Count,
                    Processed = processed,
                    Failed = failed,
                    Skipped = skipped,
                    Results = results.Cast<object>().ToList()
                };
            }
            catch (OperationCanceledException)
            {
                managedTask.Status = TaskStatus.Cancelled;
                managedTask.CompletedAt = DateTime.Now;
                Console.WriteLine($"[ThreadPool] 批处理已取消: {description}");
                throw;
            }
            catch (Exception ex)
            {
                managedTask.Status = TaskStatus.Failed;
                managedTask.CompletedAt = DateTime.Now;
                managedTask.ErrorMessage = ex.Message;
                Console.WriteLine($"[ThreadPool] 批处理失败: {description} - {ex.Message}");
                throw;
            }
        }

        #endregion

        #region 任务管理

        /// <summary>
        /// 取消指定任务
        /// </summary>
        public bool CancelTask(string taskId)
        {
            if (_tasks.TryGetValue(taskId, out var task))
            {
                task.CancellationTokenSource.Cancel();
                Console.WriteLine($"[ThreadPool] 已取消任务: {taskId} ({task.Description})");
                return true;
            }
            return false;
        }

        /// <summary>
        /// 获取所有任务状态
        /// </summary>
        public List<TaskInfo> GetTaskStatuses()
        {
            return _tasks.Values.Select(t => new TaskInfo
            {
                Id = t.Id,
                Description = t.Description,
                Type = t.Type.ToString(),
                Status = t.Status.ToString(),
                CreatedAt = t.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                StartedAt = t.StartedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                DurationMs = t.StartedAt != DateTime.MinValue
                    ? (int)(DateTime.Now - t.StartedAt).TotalMilliseconds
                    : 0,
                ErrorMessage = t.ErrorMessage
            }).OrderByDescending(t => t.CreatedAt).ToList();
        }

        /// <summary>
        /// 获取线程池管理器状态概览
        /// </summary>
        public ThreadPoolStatus GetStatus()
        {
            return new ThreadPoolStatus
            {
                MaxWriteConcurrency = _maxWriteConcurrency,
                MaxReadConcurrency = _maxReadConcurrency,
                ActiveWriteCount = Interlocked.CompareExchange(ref _activeWriteCount, 0, 0),
                ActiveReadCount = Interlocked.CompareExchange(ref _activeReadCount, 0, 0),
                PendingTasks = _tasks.Count(t => t.Value.Status == TaskStatus.Pending),
                RunningTasks = _tasks.Count(t => t.Value.Status == TaskStatus.Running),
                CompletedTasks = _tasks.Count(t => t.Value.Status == TaskStatus.Completed),
                FailedTasks = _tasks.Count(t => t.Value.Status == TaskStatus.Failed),
                CancelledTasks = _tasks.Count(t => t.Value.Status == TaskStatus.Cancelled),
                CpuCores = Environment.ProcessorCount,
                TotalMemoryMB = GetTotalMemoryMB(),
                AvailableMemoryMB = GetAvailableMemoryMB(),
                UptimeSeconds = (int)_uptime.Elapsed.TotalSeconds,
                IsWriteLocked = false,
                ReadLockCount = 0
            };
        }

        /// <summary>
        /// 动态调整写并发数（运行时调用）
        /// 安全实现：销毁旧信号量并重建，不会泄露槽位
        /// </summary>
        public void AdjustWriteConcurrency(int newMax)
        {
            if (newMax < 1 || newMax > 32) return;

            int oldMax = _maxWriteConcurrency;
            if (newMax == oldMax) return;

            // 安全重建信号量：先释放旧的，再创建新的
            // 注意：这只在没有活跃写任务时安全执行
            int activeWrites = Interlocked.CompareExchange(ref _activeWriteCount, 0, 0);
            if (activeWrites > 0)
            {
                Console.WriteLine($"[ThreadPool] ⚠️ 当前有 {activeWrites} 个活跃写任务，暂不调整并发数");
                return;
            }

            try
            {
                _writeSemaphore.Dispose();
            }
            catch { }

            _maxWriteConcurrency = newMax;
            _writeSemaphore = new SemaphoreSlim(newMax, newMax);
            Console.WriteLine($"[ThreadPool] 写并发调整: {oldMax} → {newMax}（信号量已重建）");
        }

        /// <summary>
        /// 恢复写信号量（当检测到泄露时调用）
        /// 取消所有 Pending 任务，重建信号量
        /// </summary>
        private void RecoverWriteSemaphore()
        {
            Console.WriteLine("[ThreadPool] 🔄 正在恢复写信号量...");
            
            // 取消所有 Pending 状态的写任务
            var pendingWrites = _tasks.Where(t => 
                t.Value.Type == TaskType.Write && t.Value.Status == TaskStatus.Pending).ToList();
            
            foreach (var kv in pendingWrites)
            {
                kv.Value.CancellationTokenSource.Cancel();
                kv.Value.Status = TaskStatus.Cancelled;
                kv.Value.CompletedAt = DateTime.Now;
                Console.WriteLine($"[ThreadPool] 已取消排队任务: {kv.Value.Description}");
            }
            
            // 重建信号量
            int activeWrites = Interlocked.CompareExchange(ref _activeWriteCount, 0, 0);
            try { _writeSemaphore.Dispose(); } catch { }
            _writeSemaphore = new SemaphoreSlim(_maxWriteConcurrency, _maxWriteConcurrency);
            
            Console.WriteLine($"[ThreadPool] ✅ 信号量已重建（最大并发={_maxWriteConcurrency}，已取消 {pendingWrites.Count} 个排队任务）");
        }

        /// <summary>
        /// 关闭线程池管理器，取消所有任务
        /// </summary>
        public void Shutdown()
        {
            Console.WriteLine("[ThreadPool] 正在关闭...");
            _monitorTimer.Stop();
            _monitorTimer.Dispose();

            foreach (var task in _tasks.Values)
            {
                if (task.Status == TaskStatus.Pending || task.Status == TaskStatus.Running)
                {
                    task.CancellationTokenSource.Cancel();
                }
                task.CancellationTokenSource.Dispose();
            }
            _tasks.Clear();

            _writeSemaphore.Dispose();
            _readSemaphore.Dispose();

            Console.WriteLine("[ThreadPool] 已关闭，所有线程已注销");
        }

        #endregion

        #region 系统资源检测

        private static long GetTotalMemoryMB()
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                    if (GlobalMemoryStatusEx(ref memStatus))
                        return (long)(memStatus.ullTotalPhys / (1024 * 1024));
                }
                else
                {
                    // Linux: 从 /proc/meminfo 读取
                    string memInfo = File.ReadAllText("/proc/meminfo");
                    var line = memInfo.Split('\n').FirstOrDefault(l => l.StartsWith("MemTotal"));
                    if (line != null)
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                            return kb / 1024;
                    }
                }
            }
            catch { }
            return 4096; // 默认4GB
        }

        private static long GetAvailableMemoryMB()
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                    if (GlobalMemoryStatusEx(ref memStatus))
                        return (long)(memStatus.ullAvailPhys / (1024 * 1024));
                }
                else
                {
                    string memInfo = File.ReadAllText("/proc/meminfo");
                    var line = memInfo.Split('\n').FirstOrDefault(l => l.StartsWith("MemAvailable"));
                    if (line != null)
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                            return kb / 1024;
                    }
                    // fallback: MemFree
                    line = memInfo.Split('\n').FirstOrDefault(l => l.StartsWith("MemFree"));
                    if (line != null)
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                            return kb / 1024;
                    }
                }
            }
            catch { }
            return 2048; // 默认2GB
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        #endregion
    }

    #region 数据模型

    internal class ManagedTask
    {
        public string Id { get; set; } = "";
        public string Description { get; set; } = "";
        public TaskType Type { get; set; }
        public TaskStatus Status { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime StartedAt { get; set; } = DateTime.MinValue;
        public DateTime CompletedAt { get; set; } = DateTime.MinValue;
        public string ErrorMessage { get; set; } = "";
        public CancellationTokenSource CancellationTokenSource { get; set; } = null!;
    }

    public enum TaskType { Read, Write }
    public enum TaskStatus { Pending, Running, Completed, Failed, Cancelled }

    public class TaskInfo
    {
        public string Id { get; set; } = "";
        public string Description { get; set; } = "";
        public string Type { get; set; } = "";
        public string Status { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string StartedAt { get; set; } = "";
        public int DurationMs { get; set; }
        public string ErrorMessage { get; set; } = "";
    }

    public class ThreadPoolStatus
    {
        public int MaxWriteConcurrency { get; set; }
        public int MaxReadConcurrency { get; set; }
        public int ActiveWriteCount { get; set; }
        public int ActiveReadCount { get; set; }
        public int PendingTasks { get; set; }
        public int RunningTasks { get; set; }
        public int CompletedTasks { get; set; }
        public int FailedTasks { get; set; }
        public int CancelledTasks { get; set; }
        public int CpuCores { get; set; }
        public long TotalMemoryMB { get; set; }
        public long AvailableMemoryMB { get; set; }
        public int UptimeSeconds { get; set; }
        public bool IsWriteLocked { get; set; }
        public int ReadLockCount { get; set; }
    }

    public class BatchResult
    {
        public int Total { get; set; }
        public int Processed { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public List<object> Results { get; set; } = new();
    }

    public class BatchResult<T>
    {
        public int Total { get; set; }
        public int Processed { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public List<T> Results { get; set; } = new();
    }

    #endregion
}
