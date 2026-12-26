using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
//用于配置文件加载
namespace RagSystem.Config
{
    #region 1. 配置数据模型 (对应 config.json 结构)

    public class AppConfig
    {
        [JsonPropertyName("model")]
        public ModelConfig Model { get; set; } = new ModelConfig();

        [JsonPropertyName("service")]
        public ServiceConfig Service { get; set; } = new ServiceConfig();

        [JsonPropertyName("webui")]
        public WebUIConfig WebUI { get; set; } = new WebUIConfig();
    }

    /// <summary>
    /// 模型类配置：嵌入 API、重排序 API 地址及凭证
    /// 支持多种 Provider：ollama / bailian (阿里云百炼 DashScope)
    /// </summary>
    public class ModelConfig
    {
        // ===== 词嵌入模型配置 =====
        [JsonPropertyName("embedding_provider")]
        public string EmbeddingProvider { get; set; } = "ollama";  // ollama / bailian

        [JsonPropertyName("embedding_api_url")]
        public string EmbeddingApiUrl { get; set; } = "http://127.0.0.1:11434/api/embeddings";

        [JsonPropertyName("embedding_api_key")]
        public string EmbeddingApiKey { get; set; } = "";

        [JsonPropertyName("embedding_model_name")]
        public string EmbeddingModelName { get; set; } = "nomic-embed-text";

        // ===== 重排序模型配置 =====
        [JsonPropertyName("rerank_provider")]
        public string RerankProvider { get; set; } = "ollama";  // ollama / bailian

        [JsonPropertyName("rerank_api_url")]
        public string RerankApiUrl { get; set; } = "http://127.0.0.1:11434/api/rerank";

        [JsonPropertyName("rerank_api_key")]
        public string RerankApiKey { get; set; } = "";

        [JsonPropertyName("rerank_model_name")]
        public string RerankModelName { get; set; } = "ms-marco-MiniLM-L-6-v2";
    }

    /// <summary>
    /// 服务类配置：WS端口、备份、分片、检索参数
    /// </summary>
    public class ServiceConfig
    {
        [JsonPropertyName("ws_ip")]
        public string WsIp { get; set; } = "0.0.0.0";

        [JsonPropertyName("ws_port")]
        public int WsPort { get; set; } = 8888;

        [JsonPropertyName("backup_interval_hours")]
        public int BackupIntervalHours { get; set; } = 24; // 备份周期（小时）

        [JsonPropertyName("vector_db_shard_threshold")]
        public int VectorDbShardThreshold { get; set; } = 100000; // 向量库分片阈值（条数）

        [JsonPropertyName("recall_top_k")]
        public int RecallTopK { get; set; } = 5; // 召回条数

        [JsonPropertyName("recall_temperature")]
        public double RecallTemperature { get; set; } = 0.7; // 温度值

        [JsonPropertyName("recall_similarity_threshold")]
        public double RecallSimilarityThreshold { get; set; } = 0.5; // 相似度阈值

        // ===== 文本分块配置 =====
        [JsonPropertyName("chunk_size")]
        public int ChunkSize { get; set; } = 500; // 分块大小（字符数）

        [JsonPropertyName("chunk_overlap")]
        public int ChunkOverlap { get; set; } = 50; // 分块重叠（字符数）

        // ===== Alist 网盘备份配置 =====
        [JsonPropertyName("alist_api_url")]
        public string AlistApiUrl { get; set; } = "http://127.0.0.1:5244/api";

        [JsonPropertyName("alist_token")]
        public string AlistToken { get; set; } = "";

        // 新增：用户名/密码方式自动获取 Token（优先使用 token，为空时按用户名/密码登录）
        [JsonPropertyName("alist_username")]
        public string AlistUsername { get; set; } = "";

        [JsonPropertyName("alist_password")]
        public string AlistPassword { get; set; } = "";

        [JsonPropertyName("alist_backup_storage_name")]
        public string AlistBackupStorageName { get; set; } = "rag_backup";

        [JsonPropertyName("alist_backup_remote_path")]
        public string AlistBackupRemotePath { get; set; } = "/rag_backup";

        [JsonPropertyName("alist_backup_interval_hours")]
        public int AlistBackupIntervalHours { get; set; } = 24;
    }

    /// <summary>
    /// WebUI 配置：开关与外观（v1.1 已删除密码登录设计，不再有 password_hash 字段）
    /// </summary>
    public class WebUIConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true; // 是否开启 WebUI

        [JsonPropertyName("avatar_path")]
        public string AvatarPath { get; set; } = "/assets/avatar.png"; // 头像路径

        [JsonPropertyName("background_path")]
        public string BackgroundPath { get; set; } = ""; // 背景图片路径，空=纯 CSS 样式
    }

    #endregion

    #region 2. 配置管理器 (单例模式)

    public class ConfigManager
    {
        // 单例模式，确保全局唯一
        private static readonly Lazy<ConfigManager> _instance = new Lazy<ConfigManager>(() => new ConfigManager());
        public static ConfigManager Instance => _instance.Value;

        private const string ConfigFileName = "config.json";
        private readonly string _configFilePath;

        /// <summary>
        /// 强类型配置对象，供内部或需要强类型访问的模块使用
        /// </summary>
        public AppConfig Config { get; private set; }

        private ConfigManager()
        {
            // 优先使用宿主指定的环境变量 RAG_CONFIG_PATH；未指定时保持原行为（程序目录下的 config.json）
            var envPath = Environment.GetEnvironmentVariable("RAG_CONFIG_PATH");
            _configFilePath = string.IsNullOrWhiteSpace(envPath)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName)
                : Path.GetFullPath(envPath);
        }

        /// <summary>配置文件完整路径。</summary>
        public string ConfigFilePath => _configFilePath;

        /// <summary>
        /// 初始化配置（主程序启动时第一步调用）
        /// </summary>
        public void Initialize()
        {
            LoadOrCreateConfig();
            SyncToEnvironmentVariables();
        }

        /// <summary>
        /// 读取或生成 config.json
        /// </summary>
        private void LoadOrCreateConfig()
        {
            if (File.Exists(_configFilePath))
            {
                try
                {
                    string json = File.ReadAllText(_configFilePath);
                    Config = JsonSerializer.Deserialize<AppConfig>(json);
                    RagLog.WriteLine("[Config] 成功读取本地配置文件 config.json");
                    
                    // 验证并修复配置（处理旧版本配置文件缺少新字段的情况）
                    ValidateAndFixConfig();
                }
                catch (Exception ex)
                {
                    RagLog.WriteLine($"[Config] 配置文件解析失败: {ex.Message}，将重置为默认配置。");
                    Config = new AppConfig();
                    SaveConfig();
                }
            }
            else
            {
                RagLog.WriteLine("[Config] 未找到 config.json，正在生成默认配置文件...");
                Config = new AppConfig();
                SaveConfig();
            }
        }

        /// <summary>
        /// 验证配置文件完整性，自动补充缺失字段
        /// 用于处理旧版本配置文件缺少新增字段的情况
        /// </summary>
        private void ValidateAndFixConfig()
        {
            bool needSave = false;
            var defaultConfig = new AppConfig();

            // 读取原始 JSON 来检测缺失的字段
            string json = File.ReadAllText(_configFilePath);
            var rawDoc = JsonDocument.Parse(json);
            var root = rawDoc.RootElement;

            // 检查是否有 model 节点
            if (!root.TryGetProperty("model", out var modelNode))
            {
                RagLog.WriteLine("[Config] 检测到缺少 model 配置节，使用默认值");
                Config.Model = defaultConfig.Model;
                needSave = true;
            }
            else
            {
                // 词嵌入配置验证 - 检查原始 JSON 中是否包含字段
                if (!modelNode.TryGetProperty("embedding_provider", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 embedding_provider 字段，使用默认值: ollama");
                    Config.Model.EmbeddingProvider = defaultConfig.Model.EmbeddingProvider;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("embedding_api_url", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 embedding_api_url 字段，使用默认值");
                    Config.Model.EmbeddingApiUrl = defaultConfig.Model.EmbeddingApiUrl;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("embedding_api_key", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 embedding_api_key 字段，使用默认值: 空");
                    Config.Model.EmbeddingApiKey = "";
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("embedding_model_name", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 embedding_model_name 字段，使用默认值: nomic-embed-text");
                    Config.Model.EmbeddingModelName = defaultConfig.Model.EmbeddingModelName;
                    needSave = true;
                }

                // 重排序配置验证
                if (!modelNode.TryGetProperty("rerank_provider", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 rerank_provider 字段，使用默认值: ollama");
                    Config.Model.RerankProvider = defaultConfig.Model.RerankProvider;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("rerank_api_url", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 rerank_api_url 字段，使用默认值");
                    Config.Model.RerankApiUrl = defaultConfig.Model.RerankApiUrl;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("rerank_api_key", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 rerank_api_key 字段，使用默认值: 空");
                    Config.Model.RerankApiKey = "";
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("rerank_model_name", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 rerank_model_name 字段，使用默认值: ms-marco-MiniLM-L-6-v2");
                    Config.Model.RerankModelName = defaultConfig.Model.RerankModelName;
                    needSave = true;
                }
            }

            // 验证 Service 配置
            if (!root.TryGetProperty("service", out var serviceNode))
            {
                RagLog.WriteLine("[Config] 检测到缺少 service 配置节，使用默认值");
                Config.Service = defaultConfig.Service;
                needSave = true;
            }
            else
            {
                // 分块配置验证
                if (!serviceNode.TryGetProperty("chunk_size", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 chunk_size 字段，使用默认值: 500");
                    Config.Service.ChunkSize = defaultConfig.Service.ChunkSize;
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("chunk_overlap", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 chunk_overlap 字段，使用默认值: 50");
                    Config.Service.ChunkOverlap = defaultConfig.Service.ChunkOverlap;
                    needSave = true;
                }

                // Alist 备份配置验证
                if (!serviceNode.TryGetProperty("alist_api_url", out _))
                {
                    RagLog.WriteLine("[Config] 检测到缺少 alist_api_url 字段，使用默认值");
                    Config.Service.AlistApiUrl = defaultConfig.Service.AlistApiUrl;
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("alist_token", out _))
                {
                    Config.Service.AlistToken = "";
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("alist_username", out _))
                {
                    Config.Service.AlistUsername = "";
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("alist_password", out _))
                {
                    Config.Service.AlistPassword = "";
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("alist_backup_storage_name", out _))
                {
                    Config.Service.AlistBackupStorageName = defaultConfig.Service.AlistBackupStorageName;
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("alist_backup_remote_path", out _))
                {
                    Config.Service.AlistBackupRemotePath = defaultConfig.Service.AlistBackupRemotePath;
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("alist_backup_interval_hours", out _))
                {
                    Config.Service.AlistBackupIntervalHours = defaultConfig.Service.AlistBackupIntervalHours;
                    needSave = true;
                }
            }

            // 如果有任何修复，保存配置文件
            if (needSave)
            {
                RagLog.WriteLine("[Config] 配置文件已自动修复并补充缺失字段");
                SaveConfig();
            }
            else
            {
                RagLog.WriteLine("[Config] 配置文件完整性验证通过");
            }
        }

        /// <summary>
        /// 序列化并保存配置到本地
        /// </summary>
        private void SaveConfig()
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = true, // 格式化缩进，方便人工修改
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping // 防止中文被转义
            };
            string json = JsonSerializer.Serialize(Config, options);
            File.WriteAllText(_configFilePath, json);
            RagLog.WriteLine($"[Config] 配置文件已生成/更新至: {_configFilePath}");
        }

        /// <summary>
        /// 公共接口：保存配置到文件（供 WebUI API 调用）
        /// </summary>
        public void SaveConfigPublic()
        {
            SaveConfig();
            SyncToEnvironmentVariables();
        }

        /// <summary>
        /// 通过前端传来的 JSON 更新配置并保存
        /// 支持三种格式：
        /// 1) {"model":{"embedding_provider":"..."},"service":{"ws_port":8888}} —— 完整分组格式（直接 snake_case 字段名）
        /// 2) {"env_config":{"RAG_EMBEDDING_PROVIDER":"...","RAG_WS_PORT":"8888"}} —— 扁平 RAG_* 环境变量名
        /// 3) {"embedding_provider":"...","ws_port":8888} —— 扁平 snake_case（自动归类到 model / service）
        /// </summary>
        public string UpdateAndSaveConfig(string updateJson)
        {
            try
            {
                // 用 JsonDocument 解析传入的更新数据
                using var doc = JsonDocument.Parse(updateJson);
                var root = doc.RootElement;
                var defaults = new AppConfig();
                int updatedCount = 0;

                // ===== 格式 2：env_config 扁平 RAG_* 环境变量名 =====
                if (root.TryGetProperty("env_config", out var envCfg) && envCfg.ValueKind == JsonValueKind.Object)
                {
                    updatedCount += ApplyEnvConfigMap(envCfg);
                }
                else
                {
                    // ===== 格式 1 & 3：分组或扁平 snake_case 字段名 =====
                    updatedCount += ApplyConfigMap(root);
                }

                // 保存并同步
                SaveConfig();
                SyncToEnvironmentVariables();

                return $"配置更新成功，共更新 {updatedCount} 个字段";
            }
            catch (Exception ex)
            {
                return $"配置更新失败: {ex.Message}";
            }
        }

        /// <summary>
        /// 处理 env_config 扁平 RAG_* 环境变量映射。
        /// 例：{"RAG_EMBEDDING_PROVIDER":"ollama","RAG_WS_PORT":"8888"}
        /// 内部根据 GetEnvDescriptions() 的 key → group 关系自动归类到 model/service/webui 分组。
        /// </summary>
        private int ApplyEnvConfigMap(JsonElement envCfg)
        {
            int count = 0;
            // 用反射或 GetEnvDescriptions 查每个 key 属于哪个分组 + 真实属性名
            // 这里采用 RAG_KEY 名称本身的约定：前缀 RAG_MODEL_* 归 model，RAG_* 其它（除 WEBUI）归 service
            // 而真实属性名 = 把 RAG_ 去掉、剩余部分转 snake_case
            foreach (var prop in envCfg.EnumerateObject())
            {
                string ragKey = prop.Name;
                if (!ragKey.StartsWith("RAG_", StringComparison.OrdinalIgnoreCase)) continue;

                string stripped = ragKey.Substring(4); // 去掉 RAG_

                // 判断分组
                string group = "service";
                string lower = stripped.ToLowerInvariant();
                if (lower.StartsWith("embedding_") || lower.StartsWith("rerank_"))
                    group = "model";
                else if (lower == "enabled" || lower.StartsWith("webui_") || lower.Contains("avatar") || lower.Contains("background"))
                    group = "webui";

                // 转回 snake_case 属性名（已经是的就直接用）
                string snakeKey = stripped.ToLowerInvariant();

                if (ApplySingleField(group, snakeKey, CoerceValue(snakeKey, prop.Value))) count++;
            }
            return count;
        }

        /// <summary>
        /// 处理格式 1（分组）或格式 3（扁平）snake_case 字段映射
        /// </summary>
        private int ApplyConfigMap(JsonElement root)
        {
            int count = 0;

            // 格式 3：扁平字段名（无 model/service 分组）—— 自动归类
            bool hasGroup = root.TryGetProperty("model", out _) || root.TryGetProperty("service", out _);
            if (!hasGroup)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    string key = prop.Name;
                    // 跳过控制字段
                    if (key == "env_config" || key == "webui") continue;

                    string group = "service";
                    if (key.StartsWith("embedding_") || key.StartsWith("rerank_"))
                        group = "model";
                    else if (key == "enabled" || key.StartsWith("webui_") || key.Contains("avatar") || key.Contains("background"))
                        group = "webui";

                    if (ApplySingleField(group, key, prop.Value)) count++;
                }
                return count;
            }

            // 格式 1：分组结构
            // 更新 model 部分
            if (root.TryGetProperty("model", out var modelNode))
            {
                if (modelNode.TryGetProperty("embedding_provider", out var v))
                { Config.Model.EmbeddingProvider = v.GetString() ?? Config.Model.EmbeddingProvider; count++; }

                if (modelNode.TryGetProperty("embedding_api_url", out v))
                { Config.Model.EmbeddingApiUrl = v.GetString() ?? Config.Model.EmbeddingApiUrl; count++; }

                if (modelNode.TryGetProperty("embedding_api_key", out v))
                { Config.Model.EmbeddingApiKey = v.GetString() ?? Config.Model.EmbeddingApiKey; count++; }

                if (modelNode.TryGetProperty("embedding_model_name", out v))
                { Config.Model.EmbeddingModelName = v.GetString() ?? Config.Model.EmbeddingModelName; count++; }

                if (modelNode.TryGetProperty("rerank_provider", out v))
                { Config.Model.RerankProvider = v.GetString() ?? Config.Model.RerankProvider; count++; }

                if (modelNode.TryGetProperty("rerank_api_url", out v))
                { Config.Model.RerankApiUrl = v.GetString() ?? Config.Model.RerankApiUrl; count++; }

                if (modelNode.TryGetProperty("rerank_api_key", out v))
                { Config.Model.RerankApiKey = v.GetString() ?? Config.Model.RerankApiKey; count++; }

                if (modelNode.TryGetProperty("rerank_model_name", out v))
                { Config.Model.RerankModelName = v.GetString() ?? Config.Model.RerankModelName; count++; }
            }

            // 更新 service 部分
            if (root.TryGetProperty("service", out var serviceNode))
            {
                if (serviceNode.TryGetProperty("ws_ip", out var v))
                { Config.Service.WsIp = v.GetString() ?? Config.Service.WsIp; count++; }

                if (serviceNode.TryGetProperty("ws_port", out v))
                { Config.Service.WsPort = v.GetInt32(); count++; }

                if (serviceNode.TryGetProperty("backup_interval_hours", out v))
                { Config.Service.BackupIntervalHours = v.GetInt32(); count++; }

                if (serviceNode.TryGetProperty("vector_db_shard_threshold", out v))
                { Config.Service.VectorDbShardThreshold = v.GetInt32(); count++; }

                if (serviceNode.TryGetProperty("recall_top_k", out v))
                { Config.Service.RecallTopK = v.GetInt32(); count++; }

                if (serviceNode.TryGetProperty("recall_temperature", out v))
                { Config.Service.RecallTemperature = v.GetDouble(); count++; }

                if (serviceNode.TryGetProperty("recall_similarity_threshold", out v))
                { Config.Service.RecallSimilarityThreshold = v.GetDouble(); count++; }

                if (serviceNode.TryGetProperty("chunk_size", out v))
                { Config.Service.ChunkSize = v.GetInt32(); count++; }

                if (serviceNode.TryGetProperty("chunk_overlap", out v))
                { Config.Service.ChunkOverlap = v.GetInt32(); count++; }

                // Alist 备份配置
                if (serviceNode.TryGetProperty("alist_api_url", out v))
                { Config.Service.AlistApiUrl = v.GetString() ?? Config.Service.AlistApiUrl; count++; }
                if (serviceNode.TryGetProperty("alist_token", out v))
                { Config.Service.AlistToken = v.GetString() ?? Config.Service.AlistToken; count++; }

                if (serviceNode.TryGetProperty("alist_username", out v))
                { Config.Service.AlistUsername = v.GetString() ?? Config.Service.AlistUsername; count++; }

                if (serviceNode.TryGetProperty("alist_password", out v))
                { Config.Service.AlistPassword = v.GetString() ?? Config.Service.AlistPassword; count++; }
                if (serviceNode.TryGetProperty("alist_backup_storage_name", out v))
                { Config.Service.AlistBackupStorageName = v.GetString() ?? Config.Service.AlistBackupStorageName; count++; }
                if (serviceNode.TryGetProperty("alist_backup_remote_path", out v))
                { Config.Service.AlistBackupRemotePath = v.GetString() ?? Config.Service.AlistBackupRemotePath; count++; }
                if (serviceNode.TryGetProperty("alist_backup_interval_hours", out v))
                { Config.Service.AlistBackupIntervalHours = v.GetInt32(); count++; }
            }

            return count;
        }

        /// <summary>
        /// 单字段赋值（按 group 归类、snake_key 匹配 C# 属性）。
        /// 返回 true 表示赋值成功。
        /// </summary>
        private bool ApplySingleField(string group, string snakeKey, JsonElement value)
        {
            try
            {
                if (group == "model")
                {
                    switch (snakeKey)
                    {
                        case "embedding_provider": Config.Model.EmbeddingProvider = value.GetString() ?? Config.Model.EmbeddingProvider; return true;
                        case "embedding_api_url": Config.Model.EmbeddingApiUrl = value.GetString() ?? Config.Model.EmbeddingApiUrl; return true;
                        case "embedding_api_key": Config.Model.EmbeddingApiKey = value.GetString() ?? Config.Model.EmbeddingApiKey; return true;
                        case "embedding_model_name": Config.Model.EmbeddingModelName = value.GetString() ?? Config.Model.EmbeddingModelName; return true;
                        case "rerank_provider": Config.Model.RerankProvider = value.GetString() ?? Config.Model.RerankProvider; return true;
                        case "rerank_api_url": Config.Model.RerankApiUrl = value.GetString() ?? Config.Model.RerankApiUrl; return true;
                        case "rerank_api_key": Config.Model.RerankApiKey = value.GetString() ?? Config.Model.RerankApiKey; return true;
                        case "rerank_model_name": Config.Model.RerankModelName = value.GetString() ?? Config.Model.RerankModelName; return true;
                    }
                }
                else if (group == "service")
                {
                    switch (snakeKey)
                    {
                        case "ws_ip": Config.Service.WsIp = value.GetString() ?? Config.Service.WsIp; return true;
                        case "ws_port": Config.Service.WsPort = value.GetInt32(); return true;
                        case "backup_interval_hours": Config.Service.BackupIntervalHours = value.GetInt32(); return true;
                        case "vector_db_shard_threshold": Config.Service.VectorDbShardThreshold = value.GetInt32(); return true;
                        case "recall_top_k": Config.Service.RecallTopK = value.GetInt32(); return true;
                        case "recall_temperature": Config.Service.RecallTemperature = value.GetDouble(); return true;
                        case "recall_similarity_threshold": Config.Service.RecallSimilarityThreshold = value.GetDouble(); return true;
                        case "chunk_size": Config.Service.ChunkSize = value.GetInt32(); return true;
                        case "chunk_overlap": Config.Service.ChunkOverlap = value.GetInt32(); return true;
                        case "alist_api_url": Config.Service.AlistApiUrl = value.GetString() ?? Config.Service.AlistApiUrl; return true;
                        case "alist_token": Config.Service.AlistToken = value.GetString() ?? Config.Service.AlistToken; return true;
                        case "alist_username": Config.Service.AlistUsername = value.GetString() ?? Config.Service.AlistUsername; return true;
                        case "alist_password": Config.Service.AlistPassword = value.GetString() ?? Config.Service.AlistPassword; return true;
                        case "alist_backup_storage_name": Config.Service.AlistBackupStorageName = value.GetString() ?? Config.Service.AlistBackupStorageName; return true;
                        case "alist_backup_remote_path": Config.Service.AlistBackupRemotePath = value.GetString() ?? Config.Service.AlistBackupRemotePath; return true;
                        case "alist_backup_interval_hours": Config.Service.AlistBackupIntervalHours = value.GetInt32(); return true;
                    }
                }
                else if (group == "webui")
                {
                    // webui 分组只保留开关（v1.1 已删除密码登录）
                    if (snakeKey == "enabled")
                    {
                        Config.WebUI.Enabled = value.GetBoolean();
                        return true;
                    }
                }
            }
            catch
            {
                // 单个字段解析失败不影响其他字段
            }
            return false;
        }

        /// <summary>
        /// 类型强制转换：env_config 路径下，prop.Value 通常是字符串，
        /// 但 int/double 字段需要真实类型才能 GetInt32/GetDouble 成功。
        /// 这里按字段名映射真实类型，构造一个转换后的 JsonElement 返回。
        /// </summary>
        private static JsonElement CoerceValue(string snakeKey, JsonElement src)
        {
            // 已是数字/布尔/对象 → 直接返回
            if (src.ValueKind != JsonValueKind.String) return src;

            string s = src.GetString() ?? "";
            // 已知 int 字段
            var intFields = new HashSet<string>(StringComparer.Ordinal) {
                "ws_port", "backup_interval_hours", "vector_db_shard_threshold",
                "recall_top_k", "chunk_size", "chunk_overlap", "alist_backup_interval_hours"
            };
            // 已知 double 字段
            var dblFields = new HashSet<string>(StringComparer.Ordinal) {
                "recall_temperature", "recall_similarity_threshold"
            };
            // 已知 bool 字段
            var boolFields = new HashSet<string>(StringComparer.Ordinal) {
                "enabled"
            };

            try
            {
                if (intFields.Contains(snakeKey) && int.TryParse(s, out var iv))
                    return JsonDocument.Parse(iv.ToString()).RootElement.Clone();
                if (dblFields.Contains(snakeKey) && double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var dv))
                    return JsonDocument.Parse(dv.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement.Clone();
                if (boolFields.Contains(snakeKey) && bool.TryParse(s, out var bv))
                    return JsonDocument.Parse(bv ? "true" : "false").RootElement.Clone();
            }
            catch { }
            return src;  // 其它字段或解析失败，原样返回
        }

        /// <summary>
        /// 将关键参数统一存入内置环境变量，全模块共享读取
        /// </summary>
        private void SyncToEnvironmentVariables()
        {
            // 词嵌入模型环境变量
            SetEnv("RAG_EMBEDDING_PROVIDER", Config.Model.EmbeddingProvider);
            SetEnv("RAG_EMBEDDING_API_URL", Config.Model.EmbeddingApiUrl);
            SetEnv("RAG_EMBEDDING_API_KEY", Config.Model.EmbeddingApiKey);
            SetEnv("RAG_EMBEDDING_MODEL_NAME", Config.Model.EmbeddingModelName);

            // 重排序模型环境变量
            SetEnv("RAG_RERANK_PROVIDER", Config.Model.RerankProvider);
            SetEnv("RAG_RERANK_API_URL", Config.Model.RerankApiUrl);
            SetEnv("RAG_RERANK_API_KEY", Config.Model.RerankApiKey);
            SetEnv("RAG_RERANK_MODEL_NAME", Config.Model.RerankModelName);

            // 服务类环境变量
            SetEnv("RAG_WS_IP", Config.Service.WsIp);
            SetEnv("RAG_WS_PORT", Config.Service.WsPort.ToString());
            SetEnv("RAG_BACKUP_INTERVAL_HOURS", Config.Service.BackupIntervalHours.ToString());
            SetEnv("RAG_VECTOR_DB_SHARD_THRESHOLD", Config.Service.VectorDbShardThreshold.ToString());
            SetEnv("RAG_RECALL_TOP_K", Config.Service.RecallTopK.ToString());
            SetEnv("RAG_RECALL_TEMPERATURE", Config.Service.RecallTemperature.ToString());
            SetEnv("RAG_RECALL_SIMILARITY_THRESHOLD", Config.Service.RecallSimilarityThreshold.ToString());
            SetEnv("RAG_CHUNK_SIZE", Config.Service.ChunkSize.ToString());
            SetEnv("RAG_CHUNK_OVERLAP", Config.Service.ChunkOverlap.ToString());

            // Alist 备份配置
            SetEnv("RAG_ALIST_API_URL", Config.Service.AlistApiUrl);
            SetEnv("RAG_ALIST_TOKEN", Config.Service.AlistToken);
            SetEnv("RAG_ALIST_USERNAME", Config.Service.AlistUsername);
            SetEnv("RAG_ALIST_PASSWORD", Config.Service.AlistPassword);
            SetEnv("RAG_ALIST_BACKUP_STORAGE_NAME", Config.Service.AlistBackupStorageName);
            SetEnv("RAG_ALIST_BACKUP_REMOTE_PATH", Config.Service.AlistBackupRemotePath);
            SetEnv("RAG_ALIST_BACKUP_INTERVAL_HOURS", Config.Service.AlistBackupIntervalHours.ToString());

            RagLog.WriteLine("[Config] 核心运行参数已同步至内置环境变量，全模块可共享读取。");
            RagLog.WriteLine($"[Config] 词嵌入: provider={Config.Model.EmbeddingProvider}, model={Config.Model.EmbeddingModelName}");
            RagLog.WriteLine($"[Config] 重排序: provider={Config.Model.RerankProvider}, model={Config.Model.RerankModelName}");
            RagLog.WriteLine($"[Config] 分块: chunk_size={Config.Service.ChunkSize}, chunk_overlap={Config.Service.ChunkOverlap}");
        }

        private void SetEnv(string key, string value)
        {
            // 存入当前进程的环境变量中
            Environment.SetEnvironmentVariable(key, value, EnvironmentVariableTarget.Process);
        }

        /// <summary>
        /// 全局获取环境变量的快捷方法（其他模块调用此方法获取配置）
        /// </summary>
        public static string GetEnv(string key, string defaultValue = "")
        {
            return Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.Process) ?? defaultValue;
        }

        /// <summary>
        /// 获取整型环境变量的快捷方法
        /// </summary>
        public static int GetEnvInt(string key, int defaultValue = 0)
        {
            var val = GetEnv(key);
            return int.TryParse(val, out int result) ? result : defaultValue;
        }

        /// <summary>
        /// 获取双精度浮点型环境变量的快捷方法
        /// </summary>
        public static double GetEnvDouble(string key, double defaultValue = 0.0)
        {
            var val = GetEnv(key);
            return double.TryParse(val, out double result) ? result : defaultValue;
        }

        public static string GetEnvString(string key, string defaultValue = "")
        {
            var val = GetEnv(key);
            return string.IsNullOrEmpty(val) ? defaultValue : val;
        }

        /// <summary>
        /// 设置进程内环境变量（仅影响当前进程，不写磁盘）
        /// 用于端口冲突自动回退后同步端口号到内存
        /// </summary>
        public static void SetProcessEnv(string key, string value)
        {
            Environment.SetEnvironmentVariable(key, value, EnvironmentVariableTarget.Process);
        }
    }

    #endregion
}
