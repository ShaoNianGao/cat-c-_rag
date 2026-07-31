using System;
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
    /// WebUI 配置：开关、认证、外观
    /// </summary>
    public class WebUIConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true; // 是否开启 WebUI

        [JsonPropertyName("password_hash")]
        public string PasswordHash { get; set; } = ""; // SHA256 哈希密码，空=首次未设置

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
            // 确保跨平台（Windows/Linux）路径兼容
            _configFilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName);
        }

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
                    Console.WriteLine("[Config] 成功读取本地配置文件 config.json");
                    
                    // 验证并修复配置（处理旧版本配置文件缺少新字段的情况）
                    ValidateAndFixConfig();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Config] 配置文件解析失败: {ex.Message}，将重置为默认配置。");
                    Config = new AppConfig();
                    SaveConfig();
                }
            }
            else
            {
                Console.WriteLine("[Config] 未找到 config.json，正在生成默认配置文件...");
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
                Console.WriteLine("[Config] 检测到缺少 model 配置节，使用默认值");
                Config.Model = defaultConfig.Model;
                needSave = true;
            }
            else
            {
                // 词嵌入配置验证 - 检查原始 JSON 中是否包含字段
                if (!modelNode.TryGetProperty("embedding_provider", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 embedding_provider 字段，使用默认值: ollama");
                    Config.Model.EmbeddingProvider = defaultConfig.Model.EmbeddingProvider;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("embedding_api_url", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 embedding_api_url 字段，使用默认值");
                    Config.Model.EmbeddingApiUrl = defaultConfig.Model.EmbeddingApiUrl;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("embedding_api_key", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 embedding_api_key 字段，使用默认值: 空");
                    Config.Model.EmbeddingApiKey = "";
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("embedding_model_name", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 embedding_model_name 字段，使用默认值: nomic-embed-text");
                    Config.Model.EmbeddingModelName = defaultConfig.Model.EmbeddingModelName;
                    needSave = true;
                }

                // 重排序配置验证
                if (!modelNode.TryGetProperty("rerank_provider", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 rerank_provider 字段，使用默认值: ollama");
                    Config.Model.RerankProvider = defaultConfig.Model.RerankProvider;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("rerank_api_url", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 rerank_api_url 字段，使用默认值");
                    Config.Model.RerankApiUrl = defaultConfig.Model.RerankApiUrl;
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("rerank_api_key", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 rerank_api_key 字段，使用默认值: 空");
                    Config.Model.RerankApiKey = "";
                    needSave = true;
                }
                if (!modelNode.TryGetProperty("rerank_model_name", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 rerank_model_name 字段，使用默认值: ms-marco-MiniLM-L-6-v2");
                    Config.Model.RerankModelName = defaultConfig.Model.RerankModelName;
                    needSave = true;
                }
            }

            // 验证 Service 配置
            if (!root.TryGetProperty("service", out var serviceNode))
            {
                Console.WriteLine("[Config] 检测到缺少 service 配置节，使用默认值");
                Config.Service = defaultConfig.Service;
                needSave = true;
            }
            else
            {
                // 分块配置验证
                if (!serviceNode.TryGetProperty("chunk_size", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 chunk_size 字段，使用默认值: 500");
                    Config.Service.ChunkSize = defaultConfig.Service.ChunkSize;
                    needSave = true;
                }
                if (!serviceNode.TryGetProperty("chunk_overlap", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 chunk_overlap 字段，使用默认值: 50");
                    Config.Service.ChunkOverlap = defaultConfig.Service.ChunkOverlap;
                    needSave = true;
                }

                // Alist 备份配置验证
                if (!serviceNode.TryGetProperty("alist_api_url", out _))
                {
                    Console.WriteLine("[Config] 检测到缺少 alist_api_url 字段，使用默认值");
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
                Console.WriteLine("[Config] 配置文件已自动修复并补充缺失字段");
                SaveConfig();
            }
            else
            {
                Console.WriteLine("[Config] 配置文件完整性验证通过");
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
            Console.WriteLine($"[Config] 配置文件已生成/更新至: {_configFilePath}");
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
        /// 支持部分更新：只覆盖 JSON 中存在的的字段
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

                // 更新 model 部分
                if (root.TryGetProperty("model", out var modelNode))
                {
                    if (modelNode.TryGetProperty("embedding_provider", out var v))
                    { Config.Model.EmbeddingProvider = v.GetString() ?? Config.Model.EmbeddingProvider; updatedCount++; }

                    if (modelNode.TryGetProperty("embedding_api_url", out v))
                    { Config.Model.EmbeddingApiUrl = v.GetString() ?? Config.Model.EmbeddingApiUrl; updatedCount++; }

                    if (modelNode.TryGetProperty("embedding_api_key", out v))
                    { Config.Model.EmbeddingApiKey = v.GetString() ?? Config.Model.EmbeddingApiKey; updatedCount++; }

                    if (modelNode.TryGetProperty("embedding_model_name", out v))
                    { Config.Model.EmbeddingModelName = v.GetString() ?? Config.Model.EmbeddingModelName; updatedCount++; }

                    if (modelNode.TryGetProperty("rerank_provider", out v))
                    { Config.Model.RerankProvider = v.GetString() ?? Config.Model.RerankProvider; updatedCount++; }

                    if (modelNode.TryGetProperty("rerank_api_url", out v))
                    { Config.Model.RerankApiUrl = v.GetString() ?? Config.Model.RerankApiUrl; updatedCount++; }

                    if (modelNode.TryGetProperty("rerank_api_key", out v))
                    { Config.Model.RerankApiKey = v.GetString() ?? Config.Model.RerankApiKey; updatedCount++; }

                    if (modelNode.TryGetProperty("rerank_model_name", out v))
                    { Config.Model.RerankModelName = v.GetString() ?? Config.Model.RerankModelName; updatedCount++; }
                }

                // 更新 service 部分
                if (root.TryGetProperty("service", out var serviceNode))
                {
                    if (serviceNode.TryGetProperty("ws_ip", out var v))
                    { Config.Service.WsIp = v.GetString() ?? Config.Service.WsIp; updatedCount++; }

                    if (serviceNode.TryGetProperty("ws_port", out v))
                    { Config.Service.WsPort = v.GetInt32(); updatedCount++; }

                    if (serviceNode.TryGetProperty("backup_interval_hours", out v))
                    { Config.Service.BackupIntervalHours = v.GetInt32(); updatedCount++; }

                    if (serviceNode.TryGetProperty("vector_db_shard_threshold", out v))
                    { Config.Service.VectorDbShardThreshold = v.GetInt32(); updatedCount++; }

                    if (serviceNode.TryGetProperty("recall_top_k", out v))
                    { Config.Service.RecallTopK = v.GetInt32(); updatedCount++; }

                    if (serviceNode.TryGetProperty("recall_temperature", out v))
                    { Config.Service.RecallTemperature = v.GetDouble(); updatedCount++; }

                    if (serviceNode.TryGetProperty("recall_similarity_threshold", out v))
                    { Config.Service.RecallSimilarityThreshold = v.GetDouble(); updatedCount++; }

                    if (serviceNode.TryGetProperty("chunk_size", out v))
                    { Config.Service.ChunkSize = v.GetInt32(); updatedCount++; }

                    if (serviceNode.TryGetProperty("chunk_overlap", out v))
                    { Config.Service.ChunkOverlap = v.GetInt32(); updatedCount++; }

                    // Alist 备份配置
                    if (serviceNode.TryGetProperty("alist_api_url", out v))
                    { Config.Service.AlistApiUrl = v.GetString() ?? Config.Service.AlistApiUrl; updatedCount++; }
                    if (serviceNode.TryGetProperty("alist_token", out v))
                    { Config.Service.AlistToken = v.GetString() ?? Config.Service.AlistToken; updatedCount++; }

                    if (serviceNode.TryGetProperty("alist_username", out v))
                    { Config.Service.AlistUsername = v.GetString() ?? Config.Service.AlistUsername; updatedCount++; }

                    if (serviceNode.TryGetProperty("alist_password", out v))
                    { Config.Service.AlistPassword = v.GetString() ?? Config.Service.AlistPassword; updatedCount++; }
                    if (serviceNode.TryGetProperty("alist_backup_storage_name", out v))
                    { Config.Service.AlistBackupStorageName = v.GetString() ?? Config.Service.AlistBackupStorageName; updatedCount++; }
                    if (serviceNode.TryGetProperty("alist_backup_remote_path", out v))
                    { Config.Service.AlistBackupRemotePath = v.GetString() ?? Config.Service.AlistBackupRemotePath; updatedCount++; }
                    if (serviceNode.TryGetProperty("alist_backup_interval_hours", out v))
                    { Config.Service.AlistBackupIntervalHours = v.GetInt32(); updatedCount++; }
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

            Console.WriteLine("[Config] 核心运行参数已同步至内置环境变量，全模块可共享读取。");
            Console.WriteLine($"[Config] 词嵌入: provider={Config.Model.EmbeddingProvider}, model={Config.Model.EmbeddingModelName}");
            Console.WriteLine($"[Config] 重排序: provider={Config.Model.RerankProvider}, model={Config.Model.RerankModelName}");
            Console.WriteLine($"[Config] 分块: chunk_size={Config.Service.ChunkSize}, chunk_overlap={Config.Service.ChunkOverlap}");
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
    }

    #endregion
}
