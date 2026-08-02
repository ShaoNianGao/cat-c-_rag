#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using RagSystem.Config;

namespace RagSystem.Embedding
{
    /// <summary>
    /// 词嵌入模块 - 支持 Ollama 和阿里云百炼 (DashScope)
    /// 负责将文本转换为向量表示
    /// </summary>
    public class EmbeddingService
    {
        private static readonly Lazy<EmbeddingService> _instance = new Lazy<EmbeddingService>(() => new EmbeddingService());
        public static EmbeddingService Instance => _instance.Value;

        private readonly HttpClient _httpClient;

        private EmbeddingService()
        {
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(60)
            };
        }

        /// <summary>
        /// 测试词嵌入接口连接
        /// </summary>
        public async Task<EmbeddingTestResult> TestConnectionAsync()
        {
            var provider = ConfigManager.GetEnv("RAG_EMBEDDING_PROVIDER", "ollama");
            var apiUrl = ConfigManager.GetEnv("RAG_EMBEDDING_API_URL");
            var apiKey = ConfigManager.GetEnv("RAG_EMBEDDING_API_KEY");
            var modelName = ConfigManager.GetEnv("RAG_EMBEDDING_MODEL_NAME", "nomic-embed-text");

            Console.WriteLine($"[Embedding] 测试连接: provider={provider}, url={apiUrl}");

            try
            {
                // 使用简单的测试文本
                var testText = "Hello, this is a connection test.";
                var embedding = await GetEmbeddingAsync(testText);

                return new EmbeddingTestResult
                {
                    Success = true,
                    Provider = provider,
                    ApiUrl = apiUrl,
                    ModelName = modelName,
                    VectorDimension = embedding.Length,
                    Message = $"连接成功，向量维度: {embedding.Length}"
                };
            }
            catch (Exception ex)
            {
                return new EmbeddingTestResult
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
        /// 获取单个文本的向量
        /// </summary>
        public async Task<float[]> GetEmbeddingAsync(string text)
        {
            var provider = ConfigManager.GetEnv("RAG_EMBEDDING_PROVIDER", "ollama");

            return provider.ToLower() switch
            {
                "ollama" => await GetOllamaEmbeddingAsync(text),
                "bailian" => await GetBailianEmbeddingAsync(text),
                "openai" or "siliconflow" => await GetOpenAICompatibleEmbeddingAsync(text),
                _ => throw new NotSupportedException($"不支持的 provider: {provider}")
            };
        }

        /// <summary>
        /// 批量获取文本向量
        /// </summary>
        public async Task<List<float[]>> GetEmbeddingsAsync(List<string> texts)
        {
            var results = new List<float[]>();
            foreach (var text in texts)
            {
                var embedding = await GetEmbeddingAsync(text);
                results.Add(embedding);
            }
            return results;
        }

        /// <summary>
        /// Ollama 词嵌入接口
        /// API: POST /api/embeddings
        /// </summary>
        private async Task<float[]> GetOllamaEmbeddingAsync(string text)
        {
            var apiUrl = ConfigManager.GetEnv("RAG_EMBEDDING_API_URL");
            var modelName = ConfigManager.GetEnv("RAG_EMBEDDING_MODEL_NAME", "nomic-embed-text");

            var requestBody = new
            {
                model = modelName,
                prompt = text
            };

            var json = JsonSerializer.Serialize(requestBody);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync(apiUrl, content);
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<OllamaEmbeddingResponse>(responseJson);

            if (result?.Embedding == null || result.Embedding.Length == 0)
            {
                throw new Exception("Ollama 返回的向量为空");
            }

            return result.Embedding;
        }

        /// <summary>
        /// 阿里云百炼 (DashScope) 词嵌入接口
        /// API: POST https://dashscope.aliyuncs.com/api/v1/services/embeddings/text-embedding/text-embedding
        /// </summary>
        private async Task<float[]> GetBailianEmbeddingAsync(string text)
        {
            var apiUrl = ConfigManager.GetEnv("RAG_EMBEDDING_API_URL");
            var apiKey = ConfigManager.GetEnv("RAG_EMBEDDING_API_KEY");
            var modelName = ConfigManager.GetEnv("RAG_EMBEDDING_MODEL_NAME", "text-embedding-v1");

            if (string.IsNullOrEmpty(apiKey))
            {
                throw new Exception("阿里云百炼 API Key 未配置");
            }

            // 构建请求
            var requestBody = new
            {
                model = modelName,
                input = new { texts = new[] { text } },
                parameters = new { text_type = "document" }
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
            var result = JsonSerializer.Deserialize<BailianEmbeddingResponse>(responseJson);

            if (result?.Output?.Embeddings == null || result.Output.Embeddings.Length == 0)
            {
                throw new Exception("阿里云百炼返回的向量为空");
            }

            return result.Output.Embeddings[0].Embedding!;
        }

        /// <summary>
        /// OpenAI 兼容的词嵌入接口
        /// 适配：硅基流动 (SiliconFlow)、OpenAI、DeepSeek、月之暗面、智谱等所有走 /v1/embeddings 协议的服务
        /// API: POST {api_url}  body={model, input}  返回 {data:[{embedding:[...]}]}
        /// </summary>
        private async Task<float[]> GetOpenAICompatibleEmbeddingAsync(string text)
        {
            var apiUrl = ConfigManager.GetEnv("RAG_EMBEDDING_API_URL");
            var apiKey = ConfigManager.GetEnv("RAG_EMBEDDING_API_KEY");
            var modelName = ConfigManager.GetEnv("RAG_EMBEDDING_MODEL_NAME", "text-embedding-3-small");

            if (string.IsNullOrEmpty(apiKey))
            {
                throw new Exception("OpenAI 兼容服务的 API Key 未配置（请设置 RAG_EMBEDDING_API_KEY）");
            }
            if (string.IsNullOrEmpty(apiUrl))
            {
                throw new Exception("OpenAI 兼容服务的 API URL 未配置（请设置 RAG_EMBEDDING_API_URL，如 https://api.siliconflow.cn/v1/embeddings）");
            }

            // OpenAI 协议：{ "input": "文本", "model": "模型名", "encoding_format": "float" }
            var requestBody = new
            {
                model = modelName,
                input = text,
                encoding_format = "float"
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
            var result = JsonSerializer.Deserialize<OpenAIEmbeddingResponse>(responseJson);

            if (result?.Data == null || result.Data.Length == 0 || result.Data[0].Embedding == null)
            {
                throw new Exception($"OpenAI 兼容服务返回的向量为空: {responseJson.Substring(0, Math.Min(200, responseJson.Length))}");
            }

            return result.Data[0].Embedding!;
        }
    }

    #region 响应模型

    public class EmbeddingTestResult
    {
        public bool Success { get; set; }
        public string Provider { get; set; } = "";
        public string ApiUrl { get; set; } = "";
        public string ModelName { get; set; } = "";
        public int VectorDimension { get; set; }
        public string Message { get; set; } = "";
    }

    // Ollama 响应
    public class OllamaEmbeddingResponse
    {
        [JsonPropertyName("embedding")]
        public float[]? Embedding { get; set; }
    }

    // 阿里云百炼响应
    public class BailianEmbeddingResponse
    {
        [JsonPropertyName("output")]
        public BailianEmbeddingOutput? Output { get; set; }

        [JsonPropertyName("usage")]
        public BailianEmbeddingUsage? Usage { get; set; }
    }

    public class BailianEmbeddingOutput
    {
        [JsonPropertyName("embeddings")]
        public BailianEmbeddingItem[]? Embeddings { get; set; }
    }

    public class BailianEmbeddingItem
    {
        [JsonPropertyName("text_index")]
        public int TextIndex { get; set; }

        [JsonPropertyName("embedding")]
        public float[]? Embedding { get; set; }
    }

    public class BailianEmbeddingUsage
    {
        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; set; }
    }

    // OpenAI 兼容响应（硅基流动 / OpenAI / DeepSeek 等）
    public class OpenAIEmbeddingResponse
    {
        [JsonPropertyName("object")]
        public string? Object { get; set; }

        [JsonPropertyName("data")]
        public OpenAIEmbeddingData[]? Data { get; set; }

        [JsonPropertyName("model")]
        public string? Model { get; set; }

        [JsonPropertyName("usage")]
        public OpenAIEmbeddingUsage? Usage { get; set; }
    }

    public class OpenAIEmbeddingData
    {
        [JsonPropertyName("object")]
        public string? Object { get; set; }

        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("embedding")]
        public float[]? Embedding { get; set; }
    }

    public class OpenAIEmbeddingUsage
    {
        [JsonPropertyName("prompt_tokens")]
        public int PromptTokens { get; set; }

        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; set; }
    }

    #endregion
}
