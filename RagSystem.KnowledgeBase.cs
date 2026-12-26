#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RagSystem.Cache;
using RagSystem.Config;
using RagSystem.Shard;

namespace RagSystem.KB
{
    /// <summary>
    /// 多知识库管理器
    /// 
    /// 目录结构：
    ///   rag_data/
    ///     ├── knowledge_bases.json    # 知识库列表（元数据）
    ///     ├── default/                # 默认知识库（兼容旧数据）
    ///     │   ├── index.json
    ///     │   ├── fts_index.meta.json
    ///     │   ├── fts_index.postings.bin
    ///     │   ├── shard_xxx/
    ///     │   └── cache/
    ///     └── my_kb/                  # 用户创建的知识库
    ///         ├── index.json
    ///         └── ...
    /// 
    /// 功能：
    ///   1. 知识库 CRUD（创建/列表/删除）
    ///   2. 每个知识库独立分片、独立缓存、独立备份
    ///   3. 知识库元数据（名称、描述、创建时间）
    ///   4. 延迟加载实例，不使用的知识库不占内存
    /// </summary>
    public class KnowledgeBaseManager
    {
        private static readonly Lazy<KnowledgeBaseManager> _instance =
            new Lazy<KnowledgeBaseManager>(() => new KnowledgeBaseManager());
        public static KnowledgeBaseManager Instance => _instance.Value;

        private readonly string _rootDir;
        private readonly string _metaPath;
        private readonly object _lock = new();

        private KBMetaFile? _meta;
        private readonly Dictionary<string, ShardManager> _shardManagers = new();
        private readonly Dictionary<string, QueryCacheManager> _cacheManagers = new();

        private KnowledgeBaseManager()
        {
            // 优先使用宿主指定的环境变量 RAG_DATA_ROOT；未指定时保持原行为（程序目录下的 rag）
            var envRoot = Environment.GetEnvironmentVariable("RAG_DATA_ROOT");
            _rootDir = string.IsNullOrWhiteSpace(envRoot)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rag")
                : Path.GetFullPath(envRoot);
            _metaPath = Path.Combine(_rootDir, "knowledge_bases.json");
            LoadOrCreateMeta();
        }

        #region 元数据

        private void LoadOrCreateMeta()
        {
            if (!Directory.Exists(_rootDir))
                Directory.CreateDirectory(_rootDir);

            if (File.Exists(_metaPath))
            {
                try
                {
                    var json = File.ReadAllText(_metaPath, Encoding.UTF8);
                    _meta = JsonSerializer.Deserialize<KBMetaFile>(json);
                    if (_meta != null && _meta.KnowledgeBases != null)
                    {
                        CuteLog.WriteLine($"[KB] 加载知识库列表: {_meta.KnowledgeBases.Count} 个知识库");
                        EnsureDefaultKB();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[KB] 知识库列表加载失败，重建: {ex.Message}");
                }
            }

            _meta = new KBMetaFile();
            EnsureDefaultKB();
            SaveMeta();
        }

        private void EnsureDefaultKB()
        {
            if (_meta == null || _meta.KnowledgeBases == null) return;

            var defaultKb = _meta.KnowledgeBases.FirstOrDefault(k => k.Id == "default");
            if (defaultKb == null)
            {
                defaultKb = new KBInfo
                {
                    Id = "default",
                    Name = "默认知识库",
                    Description = "系统默认知识库，兼容历史数据",
                    CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    IsDefault = true
                };
                _meta.KnowledgeBases.Insert(0, defaultKb);
                SaveMeta();
            }

            // default 知识库直接用根目录，保持向后兼容
            if (!Directory.Exists(_rootDir))
            {
                Directory.CreateDirectory(_rootDir);
                CuteLog.WriteLine($"[KB] 创建默认知识库目录: {_rootDir}");
            }
        }

        private void SaveMeta()
        {
            try
            {
                var options = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                };
                var json = JsonSerializer.Serialize(_meta, options);
                File.WriteAllText(_metaPath, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                CuteLog.WriteLine($"[KB] 保存知识库列表失败: {ex.Message}");
            }
        }

        #endregion

        #region 知识库 CRUD

        /// <summary>
        /// 获取所有知识库列表
        /// </summary>
        public List<KBInfo> ListKnowledgeBases()
        {
            lock (_lock)
            {
                return _meta?.KnowledgeBases ?? new List<KBInfo>();
            }
        }

        /// <summary>
        /// 获取指定知识库信息
        /// </summary>
        public KBInfo? GetKnowledgeBase(string kbId)
        {
            lock (_lock)
            {
                return _meta?.KnowledgeBases?.FirstOrDefault(k => k.Id == kbId);
            }
        }

        /// <summary>
        /// 创建新知识库
        /// </summary>
        /// <param name="name">显示名称</param>
        /// <param name="description">描述</param>
        /// <param name="id">自定义知识库 ID（可选，默认由 name 生成）</param>
        public KBInfo? CreateKnowledgeBase(string name, string? description = null, string? id = null)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            string kbId = !string.IsNullOrWhiteSpace(id)
                ? GenerateKbId(id)
                : GenerateKbId(name);

            if (string.IsNullOrWhiteSpace(kbId) || kbId == "default")
                return null;

            lock (_lock)
            {
                if (_meta?.KnowledgeBases?.Any(k => k.Id == kbId) == true)
                {
                    CuteLog.WriteLine($"[KB] 知识库已存在: {kbId}");
                    return null;
                }

                string kbsDir = Path.Combine(_rootDir, "kbs");
                if (!Directory.Exists(kbsDir))
                    Directory.CreateDirectory(kbsDir);

                string kbDir = Path.Combine(kbsDir, kbId);
                if (Directory.Exists(kbDir))
                {
                    CuteLog.WriteLine($"[KB] 知识库目录已存在: {kbDir}");
                    return null;
                }

                Directory.CreateDirectory(kbDir);

                var kbInfo = new KBInfo
                {
                    Id = kbId,
                    Name = name.Trim(),
                    Description = description?.Trim() ?? "",
                    CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    IsDefault = false
                };

                _meta!.KnowledgeBases!.Add(kbInfo);
                SaveMeta();

                var shardManager = GetShardManager(kbId);
                shardManager?.Initialize();

                CuteLog.WriteLine($"[KB] 创建知识库: {name} (id={kbId})");
                return kbInfo;
            }
        }

        /// <summary>
        /// 更新知识库信息
        /// </summary>
        public bool UpdateKnowledgeBase(string kbId, string? name = null, string? description = null)
        {
            lock (_lock)
            {
                var kb = _meta?.KnowledgeBases?.FirstOrDefault(k => k.Id == kbId);
                if (kb == null) return false;
                if (kb.IsDefault) return false;

                if (!string.IsNullOrWhiteSpace(name))
                    kb.Name = name.Trim();
                if (description != null)
                    kb.Description = description.Trim();

                kb.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                SaveMeta();
                return true;
            }
        }

        /// <summary>
        /// 记录知识库的 embedding 指纹（首次入库时调用）。
        /// 若已经记录过不同维度的指纹，会返回 false 表示冲突，调用方应拒绝写入。
        /// </summary>
        /// <returns>true: 记录成功 / null 表示首次写入；false: 维度冲突拒绝写入</returns>
        public bool TrySetEmbeddingFingerprint(string kbId, string provider, string model, int dimension)
        {
            lock (_lock)
            {
                var kb = _meta?.KnowledgeBases?.FirstOrDefault(k => k.Id == kbId);
                if (kb == null) return false;

                // 首次记录
                if (string.IsNullOrEmpty(kb.EmbeddingProvider))
                {
                    kb.EmbeddingProvider = provider;
                    kb.EmbeddingModel = model;
                    kb.EmbeddingDimension = dimension;
                    kb.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    SaveMeta();
                    CuteLog.WriteLine($"[KB] {kbId} 首次记录 embedding 指纹: provider={provider}, model={model}, dim={dimension}");
                    return true;
                }

                // 已记录过——比对维度（最关键）和模型名
                if (kb.EmbeddingDimension == dimension && kb.EmbeddingModel == model && kb.EmbeddingProvider == provider)
                {
                    return true;  // 一致，放行
                }

                // 冲突！返回 false，调用方需告知用户
                CuteLog.WriteLine($"[KB] ⚠ {kbId} embedding 指纹冲突: 现有=[{kb.EmbeddingProvider}/{kb.EmbeddingModel}/{kb.EmbeddingDimension}] vs 新=[{provider}/{model}/{dimension}]");
                return false;
            }
        }

        /// <summary>
        /// 强制重置 embedding 指纹（用于「重建库」操作）。
        /// 会先返回旧指纹信息，调用方需提示用户「旧数据将无法再用此指纹检索」。
        /// </summary>
        public (string? oldProvider, string? oldModel, int? oldDim) ResetEmbeddingFingerprint(string kbId)
        {
            lock (_lock)
            {
                var kb = _meta?.KnowledgeBases?.FirstOrDefault(k => k.Id == kbId);
                if (kb == null) return (null, null, null);
                var old = (kb.EmbeddingProvider, kb.EmbeddingModel, kb.EmbeddingDimension);
                kb.EmbeddingProvider = null;
                kb.EmbeddingModel = null;
                kb.EmbeddingDimension = null;
                kb.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                SaveMeta();
                CuteLog.WriteLine($"[KB] {kbId} embedding 指纹已重置（旧值: provider={old.Item1}, model={old.Item2}, dim={old.Item3}）");
                return old;
            }
        }

        /// <summary>
        /// 获取知识库的 embedding 指纹信息
        /// </summary>
        public (string? provider, string? model, int? dim) GetEmbeddingFingerprint(string kbId)
        {
            lock (_lock)
            {
                var kb = _meta?.KnowledgeBases?.FirstOrDefault(k => k.Id == kbId);
                if (kb == null) return (null, null, null);
                return (kb.EmbeddingProvider, kb.EmbeddingModel, kb.EmbeddingDimension);
            }
        }

        /// <summary>
        /// 删除知识库
        /// </summary>
        public bool DeleteKnowledgeBase(string kbId)
        {
            if (kbId == "default") return false;

            lock (_lock)
            {
                if (_meta?.KnowledgeBases == null) return false;
                var kb = _meta.KnowledgeBases.FirstOrDefault(k => k.Id == kbId);
                if (kb == null) return false;

                _meta.KnowledgeBases.Remove(kb);

                _shardManagers.Remove(kbId);
                _cacheManagers.Remove(kbId);

                string kbDir = Path.Combine(_rootDir, "kbs", kbId);
                try
                {
                    if (Directory.Exists(kbDir))
                        Directory.Delete(kbDir, recursive: true);
                }
                catch (Exception ex)
                {
                    CuteLog.WriteLine($"[KB] 删除知识库目录失败: {ex.Message}");
                }

                SaveMeta();
                CuteLog.WriteLine($"[KB] 删除知识库: {kb.Name} (id={kbId})");
                return true;
            }
        }

        #endregion

        #region 实例获取

        /// <summary>
        /// 判断知识库是否存在（default 始终存在）
        /// </summary>
        public bool KnowledgeBaseExists(string kbId)
        {
            if (kbId == "default") return true;
            lock (_lock)
            {
                return _meta?.KnowledgeBases?.Any(k => k.Id == kbId) == true;
            }
        }

        /// <summary>
        /// 获取指定知识库的分片管理器（不存在时返回 null）
        /// </summary>
        public ShardManager? GetShardManager(string kbId)
        {
            lock (_lock)
            {
                if (_shardManagers.TryGetValue(kbId, out var mgr))
                    return mgr;

                if (kbId != "default" && !KnowledgeBaseExists(kbId))
                    return null;

                string kbDir = GetKBRoot(kbId);
                mgr = new ShardManager(kbDir);
                mgr.Initialize();
                _shardManagers[kbId] = mgr;
                return mgr;
            }
        }

        /// <summary>
        /// 获取指定知识库的缓存管理器（不存在时返回 null）
        /// </summary>
        public QueryCacheManager? GetCacheManager(string kbId)
        {
            lock (_lock)
            {
                if (_cacheManagers.TryGetValue(kbId, out var mgr))
                    return mgr;

                if (kbId != "default" && !KnowledgeBaseExists(kbId))
                    return null;

                string cacheDir = Path.Combine(GetKBRoot(kbId), "cache");
                mgr = new QueryCacheManager(cacheDir);
                _cacheManagers[kbId] = mgr;
                return mgr;
            }
        }

        /// <summary>
        /// 获取知识库根目录
        /// </summary>
        public string GetKBRoot(string kbId)
        {
            if (kbId == "default")
                return _rootDir;
            return Path.Combine(_rootDir, "kbs", kbId);
        }

        /// <summary>
        /// 重新加载指定知识库的实例（清空内存中的 ShardManager/CacheManager 缓存）
        /// 下次 GetShardManager 时会重新从磁盘加载。
        /// 用于 zip 上传覆盖后让服务端丢弃旧的内存索引。
        /// </summary>
        public bool ReloadKnowledgeBase(string kbId)
        {
            lock (_lock)
            {
                bool changed = false;
                if (_shardManagers.Remove(kbId))
                    changed = true;
                if (_cacheManagers.Remove(kbId))
                    changed = true;
                if (changed)
                    CuteLog.WriteLine($"[KB] 已清除知识库 {kbId} 的内存缓存，下次访问时重新加载");
                return changed;
            }
        }

        #endregion

        #region 工具方法

        private static string GenerateKbId(string name)
        {
            string cleaned = string.Join("_", name.Split(
                Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            if (cleaned.Length > 32)
                cleaned = cleaned.Substring(0, 32);
            cleaned = cleaned.Trim();
            if (string.IsNullOrEmpty(cleaned))
                cleaned = "kb_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            return cleaned.ToLowerInvariant();
        }

        #endregion
    }

    #region 数据模型

    public class KBMetaFile
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("knowledge_bases")]
        public List<KBInfo> KnowledgeBases { get; set; } = new();
    }

    public class KBInfo
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("created_at")]
        public string CreatedAt { get; set; } = "";

        [JsonPropertyName("updated_at")]
        public string? UpdatedAt { get; set; }

        [JsonPropertyName("is_default")]
        public bool IsDefault { get; set; }

        // ============ Embedding 指纹（用于换模型时检测冲突）============
        // 首次入库时记录使用的 embedding provider + model + dimension
        // 之后任何写入/查询都会比对指纹，不一致时拒绝或跳过旧数据
        [JsonPropertyName("embedding_provider")]
        public string? EmbeddingProvider { get; set; }

        [JsonPropertyName("embedding_model")]
        public string? EmbeddingModel { get; set; }

        [JsonPropertyName("embedding_dimension")]
        public int? EmbeddingDimension { get; set; }
    }

    #endregion
}
