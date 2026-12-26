#nullable enable
using System;
using System.IO;
using System.Text;

namespace RagSystem
{
    /// <summary>
    /// RAG 默认配置文件生成器。
    /// 功能描述：首次运行时生成一份可用的 config.json——嵌入接口沿用 cat_rag 默认值（本地 Ollama），
    /// 重排序接口默认留空（未配置，检索时自动降级并明确提示）。独立程序与 Dream EDA 共用这一份默认配置，
    /// 避免两处各写一份、默认值不一致。文件已存在时不做任何修改。
    /// </summary>
    public static class RagDefaultConfig
    {
        /// <summary>默认配置 JSON 文本。</summary>
        public const string DefaultJson = """
            {
              "model": {
                "embedding_provider": "ollama",
                "embedding_api_url": "http://127.0.0.1:11434/api/embeddings",
                "embedding_api_key": "",
                "embedding_model_name": "nomic-embed-text",
                "rerank_provider": "",
                "rerank_api_url": "",
                "rerank_api_key": "",
                "rerank_model_name": ""
              },
              "service": {
                "ws_ip": "127.0.0.1",
                "ws_port": 8888,
                "backup_interval_hours": 24,
                "vector_db_shard_threshold": 100000,
                "recall_top_k": 5,
                "recall_temperature": 0.7,
                "recall_similarity_threshold": 0.5,
                "chunk_size": 500,
                "chunk_overlap": 50,
                "alist_api_url": "http://127.0.0.1:5244/api",
                "alist_token": "",
                "alist_username": "",
                "alist_password": "",
                "alist_backup_storage_name": "rag_backup",
                "alist_backup_remote_path": "/rag_backup",
                "alist_backup_interval_hours": 24
              },
              "webui": {
                "enabled": true,
                "avatar_path": "",
                "background_path": ""
              }
            }
            """;

        /// <summary>
        /// 确保配置文件存在。
        /// 功能描述：文件不存在时创建（UTF-8 无 BOM，必要时创建所在目录）；已存在时直接返回，不覆盖用户配置。
        /// </summary>
        /// <param name="configPath">配置文件完整路径。</param>
        /// <returns>新建返回 true；文件已存在返回 false。</returns>
        public static bool EnsureFile(string configPath)
        {
            if (File.Exists(configPath))
            {
                return false;
            }

            var directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(configPath, DefaultJson, new UTF8Encoding(false));
            return true;
        }
    }
}
