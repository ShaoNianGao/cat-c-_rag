#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using RagSystem.Config;

namespace RagSystem.Rerank
{
    /// <summary>
    /// 重排序接口未配置异常。
    /// 功能描述：当 provider / 地址 / 密钥 / 模型名缺失时抛出，调用方据此优雅降级（保留向量相似度排序）并给出明确提示。
    /// </summary>
    public class RerankNotConfiguredException : Exception
    {
        /// <summary>
        /// 构造未配置异常。
        /// 功能描述：携带面向用户的未配置原因。
        /// </summary>
        /// <param name="message">未配置原因。</param>
        public RerankNotConfiguredException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// 重排序模块 - 支持 Ollama 和阿里云百炼 (DashScope)
    /// 负责对召回结果进行精排，提升相关性
    /// </summary>
    public class RerankService
    {
        private static readonly Lazy<RerankService> _instance = new Lazy<RerankService>(() => new RerankService());
        public static RerankService Instance => _instance.Value;

        private readonly HttpClient _httpClient;

        private RerankService()
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(60)
            };
        }

        /// <summary>
        /// 判断重排序接口是否已配置。
        /// 功能描述：provider、API 地址、模型名都必须非空；bailian/openai/siliconflow/cohere 还要求 API Key。
        /// 未配置时给出明确原因，调用方应降级而不是发起必然失败的请求。
        /// </summary>
        /// <param name="reason">未配置时的原因描述；已配置时为空串。</param>
        /// <returns>已配置返回 true。</returns>
        public static bool IsConfigured(out string reason)
        {
            var provider = ConfigManager.GetEnv("RAG_RERANK_PROVIDER", "").Trim().ToLowerInvariant();
            var apiUrl = ConfigManager.GetEnv("RAG_RERANK_API_URL", "").Trim();
            var apiKey = ConfigManager.GetEnv("RAG_RERANK_API_KEY", "").Trim();
            var modelName = ConfigManager.GetEnv("RAG_RERANK_MODEL_NAME", "").Trim();

            if (string.IsNullOrEmpty(provider) || string.IsNullOrEmpty(apiUrl))
            {
                reason = "未配置重排序接口（缺少 rerank_provider 或 rerank_api_url），本次按向量相似度返回";
                return false;
            }

            if (provider is not ("ollama" or "bailian" or "openai" or "siliconflow" or "cohere"))
            {
                reason = $"不支持的重排序 provider：{provider}（支持 ollama / bailian / openai / siliconflow / cohere）";
                return false;
            }

            if (provider != "ollama" && string.IsNullOrEmpty(apiKey))
            {
                reason = $"重排序接口 {provider} 需要 API Key，但未配置 rerank_api_key，本次按向量相似度返回";
                return false;
            }

            if (string.IsNullOrEmpty(modelName))
            {
                reason = "未配置重排序模型名 rerank_model_name，本次按向量相似度返回";
                return false;
            }

            reason = "";
            return true;
        }

        /// <summary>
        /// 测试重排序接口连接
        /// </summary>
        public async Task<RerankTestResult> TestConnectionAsync()
        {
            var provider = ConfigManager.GetEnv("RAG_RERANK_PROVIDER", "ollama");
            var apiUrl = ConfigManager.GetEnv("RAG_RERANK_API_URL");
            var modelName = ConfigManager.GetEnv("RAG_RERANK_MODEL_NAME", "ms-marco-MiniLM-L-6-v2");

            RagLog.WriteLine($"[Rerank] 测试连接: provider={provider}, url={apiUrl}");

            if (!IsConfigured(out var notConfiguredReason))
            {
                return new RerankTestResult
                {
                    Success = false,
                    Provider = provider,
                    ApiUrl = apiUrl,
                    ModelName = modelName,
                    Message = notConfiguredReason
                };
            }

            try
            {
                // 使用简单的测试数据
                var query = "什么是人工智能？";
                var documents = new List<string>
                {
                    "人工智能是计算机科学的一个分支",
                    "今天天气很好",
                    "机器学习是人工智能的核心技术"
                };

                var results = await RerankAsync(query, documents, 3);

                return new RerankTestResult
                {
                    Success = true,
                    Provider = provider,
                    ApiUrl = apiUrl,
                    ModelName = modelName,
                    ResultCount = results.Count,
                    Message = $"连接成功，返回 {results.Count} 条排序结果"
                };
            }
            catch (Exception ex)
            {
                return new RerankTestResult
                {
                    Success = false,
                    Provider = provider,
                    ApiUrl = apiUrl,
                    ModelName = modelName,
                    Message = $"连接失败: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// 对文档列表进行重排序
        /// </summary>
        /// <param name="query">查询文本</param>
        /// <param name="documents">待排序文档列表</param>
        /// <param name="topK">返回前 K 个结果</param>
        /// <returns>排序后的结果列表（按相关性从高到低）</returns>
        /// <exception cref="RerankNotConfiguredException">重排序接口未配置时抛出。</exception>
        public async Task<List<RerankResult>> RerankAsync(string query, List<string> documents, int topK = 5)
        {
            if (!IsConfigured(out var reason))
            {
                throw new RerankNotConfiguredException(reason);
            }

            var provider = ConfigManager.GetEnv("RAG_RERANK_PROVIDER", "ollama");

            return provider.ToLower() switch
            {
                "ollama" => await OllamaRerankAsync(query, documents, topK),
                "bailian" => await BailianRerankAsync(query, documents, topK),
                "openai" or "siliconflow" or "cohere" => await OpenAICompatibleRerankAsync(query, documents, topK),
                _ => throw new NotSupportedException($"不支持的 provider: {provider}")
            };
        }

        /// <summary>
        /// Ollama 重排序接口
        /// 注意：Ollama 原生不支持 rerank，这里调用自定义的 rerank 端点（请求体 {query, documents, top_k}，
        /// 返回 {results:[{index, score}]}）。接口不可用时直接抛出异常，由调用方降级并提示，不再静默改用关键词匹配。
        /// </summary>
        private async Task<List<RerankResult>> OllamaRerankAsync(string query, List<string> documents, int topK)
        {
            var apiUrl = ConfigManager.GetEnv("RAG_RERANK_API_URL");

            var requestBody = new
            {
                query = query,
                documents = documents,
                top_k = topK
            };

            var json = JsonSerializer.Serialize(requestBody);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync(apiUrl, content);
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<OllamaRerankResponse>(responseJson);

            if (result?.Results == null || result.Results.Length == 0)
            {
                throw new Exception("Ollama rerank 端点返回的排序结果为空");
            }

            return result.Results
                .Where(r => r.Index >= 0 && r.Index < documents.Count)
                .OrderByDescending(r => r.Score)
                .Take(topK)
                .Select(r => new RerankResult
                {
                    Index = r.Index,
                    Document = documents[r.Index],
                    Score = r.Score
                })
                .ToList();
        }

        /// <summary>
        /// 阿里云百炼重排序接口
        /// API: POST https://dashscope.aliyuncs.com/api/v1/services/rerank
        /// </summary>
        private async Task<List<RerankResult>> BailianRerankAsync(string query, List<string> documents, int topK)
        {
            var apiUrl = ConfigManager.GetEnv("RAG_RERANK_API_URL");
            var apiKey = ConfigManager.GetEnv("RAG_RERANK_API_KEY");
            var modelName = ConfigManager.GetEnv("RAG_RERANK_MODEL_NAME", "gte-rerank");

            if (string.IsNullOrEmpty(apiKey))
            {
                throw new Exception("阿里云百炼 API Key 未配置");
            }

            var requestBody = new
            {
                model = modelName,
                input = new
                {
                    query = query,
                    documents = documents.ToArray()
                },
                parameters = new
                {
                    top_n = topK,
                    return_documents = true
                }
            };

            var json = JsonSerializer.Serialize(requestBody);
            var request = new HttpRequestMessage(HttpMethod.Post, apiUrl)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Authorization", $"Bearer {apiKey}");

            var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync();
            
            // 调试日志：打印原始响应（截断长文本）
            if (responseJson.Length > 500)
            {
                RagLog.WriteLine($"[Rerank] 响应预览: {responseJson.Substring(0, 500)}...");
            }
            else
            {
                RagLog.WriteLine($"[Rerank] 响应: {responseJson}");
            }

            BailianRerankResponse? result;
            try
            {
                result = JsonSerializer.Deserialize<BailianRerankResponse>(responseJson);
            }
            catch (JsonException ex)
            {
                RagLog.WriteLine($"[Rerank] JSON 解析失败: {ex.Message}");
                RagLog.WriteLine($"[Rerank] 原始响应: {responseJson}");
                throw new Exception($"阿里云百炼响应解析失败: {ex.Message}");
            }

            if (result?.Output?.Results == null || result.Output.Results.Length == 0)
            {
                throw new Exception("阿里云百炼返回的排序结果为空");
            }

            return result.Output.Results
                .OrderByDescending(r => r.RelevanceScore)
                .Take(topK)
                .Select(r => new RerankResult
                {
                    Index = r.Index,
                    Document = r.GetDocumentText(),
                    Score = (float)r.RelevanceScore
                })
                .ToList();
        }

        /// <summary>
        /// OpenAI 兼容的 Rerank 接口
        /// 适配：硅基流动 (SiliconFlow) BAAI/bge-reranker-v2-m3、Cohere、Jina 等所有走 /v1/rerank 协议的服务
        /// API: POST {api_url}  body={model, query, documents, top_n}
        ///      返回 {results:[{index, relevance_score}]}
        /// </summary>
        private async Task<List<RerankResult>> OpenAICompatibleRerankAsync(string query, List<string> documents, int topK)
        {
            var apiUrl = ConfigManager.GetEnv("RAG_RERANK_API_URL");
            var apiKey = ConfigManager.GetEnv("RAG_RERANK_API_KEY");
            var modelName = ConfigManager.GetEnv("RAG_RERANK_MODEL_NAME", "BAAI/bge-reranker-v2-m3");

            if (string.IsNullOrEmpty(apiKey))
            {
                throw new Exception("OpenAI 兼容 Rerank 服务的 API Key 未配置（请设置 RAG_RERANK_API_KEY）");
            }
            if (string.IsNullOrEmpty(apiUrl))
            {
                throw new Exception("OpenAI 兼容 Rerank 服务的 API URL 未配置（请设置 RAG_RERANK_API_URL，如 https://api.siliconflow.cn/v1/rerank）");
            }

            var requestBody = new
            {
                model = modelName,
                query = query,
                documents = documents.ToArray(),
                top_n = topK,
                return_documents = false
            };

            var json = JsonSerializer.Serialize(requestBody);
            var request = new HttpRequestMessage(HttpMethod.Post, apiUrl)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("Authorization", $"Bearer {apiKey}");

            var response = await _httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync();
            OpenAIRerankResponse? result;
            try
            {
                result = JsonSerializer.Deserialize<OpenAIRerankResponse>(responseJson);
            }
            catch (JsonException ex)
            {
                throw new Exception($"OpenAI 兼容 Rerank 响应解析失败: {ex.Message}\n原始响应: {responseJson.Substring(0, Math.Min(300, responseJson.Length))}");
            }

            if (result?.Results == null || result.Results.Length == 0)
            {
                throw new Exception("OpenAI 兼容 Rerank 返回的排序结果为空");
            }

            return result.Results
                .OrderByDescending(r => r.RelevanceScore)
                .Take(topK)
                .Select(r => new RerankResult
                {
                    Index = r.Index,
                    Document = r.Index >= 0 && r.Index < documents.Count ? documents[r.Index] : "",
                    Score = (float)r.RelevanceScore
                })
                .ToList();
        }

    }

    #region 响应模型

    public class RerankTestResult
    {
        public bool Success { get; set; }
        public string Provider { get; set; } = "";
        public string ApiUrl { get; set; } = "";
        public string ModelName { get; set; } = "";
        public int ResultCount { get; set; }
        public string Message { get; set; } = "";
    }

    public class RerankResult
    {
        public int Index { get; set; }
        public string Document { get; set; } = "";
        public float Score { get; set; }
    }

    // Ollama 响应
    public class OllamaRerankResponse
    {
        [JsonPropertyName("results")]
        public OllamaRerankItem[]? Results { get; set; }
    }

    public class OllamaRerankItem
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("score")]
        public float Score { get; set; }
    }

    // 阿里云百炼响应
    public class BailianRerankResponse
    {
        [JsonPropertyName("output")]
        public BailianRerankOutput? Output { get; set; }

        [JsonPropertyName("usage")]
        public BailianRerankUsage? Usage { get; set; }
    }

    public class BailianRerankOutput
    {
        [JsonPropertyName("results")]
        public BailianRerankItem[]? Results { get; set; }
    }

    public class BailianRerankItem
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("relevance_score")]
        public double RelevanceScore { get; set; }

        [JsonPropertyName("document")]
        public JsonElement? Document { get; set; }

        /// <summary>
        /// 从 Document 中提取文本内容
        /// </summary>
        public string GetDocumentText()
        {
            if (Document == null)
                return "";

            var doc = Document.Value;

            // 如果是字符串，直接返回
            if (doc.ValueKind == JsonValueKind.String)
                return doc.GetString() ?? "";

            // 如果是对象，尝试提取 text 字段
            if (doc.ValueKind == JsonValueKind.Object)
            {
                if (doc.TryGetProperty("text", out var textProp))
                    return textProp.GetString() ?? "";
                
                // 尝试 content 字段
                if (doc.TryGetProperty("content", out var contentProp))
                    return contentProp.GetString() ?? "";
            }

            // 其他情况返回 JSON 字符串
            return doc.ToString();
        }
    }

    public class BailianRerankUsage
    {
        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; set; }
    }

    #endregion

    // OpenAI 兼容 Rerank 响应（硅基流动 / Cohere / Jina 等）
    public class OpenAIRerankResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("model")]
        public string? Model { get; set; }

        [JsonPropertyName("usage")]
        public OpenAIRerankUsage? Usage { get; set; }

        [JsonPropertyName("results")]
        public OpenAIRerankItem[]? Results { get; set; }
    }

    public class OpenAIRerankItem
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("relevance_score")]
        public double RelevanceScore { get; set; }
    }

    public class OpenAIRerankUsage
    {
        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; set; }
    }
}
