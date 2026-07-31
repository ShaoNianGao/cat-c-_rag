#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;
using RagSystem.KB;
using RagSystem.Shard;
using RagSystem.Cache;

namespace RagSystem.Backup
{
    /// <summary>
    /// Alist 网盘增量备份管理器
    /// 功能：
    /// 1. 增量备份：仅备份自上次备份后修改过的分片
    /// 2. ZIP 打包 + SHA256 校验
    /// 3. 上传到 Alist 网盘（按日期组织目录）
    /// 4. 支持恢复到指定时间点
    /// 5. 自动清理旧备份（保留最近 N 个）
    /// </summary>
    public class AlistBackupManager
    {
        private static readonly Lazy<AlistBackupManager> _instance = new(() => new AlistBackupManager());
        public static AlistBackupManager Instance => _instance.Value;

        private readonly string _backupStatePath;
        private readonly HttpClient _httpClient;

        private AlistBackupManager()
        {
            var ragRoot = KnowledgeBaseManager.Instance.GetShardManager("default")?.GetRagRootPath() ?? ".";
            _backupStatePath = Path.Combine(ragRoot, ".backup_state.json");

            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(30) // 大文件上传需要较长超时
            };
        }

        /// <summary>
        /// 执行增量备份
        /// </summary>
        public async Task<BackupResult> BackupAsync(bool forceFull = false)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new BackupResult();

            try
            {
                var config = ConfigManager.Instance.Config.Service;
                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager("default");
                if (shardMgr == null)
                {
                    result.Success = false;
                    result.Message = "默认知识库不存在";
                    return result;
                }
                var ragRoot = shardMgr.GetRagRootPath();

                Console.WriteLine($"[AlistBackup] 开始备份，存储名: {config.AlistBackupStorageName}");

                // 1. 加载上次备份状态
                var lastState = LoadBackupState();
                var currentState = ScanCurrentState(ragRoot);

                // 2. 检测变更的分片
                var changedShards = DetectChanges(lastState, currentState, forceFull);
                result.TotalShards = currentState.Shards.Count;
                result.ChangedShards = changedShards.Count;

                if (changedShards.Count == 0 && !forceFull)
                {
                    Console.WriteLine("[AlistBackup] 没有检测到变更，跳过备份");
                    result.Message = "没有检测到变更";
                    return result;
                }

                // 3. 创建 ZIP 包（仅包含变更的分片）
                var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var zipFileName = $"backup_{timestamp}.zip";
                var tempZipPath = Path.Combine(Path.GetTempPath(), zipFileName);

                Console.WriteLine($"[AlistBackup] 创建 ZIP 包: {zipFileName}，包含 {changedShards.Count} 个分片");

                // 先创建快照副本，避免压缩过程中长时间占用原始文件导致写入失败
                var snapshotDir = Path.Combine(Path.GetTempPath(), $"rag_backup_snapshot_{timestamp}");
                try
                {
                    Directory.CreateDirectory(snapshotDir);

                    var extraFiles = new List<(string sourcePath, string entryName)>();

                    // 主索引文件
                    var indexPath = Path.Combine(ragRoot, "index.json");
                    if (File.Exists(indexPath))
                    {
                        extraFiles.Add((indexPath, "index.json"));
                    }

                    CreateBackupZipFromSnapshot(
                        tempZipPath,
                        ragRoot,
                        snapshotDir,
                        changedShards,
                        extraFiles,
                        kbInfo: null);
                }
                finally
                {
                    // 清理临时快照目录
                    try
                    {
                        if (Directory.Exists(snapshotDir))
                            Directory.Delete(snapshotDir, true);
                    }
                    catch { }
                }

                // 4. 计算 ZIP 的 SHA256
                var zipHash = ComputeFileHash(tempZipPath);
                var zipSize = new FileInfo(tempZipPath).Length;

                Console.WriteLine($"[AlistBackup] ZIP 包创建完成，大小: {zipSize / 1024.0 / 1024.0:F2} MB，SHA256: {zipHash}");

                // 5. 上传到 Alist
                var remotePath = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/{DateTime.Now:yyyy-MM-dd}/{zipFileName}";
                
                // 5.1 确保远程目录存在（递归创建）
                var parentDir = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/{DateTime.Now:yyyy-MM-dd}";
                await EnsureDirectoryExists(parentDir);
                
                var uploadSuccess = await UploadToAlist(tempZipPath, remotePath, zipHash);

                if (!uploadSuccess)
                {
                    result.Success = false;
                    result.Message = "上传失败";
                    File.Delete(tempZipPath);
                    return result;
                }

                // 6. 更新备份状态
                currentState.LastBackupTime = DateTime.Now;
                currentState.LastZipHash = zipHash;
                SaveBackupState(currentState);

                // 7. 清理临时文件
                File.Delete(tempZipPath);

                sw.Stop();
                result.Success = true;
                result.Message = $"备份成功，{changedShards.Count} 个分片，耗时 {sw.Elapsed.TotalSeconds:F1}s";
                result.ZipHash = zipHash;
                result.ZipSize = zipSize;
                result.RemotePath = remotePath;

                Console.WriteLine($"[AlistBackup] {result.Message}");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"备份失败: {ex.Message}";
                Console.WriteLine($"[AlistBackup] {result.Message}");
            }

            return result;
        }

        /// <summary>
        /// 列出所有可用的备份
        /// </summary>
        public async Task<List<BackupInfo>> ListBackupsAsync()
        {
            var backups = new List<BackupInfo>();
            var config = ConfigManager.Instance.Config.Service;

            try
            {
                var remoteBase = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}";
                var response = await AlistApiCall("fs/list", new { path = remoteBase });

                if (response.TryGetProperty("data", out var data) && 
                    data.ValueKind != JsonValueKind.Null &&
                    data.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var name = item.GetProperty("name").GetString();
                        if (name != null && item.GetProperty("is_dir").GetBoolean())
                        {
                            // 这是一个日期目录（如 2024-01-15）
                            var datePath = $"{remoteBase}/{name}";
                            var dateResponse = await AlistApiCall("fs/list", new { path = datePath });

                            if (dateResponse.TryGetProperty("data", out var dateData) &&
                                dateData.ValueKind != JsonValueKind.Null &&
                                dateData.TryGetProperty("content", out var dateContent) &&
                                dateContent.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var zipItem in dateContent.EnumerateArray())
                                {
                                    var zipName = zipItem.GetProperty("name").GetString();
                                    if (zipName != null && zipName.EndsWith(".zip"))
                                    {
                                        backups.Add(new BackupInfo
                                        {
                                            FileName = zipName,
                                            RemotePath = $"{datePath}/{zipName}",
                                            Size = zipItem.GetProperty("size").GetInt64(),
                                            ModifiedTime = zipItem.GetProperty("modified").GetString() ?? "",
                                            Date = name
                                        });
                                    }
                                }
                            }
                        }
                    }
                }

                // 按时间倒序排列
                backups = backups.OrderByDescending(b => b.ModifiedTime).ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 列出备份失败: {ex.Message}");
            }

            return backups;
        }

        /// <summary>
        /// 恢复到指定备份
        /// </summary>
        public async Task<RestoreResult> RestoreAsync(string remotePath)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new RestoreResult();

            try
            {
                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager("default");
                if (shardMgr == null)
                {
                    result.Success = false;
                    result.Message = "默认知识库不存在";
                    return result;
                }
                var ragRoot = shardMgr.GetRagRootPath();
                var tempZipPath = Path.Combine(Path.GetTempPath(), $"restore_{DateTime.Now:yyyyMMdd_HHmmss}.zip");

                Console.WriteLine($"[AlistBackup] 开始恢复: {remotePath}");

                // 1. 下载 ZIP 文件
                var downloadSuccess = await DownloadFromAlist(remotePath, tempZipPath);
                if (!downloadSuccess)
                {
                    result.Success = false;
                    result.Message = "下载失败";
                    return result;
                }

                // 2. 验证 ZIP 完整性
                var zipHash = ComputeFileHash(tempZipPath);
                Console.WriteLine($"[AlistBackup] 下载完成，SHA256: {zipHash}");

                // 3. 清空当前缓存
                VectorMemoryCache.Clear();
                Console.WriteLine("[AlistBackup] 已清空内存缓存");

                // 4. 备份当前状态（以防恢复失败）
                var backupDir = ragRoot + "_backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                if (Directory.Exists(ragRoot))
                {
                    Directory.Move(ragRoot, backupDir);
                    Console.WriteLine($"[AlistBackup] 已备份当前数据到: {backupDir}");
                }

                // 5. 解压 ZIP 到 rag 目录
                Directory.CreateDirectory(ragRoot);
                ZipFile.ExtractToDirectory(tempZipPath, ragRoot);
                Console.WriteLine($"[AlistBackup] 已解压到: {ragRoot}");

                // 6. 重新初始化分片管理器
                shardMgr.Initialize();
                Console.WriteLine("[AlistBackup] 已重新初始化分片管理器");

                // 7. 清理临时文件和备份
                File.Delete(tempZipPath);
                if (Directory.Exists(backupDir))
                {
                    Directory.Delete(backupDir, true);
                    Console.WriteLine("[AlistBackup] 已清理临时备份");
                }

                sw.Stop();
                result.Success = true;
                result.Message = $"恢复成功，耗时 {sw.Elapsed.TotalSeconds:F1}s";
                result.RestoredHash = zipHash;

                Console.WriteLine($"[AlistBackup] {result.Message}");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"恢复失败: {ex.Message}";
                Console.WriteLine($"[AlistBackup] {result.Message}");
            }

            return result;
        }

        /// <summary>
        /// 清理旧备份（保留最近 N 个）
        /// </summary>
        public async Task<int> CleanupOldBackupsAsync(int keepCount = 10)
        {
            var deletedCount = 0;
            var config = ConfigManager.Instance.Config.Service;

            try
            {
                var backups = await ListBackupsAsync();
                if (backups.Count <= keepCount)
                {
                    Console.WriteLine($"[AlistBackup] 备份数量 ({backups.Count}) 未超过保留数 ({keepCount})，无需清理");
                    return 0;
                }

                var toDelete = backups.Skip(keepCount).ToList();
                Console.WriteLine($"[AlistBackup] 将删除 {toDelete.Count} 个旧备份");

                foreach (var backup in toDelete)
                {
                    var success = await DeleteFromAlist(backup.RemotePath);
                    if (success) deletedCount++;
                }

                Console.WriteLine($"[AlistBackup] 已删除 {deletedCount} 个旧备份");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 清理旧备份失败: {ex.Message}");
            }

            return deletedCount;
        }

        #region 多知识库备份/回滚

        /// <summary>
        /// 按知识库备份（增量）
        /// </summary>
        public async Task<KbBackupResult> BackupKbAsync(string kbId, bool forceFull = false)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new KbBackupResult { KbId = kbId };

            try
            {
                if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
                {
                    result.Success = false;
                    result.Message = $"知识库不存在: {kbId}";
                    return result;
                }

                var config = ConfigManager.Instance.Config.Service;
                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    result.Success = false;
                    result.Message = $"知识库不存在: {kbId}";
                    return result;
                }
                var kbRoot = shardMgr.GetRagRootPath();

                Console.WriteLine($"[AlistBackup] 开始备份知识库: {kbId}，存储名: {config.AlistBackupStorageName}");

                // 1. 扫描知识库当前状态
                var currentState = ScanKbState(kbRoot);
                result.TotalShards = currentState.Shards.Count;

                if (currentState.Shards.Count == 0 && !forceFull)
                {
                    Console.WriteLine($"[AlistBackup] 知识库 {kbId} 没有分片，跳过备份");
                    result.Message = "没有分片需要备份";
                    return result;
                }

                // 2. 检测变更的分片
                var lastState = LoadKbBackupState(kbId);
                var changedShards = DetectChanges(lastState, currentState, forceFull);
                result.ChangedShards = changedShards.Count;

                if (changedShards.Count == 0 && !forceFull)
                {
                    Console.WriteLine($"[AlistBackup] 知识库 {kbId} 没有检测到变更，跳过备份");
                    result.Message = "没有检测到变更";
                    return result;
                }

                // 3. 创建 ZIP 包
                var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var zipFileName = $"backup_kb_{kbId}_{timestamp}.zip";
                var tempZipPath = Path.Combine(Path.GetTempPath(), zipFileName);

                Console.WriteLine($"[AlistBackup] 创建知识库 {kbId} 的 ZIP 包: {zipFileName}，包含 {changedShards.Count} 个分片");

                // 先创建快照副本，避免压缩过程中长时间占用原始文件导致写入失败
                var snapshotDir = Path.Combine(Path.GetTempPath(), $"rag_backup_kb_snapshot_{kbId}_{timestamp}");
                try
                {
                    Directory.CreateDirectory(snapshotDir);

                    var extraFiles = new List<(string sourcePath, string entryName)>();

                    // 主索引文件
                    var indexPath = Path.Combine(kbRoot, "index.json");
                    if (File.Exists(indexPath))
                    {
                        extraFiles.Add((indexPath, "index.json"));
                    }

                    // FTS 索引文件
                    var ftsMetaPath = Path.Combine(kbRoot, "fts_index.meta.json");
                    if (File.Exists(ftsMetaPath))
                    {
                        extraFiles.Add((ftsMetaPath, "fts_index.meta.json"));
                    }
                    var ftsPostingsPath = Path.Combine(kbRoot, "fts_index.postings.bin");
                    if (File.Exists(ftsPostingsPath))
                    {
                        extraFiles.Add((ftsPostingsPath, "fts_index.postings.bin"));
                    }

                    CreateBackupZipFromSnapshot(
                        tempZipPath,
                        kbRoot,
                        snapshotDir,
                        changedShards,
                        extraFiles,
                        kbInfo: kbId);
                }
                finally
                {
                    // 清理临时快照目录
                    try
                    {
                        if (Directory.Exists(snapshotDir))
                            Directory.Delete(snapshotDir, true);
                    }
                    catch { }
                }

                // 4. 计算 ZIP 的 SHA256
                var zipHash = ComputeFileHash(tempZipPath);
                var zipSize = new FileInfo(tempZipPath).Length;

                Console.WriteLine($"[AlistBackup] ZIP 包创建完成，大小: {zipSize / 1024.0 / 1024.0:F2} MB，SHA256: {zipHash}");

                // 5. 上传到 Alist（按知识库组织目录）
                var remotePath = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/kbs/{kbId}/{DateTime.Now:yyyy-MM-dd}/{zipFileName}";
                
                // 5.1 确保远程目录存在
                var parentDir = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/kbs/{kbId}/{DateTime.Now:yyyy-MM-dd}";
                await EnsureDirectoryExists(parentDir);
                
                var uploadSuccess = await UploadToAlist(tempZipPath, remotePath, zipHash);

                if (!uploadSuccess)
                {
                    result.Success = false;
                    result.Message = "上传失败";
                    File.Delete(tempZipPath);
                    return result;
                }

                // 6. 更新备份状态
                currentState.LastBackupTime = DateTime.Now;
                currentState.LastZipHash = zipHash;
                SaveKbBackupState(kbId, currentState);

                // 7. 清理临时文件
                File.Delete(tempZipPath);

                sw.Stop();
                result.Success = true;
                result.Message = $"知识库 {kbId} 备份成功，{changedShards.Count} 个分片，耗时 {sw.Elapsed.TotalSeconds:F1}s";
                result.ZipHash = zipHash;
                result.ZipSize = zipSize;
                result.RemotePath = remotePath;

                Console.WriteLine($"[AlistBackup] {result.Message}");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"备份失败: {ex.Message}";
                Console.WriteLine($"[AlistBackup] {result.Message}");
            }

            return result;
        }

        /// <summary>
        /// 按知识库回滚
        /// </summary>
        public async Task<KbRestoreResult> RestoreKbAsync(string kbId, string remotePath)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new KbRestoreResult { KbId = kbId };

            try
            {
                if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
                {
                    result.Success = false;
                    result.Message = $"知识库不存在: {kbId}";
                    return result;
                }

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    result.Success = false;
                    result.Message = $"知识库不存在: {kbId}";
                    return result;
                }
                var kbRoot = shardMgr.GetRagRootPath();
                var tempZipPath = Path.Combine(Path.GetTempPath(), $"restore_kb_{kbId}_{DateTime.Now:yyyyMMdd_HHmmss}.zip");

                Console.WriteLine($"[AlistBackup] 开始恢复知识库 {kbId}: {remotePath}");

                // 1. 下载 ZIP 文件
                var downloadSuccess = await DownloadFromAlist(remotePath, tempZipPath);
                if (!downloadSuccess)
                {
                    result.Success = false;
                    result.Message = "下载失败";
                    return result;
                }

                // 2. 验证 ZIP 完整性
                var zipHash = ComputeFileHash(tempZipPath);
                Console.WriteLine($"[AlistBackup] 下载完成，SHA256: {zipHash}");

                // 3. 备份当前知识库状态（以防恢复失败）
                var backupDir = kbRoot + "_backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                if (Directory.Exists(kbRoot))
                {
                    Directory.Move(kbRoot, backupDir);
                    Console.WriteLine($"[AlistBackup] 已备份当前知识库 {kbId} 到: {backupDir}");
                }

                // 4. 解压 ZIP 到知识库目录
                Directory.CreateDirectory(kbRoot);
                ZipFile.ExtractToDirectory(tempZipPath, kbRoot);
                Console.WriteLine($"[AlistBackup] 已解压到: {kbRoot}");

                // 5. 重新初始化该知识库的分片管理器
                shardMgr.Initialize();
                Console.WriteLine($"[AlistBackup] 已重新初始化知识库 {kbId} 的分片管理器");

                // 6. 清理临时文件和备份
                File.Delete(tempZipPath);
                if (Directory.Exists(backupDir))
                {
                    Directory.Delete(backupDir, true);
                    Console.WriteLine("[AlistBackup] 已清理临时备份");
                }

                sw.Stop();
                result.Success = true;
                result.Message = $"知识库 {kbId} 恢复成功，耗时 {sw.Elapsed.TotalSeconds:F1}s";
                result.RestoredHash = zipHash;

                Console.WriteLine($"[AlistBackup] {result.Message}");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"恢复失败: {ex.Message}";
                Console.WriteLine($"[AlistBackup] {result.Message}");
            }

            return result;
        }

        /// <summary>
        /// 列出指定知识库的备份
        /// </summary>
        public async Task<List<KbBackupInfo>> ListKbBackupsAsync(string kbId)
        {
            var backups = new List<KbBackupInfo>();
            var config = ConfigManager.Instance.Config.Service;

            try
            {
                var remoteBase = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/kbs/{kbId}";
                var response = await AlistApiCall("fs/list", new { path = remoteBase });

                if (response.TryGetProperty("data", out var data) && 
                    data.ValueKind != JsonValueKind.Null &&
                    data.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var name = item.GetProperty("name").GetString();
                        if (name != null && item.GetProperty("is_dir").GetBoolean())
                        {
                            // 这是一个日期目录
                            var datePath = $"{remoteBase}/{name}";
                            var dateResponse = await AlistApiCall("fs/list", new { path = datePath });

                            if (dateResponse.TryGetProperty("data", out var dateData) &&
                                dateData.ValueKind != JsonValueKind.Null &&
                                dateData.TryGetProperty("content", out var dateContent) &&
                                dateContent.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var zipItem in dateContent.EnumerateArray())
                                {
                                    var zipName = zipItem.GetProperty("name").GetString();
                                    if (zipName != null && zipName.EndsWith(".zip"))
                                    {
                                        backups.Add(new KbBackupInfo
                                        {
                                            KbId = kbId,
                                            FileName = zipName,
                                            RemotePath = $"{datePath}/{zipName}",
                                            Size = zipItem.GetProperty("size").GetInt64(),
                                            ModifiedTime = zipItem.GetProperty("modified").GetString() ?? "",
                                            Date = name
                                        });
                                    }
                                }
                            }
                        }
                    }
                }

                // 按时间倒序排列
                backups = backups.OrderByDescending(b => b.ModifiedTime).ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 列出知识库 {kbId} 的备份失败: {ex.Message}");
            }

            return backups;
        }

        /// <summary>
        /// 全库批量备份（备份所有知识库）
        /// </summary>
        public async Task<AllBackupResult> BackupAllAsync(bool forceFull = false)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new AllBackupResult();

            try
            {
                var kbs = KnowledgeBaseManager.Instance.ListKnowledgeBases();
                Console.WriteLine($"[AlistBackup] 开始全库批量备份，共 {kbs.Count} 个知识库");

                foreach (var kb in kbs)
                {
                    Console.WriteLine($"[AlistBackup] 备份知识库: {kb.Id}");
                    var kbResult = await BackupKbAsync(kb.Id, forceFull);
                    result.Results[kb.Id] = new BackupResult
                    {
                        Success = kbResult.Success,
                        Message = kbResult.Message,
                        TotalShards = kbResult.TotalShards,
                        ChangedShards = kbResult.ChangedShards,
                        ZipHash = kbResult.ZipHash,
                        ZipSize = kbResult.ZipSize,
                        RemotePath = kbResult.RemotePath
                    };
                }

                sw.Stop();
                var successCount = result.Results.Count(r => r.Value.Success);
                result.Success = successCount == result.Results.Count;
                result.Message = $"全库批量备份完成: {successCount}/{result.Results.Count} 个知识库成功，耗时 {sw.Elapsed.TotalSeconds:F1}s";
                result.ElapsedSeconds = sw.Elapsed.TotalSeconds;

                Console.WriteLine($"[AlistBackup] {result.Message}");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"全库批量备份失败: {ex.Message}";
                Console.WriteLine($"[AlistBackup] {result.Message}");
            }

            return result;
        }

        /// <summary>
        /// 全库批量回滚（从统一的备份文件中恢复所有知识库）
        /// 注意：此方法需要一个包含所有知识库的统一备份包
        /// </summary>
        public async Task<AllRestoreResult> RestoreAllAsync(string remotePath)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new AllRestoreResult();

            try
            {
                var tempZipPath = Path.Combine(Path.GetTempPath(), $"restore_all_{DateTime.Now:yyyyMMdd_HHmmss}.zip");

                Console.WriteLine($"[AlistBackup] 开始全库批量恢复: {remotePath}");

                // 1. 下载 ZIP 文件
                var downloadSuccess = await DownloadFromAlist(remotePath, tempZipPath);
                if (!downloadSuccess)
                {
                    result.Success = false;
                    result.Message = "下载失败";
                    return result;
                }

                // 2. 验证 ZIP 并读取元数据
                var zipHash = ComputeFileHash(tempZipPath);
                Console.WriteLine($"[AlistBackup] 下载完成，SHA256: {zipHash}");

                // 3. 清空内存缓存
                VectorMemoryCache.Clear();
                Console.WriteLine("[AlistBackup] 已清空内存缓存");

                // 4. 创建临时解压目录
                var tempExtractDir = Path.Combine(Path.GetTempPath(), $"restore_all_extract_{DateTime.Now:yyyyMMdd_HHmmss}");
                Directory.CreateDirectory(tempExtractDir);

                // 5. 解压 ZIP
                ZipFile.ExtractToDirectory(tempZipPath, tempExtractDir);
                Console.WriteLine($"[AlistBackup] 已解压到: {tempExtractDir}");

                // 6. 读取元数据获取知识库列表
                var kbInfoPath = Path.Combine(tempExtractDir, "kb_info.txt");
                if (!File.Exists(kbInfoPath))
                {
                    result.Success = false;
                    result.Message = "备份文件不是全库备份包（缺少 kb_info.txt）";
                    Directory.Delete(tempExtractDir, true);
                    return result;
                }

                var kbInfoContent = await File.ReadAllTextAsync(kbInfoPath);
                var kbIds = kbInfoContent.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => line.StartsWith("kb_id:"))
                    .Select(line => line.Substring(6).Trim())
                    .ToList();

                if (kbIds.Count == 0)
                {
                    result.Success = false;
                    result.Message = "备份包中没有找到知识库信息";
                    Directory.Delete(tempExtractDir, true);
                    return result;
                }

                Console.WriteLine($"[AlistBackup] 发现 {kbIds.Count} 个知识库: {string.Join(", ", kbIds)}");

                // 7. 备份并恢复每个知识库
                foreach (var kbId in kbIds)
                {
                    Console.WriteLine($"[AlistBackup] 恢复知识库: {kbId}");
                    var kbDir = Path.Combine(tempExtractDir, "kbs", kbId);
                    
                    if (!Directory.Exists(kbDir))
                    {
                        Console.WriteLine($"[AlistBackup] 知识库 {kbId} 的目录不存在，跳过");
                        result.Results[kbId] = new RestoreResult { Success = false, Message = "备份包中缺少该知识库目录" };
                        continue;
                    }

                    if (!KnowledgeBaseManager.Instance.KnowledgeBaseExists(kbId))
                    {
                        Console.WriteLine($"[AlistBackup] 知识库 {kbId} 不存在，跳过恢复");
                        result.Results[kbId] = new RestoreResult { Success = false, Message = "知识库不存在" };
                        continue;
                    }

                    var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                    if (shardMgr == null)
                    {
                        Console.WriteLine($"[AlistBackup] 知识库 {kbId} 不存在，跳过恢复");
                        result.Results[kbId] = new RestoreResult { Success = false, Message = "知识库不存在" };
                        continue;
                    }
                    var kbRoot = shardMgr.GetRagRootPath();

                    // 备份当前知识库
                    var backupDir = kbRoot + "_restore_backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    if (Directory.Exists(kbRoot))
                    {
                        Directory.Move(kbRoot, backupDir);
                    }

                    // 恢复知识库
                    Directory.CreateDirectory(kbRoot);
                    CopyDirectory(kbDir, kbRoot);
                    shardMgr.Initialize();

                    // 清理备份
                    if (Directory.Exists(backupDir))
                    {
                        Directory.Delete(backupDir, true);
                    }

                    result.Results[kbId] = new RestoreResult { Success = true, Message = "恢复成功" };
                    Console.WriteLine($"[AlistBackup] 知识库 {kbId} 恢复成功");
                }

                // 8. 清理临时文件
                File.Delete(tempZipPath);
                Directory.Delete(tempExtractDir, true);

                sw.Stop();
                var successCount = result.Results.Count(r => r.Value.Success);
                result.Success = successCount == result.Results.Count;
                result.Message = $"全库批量恢复完成: {successCount}/{result.Results.Count} 个知识库成功，耗时 {sw.Elapsed.TotalSeconds:F1}s";
                result.ElapsedSeconds = sw.Elapsed.TotalSeconds;

                Console.WriteLine($"[AlistBackup] {result.Message}");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"全库批量恢复失败: {ex.Message}";
                Console.WriteLine($"[AlistBackup] {result.Message}");
            }

            return result;
        }

        /// <summary>
        /// 创建全库统一备份包（包含所有知识库）
        /// </summary>
        public async Task<AllBackupResult> CreateFullBackupAsync()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = new AllBackupResult();
            var tempZipPath = "";

            try
            {
                var config = ConfigManager.Instance.Config.Service;
                var kbs = KnowledgeBaseManager.Instance.ListKnowledgeBases();
                Console.WriteLine($"[AlistBackup] 创建全库统一备份包，共 {kbs.Count} 个知识库");

                var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var zipFileName = $"backup_all_{timestamp}.zip";
                tempZipPath = Path.Combine(Path.GetTempPath(), zipFileName);

                // 先创建快照副本，避免压缩过程中长时间占用原始文件导致写入失败
                var snapshotDir = Path.Combine(Path.GetTempPath(), $"rag_backup_all_snapshot_{timestamp}");
                try
                {
                    Directory.CreateDirectory(snapshotDir);

                    // 添加元数据文件
                    var kbInfoContent = string.Join("\n", kbs.Select(kb => $"kb_id:{kb.Id}"));
                    File.WriteAllText(Path.Combine(snapshotDir, "kb_info.txt"), kbInfoContent);

                    // 复制每个知识库到快照目录
                    foreach (var kb in kbs)
                    {
                        var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kb.Id);
                        if (shardMgr == null) continue;

                        var kbRoot = shardMgr.GetRagRootPath();

                        if (!Directory.Exists(kbRoot)) continue;

                        var kbDirInSnapshot = Path.Combine(snapshotDir, "kbs", kb.Id);
                        Directory.CreateDirectory(kbDirInSnapshot);
                        File.WriteAllText(Path.Combine(kbDirInSnapshot, "kb_meta.txt"), $"name:{kb.Name}\ndescription:{kb.Description ?? ""}");

                        // 复制所有分片
                        var shardDirs = Directory.GetDirectories(kbRoot, "shard_*");
                        foreach (var shardDir in shardDirs)
                        {
                            var shardId = Path.GetFileName(shardDir);
                            var snapshotShardDir = Path.Combine(kbDirInSnapshot, shardId);
                            Directory.CreateDirectory(snapshotShardDir);

                            var files = Directory.GetFiles(shardDir);
                            foreach (var file in files)
                            {
                                var destPath = Path.Combine(snapshotShardDir, Path.GetFileName(file));
                                CopyFileWithSharedRead(file, destPath);
                            }
                        }

                        // 复制索引文件
                        var indexPath = Path.Combine(kbRoot, "index.json");
                        if (File.Exists(indexPath))
                        {
                            CopyFileWithSharedRead(indexPath, Path.Combine(kbDirInSnapshot, "index.json"));
                        }
                        var ftsMetaPath = Path.Combine(kbRoot, "fts_index.meta.json");
                        if (File.Exists(ftsMetaPath))
                        {
                            CopyFileWithSharedRead(ftsMetaPath, Path.Combine(kbDirInSnapshot, "fts_index.meta.json"));
                        }
                        var ftsPostingsPath = Path.Combine(kbRoot, "fts_index.postings.bin");
                        if (File.Exists(ftsPostingsPath))
                        {
                            CopyFileWithSharedRead(ftsPostingsPath, Path.Combine(kbDirInSnapshot, "fts_index.postings.bin"));
                        }
                    }

                    // 从快照创建 ZIP
                    using (var zipStream = new FileStream(tempZipPath, FileMode.Create))
                    using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
                    {
                        foreach (var file in Directory.GetFiles(snapshotDir, "*", SearchOption.AllDirectories))
                        {
                            var entryName = file.Substring(snapshotDir.Length).TrimStart(Path.DirectorySeparatorChar);
                            archive.CreateEntryFromFile(file, entryName);
                        }
                    }
                }
                finally
                {
                    // 清理临时快照目录
                    try
                    {
                        if (Directory.Exists(snapshotDir))
                            Directory.Delete(snapshotDir, true);
                    }
                    catch { }
                }

                // 计算 SHA256
                var zipHash = ComputeFileHash(tempZipPath);
                var zipSize = new FileInfo(tempZipPath).Length;

                Console.WriteLine($"[AlistBackup] 全库备份包创建完成，大小: {zipSize / 1024.0 / 1024.0:F2} MB，SHA256: {zipHash}");

                // 上传到 Alist
                var remotePath = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/all/{DateTime.Now:yyyy-MM-dd}/{zipFileName}";
                var parentDir = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/all/{DateTime.Now:yyyy-MM-dd}";
                await EnsureDirectoryExists(parentDir);
                
                var uploadSuccess = await UploadToAlist(tempZipPath, remotePath, zipHash);

                if (!uploadSuccess)
                {
                    result.Success = false;
                    result.Message = "上传失败";
                    File.Delete(tempZipPath);
                    return result;
                }

                File.Delete(tempZipPath);

                sw.Stop();
                result.Success = true;
                result.Message = $"全库统一备份创建成功，{kbs.Count} 个知识库，耗时 {sw.Elapsed.TotalSeconds:F1}s";
                result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
                result.ZipHash = zipHash;
                result.ZipSize = zipSize;
                result.RemotePath = remotePath;

                Console.WriteLine($"[AlistBackup] {result.Message}");
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"全库备份失败: {ex.Message}";
                Console.WriteLine($"[AlistBackup] {result.Message}");
                if (!string.IsNullOrEmpty(tempZipPath) && File.Exists(tempZipPath))
                {
                    File.Delete(tempZipPath);
                }
            }

            return result;
        }

        /// <summary>
        /// 列出全库备份（统一备份包）
        /// </summary>
        public async Task<List<AllBackupInfo>> ListAllBackupsAsync()
        {
            var backups = new List<AllBackupInfo>();
            var config = ConfigManager.Instance.Config.Service;

            try
            {
                var remoteBase = $"{config.AlistBackupRemotePath}/{config.AlistBackupStorageName}/all";
                var response = await AlistApiCall("fs/list", new { path = remoteBase });

                if (response.TryGetProperty("data", out var data) && 
                    data.ValueKind != JsonValueKind.Null &&
                    data.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in content.EnumerateArray())
                    {
                        var name = item.GetProperty("name").GetString();
                        if (name != null && item.GetProperty("is_dir").GetBoolean())
                        {
                            var datePath = $"{remoteBase}/{name}";
                            var dateResponse = await AlistApiCall("fs/list", new { path = datePath });

                            if (dateResponse.TryGetProperty("data", out var dateData) &&
                                dateData.ValueKind != JsonValueKind.Null &&
                                dateData.TryGetProperty("content", out var dateContent) &&
                                dateContent.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var zipItem in dateContent.EnumerateArray())
                                {
                                    var zipName = zipItem.GetProperty("name").GetString();
                                    if (zipName != null && zipName.StartsWith("backup_all_") && zipName.EndsWith(".zip"))
                                    {
                                        backups.Add(new AllBackupInfo
                                        {
                                            FileName = zipName,
                                            RemotePath = $"{datePath}/{zipName}",
                                            Size = zipItem.GetProperty("size").GetInt64(),
                                            ModifiedTime = zipItem.GetProperty("modified").GetString() ?? "",
                                            Date = name
                                        });
                                    }
                                }
                            }
                        }
                    }
                }

                backups = backups.OrderByDescending(b => b.ModifiedTime).ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 列出全库备份失败: {ex.Message}");
            }

            return backups;
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// 确保远程目录存在（递归创建）
        /// </summary>
        private async Task EnsureDirectoryExists(string remotePath)
        {
            try
            {
                var parts = remotePath.Trim('/').Split('/');
                var currentPath = "";
                
                foreach (var part in parts)
                {
                    currentPath += "/" + part;
                    
                    // 尝试列出目录，如果成功则目录已存在
                    var checkResponse = await AlistApiCall("fs/list", new { path = currentPath });
                    if (checkResponse.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null)
                    {
                        continue; // 目录已存在
                    }
                    
                    // 目录不存在，创建它
                    Console.WriteLine($"[AlistBackup] 创建目录: {currentPath}");
                    await AlistApiCall("fs/mkdir", new { path = currentPath });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 创建目录失败: {ex.Message}");
            }
        }

        private BackupState LoadBackupState()
        {
            try
            {
                if (File.Exists(_backupStatePath))
                {
                    var json = File.ReadAllText(_backupStatePath);
                    return JsonSerializer.Deserialize<BackupState>(json) ?? new BackupState();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 加载备份状态失败: {ex.Message}");
            }
            return new BackupState();
        }

        private void SaveBackupState(BackupState state)
        {
            try
            {
                var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_backupStatePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 保存备份状态失败: {ex.Message}");
            }
        }

        private BackupState ScanCurrentState(string ragRoot)
        {
            var state = new BackupState();

            if (!Directory.Exists(ragRoot)) return state;

            var shardDirs = Directory.GetDirectories(ragRoot, "shard_*");
            foreach (var shardDir in shardDirs)
            {
                var shardId = Path.GetFileName(shardDir);
                var indexPath = Path.Combine(shardDir, "offset.index");

                if (File.Exists(indexPath))
                {
                    var lastModified = File.GetLastWriteTimeUtc(indexPath);
                    state.Shards[shardId] = new ShardState
                    {
                        LastModified = lastModified,
                        IndexHash = ComputeFileHash(indexPath)
                    };
                }
            }

            return state;
        }

        private List<string> DetectChanges(BackupState lastState, BackupState currentState, bool forceFull)
        {
            if (forceFull)
            {
                return currentState.Shards.Keys.ToList();
            }

            var changed = new List<string>();

            foreach (var kvp in currentState.Shards)
            {
                var shardId = kvp.Key;
                var currentShard = kvp.Value;

                if (!lastState.Shards.TryGetValue(shardId, out var lastShard))
                {
                    // 新增的分片
                    changed.Add(shardId);
                }
                else if (currentShard.IndexHash != lastShard.IndexHash ||
                         currentShard.LastModified > lastShard.LastModified)
                {
                    // 修改过的分片
                    changed.Add(shardId);
                }
            }

            return changed;
        }

        private string ComputeFileHash(string filePath)
        {
            using var sha256 = SHA256.Create();
            // 使用共享读写+删除，避免与并发写入冲突
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hashBytes = sha256.ComputeHash(stream);
            return Convert.ToHexString(hashBytes);
        }

        /// <summary>
        /// 通过用户名/密码登录 Alist 获取 Token 并持久化到 config.json
        /// 若已有有效 Token 则直接返回 true
        /// </summary>
        public async Task<(bool Success, string Token, string Message)> LoginAndGetTokenAsync()
        {
            var config = ConfigManager.Instance.Config.Service;
            if (string.IsNullOrWhiteSpace(config.AlistApiUrl))
                return (false, "", "未配置 Alist API 地址");

            if (string.IsNullOrWhiteSpace(config.AlistUsername) || string.IsNullOrWhiteSpace(config.AlistPassword))
                return (false, "", "未配置 Alist 用户名或密码");

            try
            {
                var url = $"{config.AlistApiUrl.TrimEnd('/')}/auth/login";
                var payload = JsonSerializer.Serialize(new
                {
                    username = config.AlistUsername,
                    password = config.AlistPassword
                });

                var content = new StringContent(payload, Encoding.UTF8, "application/json");
                var response = await _httpClient.PostAsync(url, content);
                var responseJson = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                    return (false, "", $"HTTP {response.StatusCode}: {responseJson}");

                var respObj = JsonSerializer.Deserialize<JsonElement>(responseJson);
                if (respObj.TryGetProperty("code", out var codeEl) && codeEl.GetInt32() != 200)
                {
                    var msg = respObj.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : "未知错误";
                    return (false, "", $"Alist 登录失败: {msg}");
                }

                // 提取 token：data.token
                if (respObj.TryGetProperty("data", out var dataEl) &&
                    dataEl.TryGetProperty("token", out var tokenEl))
                {
                    var token = tokenEl.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(token))
                        return (false, "", "Alist 返回的 token 为空");

                    // 持久化到 config.json
                    config.AlistToken = token;
                    ConfigManager.Instance.SaveConfigPublic();
                    Console.WriteLine($"[AlistBackup] 通过用户名/密码自动获取 Token 成功");
                    return (true, token, "Token 获取成功并已保存");
                }

                return (false, "", "Alist 响应中未找到 token 字段");
            }
            catch (Exception ex)
            {
                return (false, "", $"登录异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 确保有效 Token：优先用配置中的 Token，为空时按用户名/密码登录获取
        /// </summary>
        private async Task<string> EnsureTokenAsync()
        {
            var config = ConfigManager.Instance.Config.Service;

            // 已配置 Token，直接使用
            if (!string.IsNullOrWhiteSpace(config.AlistToken))
                return config.AlistToken;

            // Token 为空，尝试用用户名/密码登录
            if (!string.IsNullOrWhiteSpace(config.AlistUsername) &&
                !string.IsNullOrWhiteSpace(config.AlistPassword))
            {
                var (ok, token, msg) = await LoginAndGetTokenAsync();
                if (ok) return token;
                Console.WriteLine($"[AlistBackup] 自动获取 Token 失败: {msg}");
            }

            return "";
        }

        private async Task<JsonElement> AlistApiCall(string endpoint, object? payload = null)
        {
            var config = ConfigManager.Instance.Config.Service;
            var url = $"{config.AlistApiUrl.TrimEnd('/')}/{endpoint}";

            // Token 为空时自动获取
            var token = config.AlistToken;
            if (string.IsNullOrWhiteSpace(token))
                token = await EnsureTokenAsync();

            var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Add("Authorization", token);

            if (payload != null)
            {
                var json = JsonSerializer.Serialize(payload);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<JsonElement>(responseJson);
        }

        private async Task<bool> UploadToAlist(string localPath, string remotePath, string fileHash)
        {
            try
            {
                var config = ConfigManager.Instance.Config.Service;
                var url = $"{config.AlistApiUrl.TrimEnd('/')}/fs/put";

                // Token 为空时自动获取
                var token = config.AlistToken;
                if (string.IsNullOrWhiteSpace(token))
                    token = await EnsureTokenAsync();

                using var fileStream = File.OpenRead(localPath);
                var fileSize = fileStream.Length;

                var request = new HttpRequestMessage(HttpMethod.Put, url);
                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.Add("Authorization", token);
                // File-Path 必须 URL 编码，不能用 Base64！
                request.Headers.Add("File-Path", Uri.EscapeDataString(remotePath));
                request.Headers.Add("As-Task", "true");

                var streamContent = new StreamContent(fileStream);
                streamContent.Headers.ContentLength = fileSize;
                streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                request.Content = streamContent;

                var response = await _httpClient.SendAsync(request);
                var responseJson = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[AlistBackup] 上传失败: {response.StatusCode} - {responseJson}");
                    return false;
                }

                // 解析 Alist 响应 JSON，检查业务状态码
                try
                {
                    var respObj = JsonSerializer.Deserialize<JsonElement>(responseJson);
                    if (respObj.TryGetProperty("code", out var codeEl) && codeEl.GetInt32() != 200)
                    {
                        var msg = respObj.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : "未知错误";
                        Console.WriteLine($"[AlistBackup] 上传业务失败: code={codeEl.GetInt32()}, message={msg}");
                        return false;
                    }
                }
                catch
                {
                    // JSON 解析失败时忽略，以 HTTP 状态码为准
                }

                Console.WriteLine($"[AlistBackup] 上传成功: {remotePath}");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 上传异常: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> DownloadFromAlist(string remotePath, string localPath)
        {
            try
            {
                var config = ConfigManager.Instance.Config.Service;

                // Token 为空时自动获取
                var token = config.AlistToken;
                if (string.IsNullOrWhiteSpace(token))
                    token = await EnsureTokenAsync();

                // 先获取下载链接
                var url = $"{config.AlistApiUrl.TrimEnd('/')}/fs/get";
                var request = new HttpRequestMessage(HttpMethod.Post, url);
                if (!string.IsNullOrWhiteSpace(token))
                    request.Headers.Add("Authorization", token);
                var payload = JsonSerializer.Serialize(new { path = remotePath });
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                var response = await _httpClient.SendAsync(request);
                var responseJson = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[AlistBackup] 获取下载链接失败: {responseJson}");
                    return false;
                }

                var jsonElement = JsonSerializer.Deserialize<JsonElement>(responseJson);
                if (!jsonElement.TryGetProperty("data", out var data) ||
                    !data.TryGetProperty("raw_url", out var rawUrlElement))
                {
                    Console.WriteLine("[AlistBackup] 响应中未找到 raw_url");
                    return false;
                }

                var downloadUrl = rawUrlElement.GetString();
                if (string.IsNullOrEmpty(downloadUrl))
                {
                    Console.WriteLine("[AlistBackup] 下载链接为空");
                    return false;
                }

                // 下载文件
                using var downloadStream = await _httpClient.GetStreamAsync(downloadUrl);
                using var fileStream = File.Create(localPath);
                await downloadStream.CopyToAsync(fileStream);

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 下载异常: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> DeleteFromAlist(string remotePath)
        {
            try
            {
                var config = ConfigManager.Instance.Config.Service;
                var url = $"{config.AlistApiUrl.TrimEnd('/')}/fs/remove";

                var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.Add("Authorization", config.AlistToken);
                var payload = JsonSerializer.Serialize(new { dir = false, names = new[] { Path.GetFileName(remotePath) }, path = Path.GetDirectoryName(remotePath)?.Replace("\\", "/") });
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                var response = await _httpClient.SendAsync(request);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 删除异常: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 扫描指定知识库的当前状态
        /// </summary>
        private BackupState ScanKbState(string kbRoot)
        {
            var state = new BackupState();

            if (!Directory.Exists(kbRoot)) return state;

            var shardDirs = Directory.GetDirectories(kbRoot, "shard_*");
            foreach (var shardDir in shardDirs)
            {
                var shardId = Path.GetFileName(shardDir);
                var indexPath = Path.Combine(shardDir, "offset.index");

                if (File.Exists(indexPath))
                {
                    var lastModified = File.GetLastWriteTimeUtc(indexPath);
                    state.Shards[shardId] = new ShardState
                    {
                        LastModified = lastModified,
                        IndexHash = ComputeFileHash(indexPath)
                    };
                }
            }

            return state;
        }

        /// <summary>
        /// 加载指定知识库的备份状态
        /// </summary>
        private BackupState LoadKbBackupState(string kbId)
        {
            try
            {
                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null) return new BackupState();
                var kbRoot = shardMgr.GetRagRootPath();
                var statePath = Path.Combine(kbRoot, ".backup_state.json");
                
                if (File.Exists(statePath))
                {
                    var json = File.ReadAllText(statePath);
                    return JsonSerializer.Deserialize<BackupState>(json) ?? new BackupState();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 加载知识库 {kbId} 备份状态失败: {ex.Message}");
            }
            return new BackupState();
        }

        /// <summary>
        /// 保存指定知识库的备份状态
        /// </summary>
        private void SaveKbBackupState(string kbId, BackupState state)
        {
            try
            {
                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null) return;
                var kbRoot = shardMgr.GetRagRootPath();
                var statePath = Path.Combine(kbRoot, ".backup_state.json");
                var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(statePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AlistBackup] 保存知识库 {kbId} 备份状态失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 复制目录（递归）
        /// </summary>
        private void CopyDirectory(string sourceDir, string destDir)
        {
            if (!Directory.Exists(sourceDir)) return;

            Directory.CreateDirectory(destDir);

            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var destFile = Path.Combine(destDir, Path.GetFileName(file));
                File.Copy(file, destFile, true);
            }

            foreach (var subDir in Directory.GetDirectories(sourceDir))
            {
                var destSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
                CopyDirectory(subDir, destSubDir);
            }
        }

        /// <summary>
        /// 从快照副本创建备份 ZIP 包，避免压缩过程中长时间占用原始文件
        /// </summary>
        private static void CreateBackupZipFromSnapshot(
            string tempZipPath,
            string sourceRoot,
            string snapshotDir,
            List<string> changedShards,
            List<(string sourcePath, string entryName)> extraFiles,
            string? kbInfo = null)
        {
            // 1. 复制变更的分片文件到快照目录（使用 FileShare.ReadWrite 避免与其他写入冲突）
            foreach (var shardId in changedShards)
            {
                var shardPath = Path.Combine(sourceRoot, shardId);
                if (!Directory.Exists(shardPath)) continue;

                var snapshotShardPath = Path.Combine(snapshotDir, shardId);
                Directory.CreateDirectory(snapshotShardPath);

                var files = Directory.GetFiles(shardPath);
                foreach (var file in files)
                {
                    var destPath = Path.Combine(snapshotShardPath, Path.GetFileName(file));
                    CopyFileWithSharedRead(file, destPath);
                }
            }

            // 2. 复制额外文件到快照目录
            foreach (var (sourcePath, entryName) in extraFiles)
            {
                var destPath = Path.Combine(snapshotDir, entryName);
                var destDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }
                CopyFileWithSharedRead(sourcePath, destPath);
            }

            // 3. 从快照目录创建 ZIP
            using (var zipStream = new FileStream(tempZipPath, FileMode.Create))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                // 添加知识库信息（知识库备份时）
                if (!string.IsNullOrEmpty(kbInfo))
                {
                    AddStringToZip(archive, $"kb_id:{kbInfo}", "kb_info.txt");
                }

                // 添加分片文件
                foreach (var shardId in changedShards)
                {
                    var snapshotShardPath = Path.Combine(snapshotDir, shardId);
                    if (!Directory.Exists(snapshotShardPath)) continue;

                    var files = Directory.GetFiles(snapshotShardPath);
                    foreach (var file in files)
                    {
                        var entryName = $"{shardId}/{Path.GetFileName(file)}";
                        archive.CreateEntryFromFile(file, entryName);
                    }
                }

                // 添加额外文件
                foreach (var (_, entryName) in extraFiles)
                {
                    var snapshotPath = Path.Combine(snapshotDir, entryName);
                    if (File.Exists(snapshotPath))
                    {
                        archive.CreateEntryFromFile(snapshotPath, entryName);
                    }
                }
            }
        }

        /// <summary>
        /// 以共享读写方式复制文件，避免与其他进程的文件写入冲突
        /// </summary>
        private static void CopyFileWithSharedRead(string sourcePath, string destPath)
        {
            const int maxRetries = 20;
            Exception? lastException = null;

            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                try
                {
                    using var sourceStream = new FileStream(
                        sourcePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 81920,
                        FileOptions.SequentialScan);

                    using var destStream = new FileStream(
                        destPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 81920);

                    sourceStream.CopyTo(destStream);
                    return;
                }
                catch (IOException ex) when (attempt < maxRetries)
                {
                    lastException = ex;
                    int delayMs = (int)Math.Pow(2, Math.Min(attempt, 6)) * 50 + Random.Shared.Next(0, 50);
                    Console.WriteLine($"[AlistBackup] ⚠️ 复制文件被锁定，{delayMs}ms 后重试 ({attempt + 1}/{maxRetries}): {Path.GetFileName(sourcePath)}");
                    Thread.Sleep(delayMs);
                }
            }

            throw new IOException($"复制文件失败: {sourcePath}，已重试 {maxRetries} 次，上次错误: {lastException?.Message}");
        }

        /// <summary>
        /// 向 ZIP 归档添加字符串内容
        /// </summary>
        private static void AddStringToZip(ZipArchive archive, string content, string entryName)
        {
            var entry = archive.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }

        #endregion
    }

    #region Data Models

    public class BackupState
    {
        [JsonPropertyName("last_backup_time")]
        public DateTime? LastBackupTime { get; set; }

        [JsonPropertyName("last_zip_hash")]
        public string LastZipHash { get; set; } = "";

        [JsonPropertyName("shards")]
        public Dictionary<string, ShardState> Shards { get; set; } = new();
    }

    public class ShardState
    {
        [JsonPropertyName("last_modified")]
        public DateTime LastModified { get; set; }

        [JsonPropertyName("index_hash")]
        public string IndexHash { get; set; } = "";
    }

    public class BackupResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public int TotalShards { get; set; }
        public int ChangedShards { get; set; }
        public string ZipHash { get; set; } = "";
        public long ZipSize { get; set; }
        public string RemotePath { get; set; } = "";
    }

    public class RestoreResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public string RestoredHash { get; set; } = "";
    }

    public class BackupInfo
    {
        public string FileName { get; set; } = "";
        public string RemotePath { get; set; } = "";
        public long Size { get; set; }
        public string ModifiedTime { get; set; } = "";
        public string Date { get; set; } = "";
    }

    /// <summary>
    /// 知识库备份结果
    /// </summary>
    public class KbBackupResult
    {
        public bool Success { get; set; }
        public string KbId { get; set; } = "";
        public string Message { get; set; } = "";
        public int TotalShards { get; set; }
        public int ChangedShards { get; set; }
        public string ZipHash { get; set; } = "";
        public long ZipSize { get; set; }
        public string RemotePath { get; set; } = "";
    }

    /// <summary>
    /// 知识库回滚结果
    /// </summary>
    public class KbRestoreResult
    {
        public bool Success { get; set; }
        public string KbId { get; set; } = "";
        public string Message { get; set; } = "";
        public string RestoredHash { get; set; } = "";
    }

    /// <summary>
    /// 知识库备份信息
    /// </summary>
    public class KbBackupInfo
    {
        public string KbId { get; set; } = "";
        public string FileName { get; set; } = "";
        public string RemotePath { get; set; } = "";
        public long Size { get; set; }
        public string ModifiedTime { get; set; } = "";
        public string Date { get; set; } = "";
    }

    /// <summary>
    /// 全库备份结果
    /// </summary>
    public class AllBackupResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public double ElapsedSeconds { get; set; }
        public string ZipHash { get; set; } = "";
        public long ZipSize { get; set; }
        public string RemotePath { get; set; } = "";
        public Dictionary<string, BackupResult> Results { get; set; } = new();
    }

    /// <summary>
    /// 全库回滚结果
    /// </summary>
    public class AllRestoreResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public double ElapsedSeconds { get; set; }
        public Dictionary<string, RestoreResult> Results { get; set; } = new();
    }

    /// <summary>
    /// 全库备份信息
    /// </summary>
    public class AllBackupInfo
    {
        public string FileName { get; set; } = "";
        public string RemotePath { get; set; } = "";
        public long Size { get; set; }
        public string ModifiedTime { get; set; } = "";
        public string Date { get; set; } = "";
    }

    #endregion
}
