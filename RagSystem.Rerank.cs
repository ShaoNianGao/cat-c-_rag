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
        /// 测试重排序接口连接
        /// </summary>
        public async Task<RerankTestResult> TestConnectionAsync()
        {
            var provider = ConfigManager.GetEnv("RAG_RERANK_PROVIDER", "ollama");
            var apiUrl = ConfigManager.GetEnv("RAG_RERANK_API_URL");
            var apiKey = ConfigManager.GetEnv("RAG_RERANK_API_KEY");
            var modelName = ConfigManager.GetEnv("RAG_RERANK_MODEL_NAME", "ms-marco-MiniLM-L-6-v2");

            Console.WriteLine($"[Rerank] 测试连接: provider={provider}, url={apiUrl}");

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
        public async Task<List<RerankResult>> RerankAsync(string query, List<string> documents, int topK = 5)
        {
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
        /// 注意：Ollama 原生不支持 rerank，这里使用模拟实现
        /// 实际使用时建议配合专用的 rerank 模型或服务
        /// </summary>
        private async Task<List<RerankResult>> OllamaRerankAsync(string query, List<string> documents, int topK)
        {
            var apiUrl = ConfigManager.GetEnv("RAG_RERANK_API_URL");

            // Ollama 没有原生 rerank API，这里尝试调用自定义的 rerank 端点
            // 如果不可用，则使用简单的关键词匹配作为降级方案
            try
            {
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

                if (result?.Results != null && result.Results.Length > 0)
                {
                    return result.Results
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
            }
            catch (HttpRequestException)
            {
                // API 不可用，降级到简单匹配
                Console.WriteLine("[Rerank] Ollama rerank API 不可用，使用降级方案（关键词匹配）");
            }

            // 降级方案：简单的关键词匹配评分
            return FallbackRerank(query, documents, topK);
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
                Console.WriteLine($"[Rerank] 响应预览: {responseJson.Substring(0, 500)}...");
            }
            else
            {
                Console.WriteLine($"[Rerank] 响应: {responseJson}");
            }

            BailianRerankResponse? result;
            try
            {
                result = JsonSerializer.Deserialize<BailianRerankResponse>(responseJson);
            }
            catch (JsonException ex)
            {
                Console.WriteLine($"[Rerank] JSON 解析失败: {ex.Message}");
                Console.WriteLine($"[Rerank] 原始响应: {responseJson}");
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

        /// <summary>
        /// 降级方案：简单的关键词匹配评分
        /// </summary>
        private List<RerankResult> FallbackRerank(string query, List<string> documents, int topK)
        {
            var queryWords = query.ToLower().Split(new[] { ' ', '，', ',', '。', '.', '？', '！' },
                StringSplitOptions.RemoveEmptyEntries);

            var results = new List<RerankResult>();
            for (int i = 0; i < documents.Count; i++)
            {
                var doc = documents[i].ToLower();
                float score = 0;

                foreach (var word in queryWords)
                {
                    if (doc.Contains(word))
                    {
                        score += 1.0f;
                    }
                }

                // 归一化分数
                score = queryWords.Length > 0 ? score / queryWords.Length : 0;

                results.Add(new RerankResult
                {
                    Index = i,
                    Document = documents[i],
                    Score = score
                });
            }

            return results
                .OrderByDescending(r => r.Score)
                .Take(topK)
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
