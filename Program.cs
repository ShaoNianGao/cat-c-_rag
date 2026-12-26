#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RagSystem;
using RagSystem.Config;
using RagSystem.Ws;
using RagSystem.Embedding;
using RagSystem.Rerank;
using RagSystem.Shard;
using RagSystem.Ingest;
using RagSystem.Threading;
using RagSystem.Unstructured;
using RagSystem.Backup;
using RagSystem.KB;
using RagSystem.Search;
using RagSystem.Mixed;
using RagSystem.Bridge;

namespace rag库
{
    /// <summary>
    /// RAG 库的 action 注册入口。
    /// 功能描述：v1.1 起本项目作为库被 Dream EDA 进程内直接调用，原来的独立进程宿主（WebSocket 服务、守护进程模式、
    /// 密码重置与登录）已移除；这里只负责把全部 action 登记到 <see cref="RagActionHost"/> 的路由表。
    /// </summary>
    public static class Program
    {
        /// <summary>
        /// 登记全部 action。
        /// 功能描述：宿主初始化 RAG 库时调用一次；包含嵌入、重排序、配置、入库、非结构化文件、召回、线程池、
        /// 备份、知识库以及 v1.1 新增的图文混合 action。
        /// </summary>
        public static void RegisterAllActions()
        {
            RegisterEmbeddingActions();
            RegisterRerankActions();
            RegisterConfigActions();
            RegisterIngestActions();
            RegisterUnstructuredActions();
            RegisterRecallActions();
            RegisterThreadPoolActions();
            RegisterBackupActions();
            RegisterKBActions();
            RegisterMixedActions();
        }

        /// <summary>
        /// 登记图文混合相关 action（v1.1 新增）。
        /// 功能描述：ingest_mixed（图片 + 文本同批次入库）、recall_image（图片检索，返回相似图片 + 关联文本）、
        /// image_get（读取入库图片的二进制，base64 返回）。
        /// </summary>
        public static void RegisterMixedActions()
        {
            // ingest_mixed: 图片 + 文本同批次入库
            RagActionHost.Instance.Router.Register("ingest_mixed", async (request, client) =>
            {
                var data = request.Data;
                string kbId = data?.TryGetProperty("kb_id", out var kb) == true ? kb.GetString() ?? "default" : "default";

                var texts = new List<string>();
                if (data?.TryGetProperty("texts", out var textsEl) == true && textsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in textsEl.EnumerateArray())
                    {
                        var s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) texts.Add(s!);
                    }
                }

                if (data?.TryGetProperty("text", out var textEl) == true && textEl.GetString() is string single && !string.IsNullOrWhiteSpace(single))
                {
                    texts.Add(single);
                }

                var images = new List<MixedImageInput>();
                if (data?.TryGetProperty("images", out var imagesEl) == true && imagesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in imagesEl.EnumerateArray())
                    {
                        string name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        string caption = item.TryGetProperty("caption", out var c) ? c.GetString() ?? "" : "";
                        byte[] bytes;

                        if (item.TryGetProperty("data_base64", out var b64) && b64.GetString() is string s64 && s64.Length > 0)
                        {
                            try
                            {
                                bytes = Convert.FromBase64String(s64);
                            }
                            catch (FormatException)
                            {
                                return new WsResponse
                                {
                                    Type = "error",
                                    Message = $"图片 {name} 的 data_base64 不是合法的 base64",
                                    Data = new { error_code = "IMAGE_INVALID_BASE64", name }
                                };
                            }
                        }
                        else if (item.TryGetProperty("path", out var pathEl) && pathEl.GetString() is string path && path.Length > 0)
                        {
                            if (!File.Exists(path))
                            {
                                return new WsResponse
                                {
                                    Type = "error",
                                    Message = $"图片文件不存在: {path}",
                                    Data = new { error_code = "IMAGE_FILE_NOT_FOUND", path }
                                };
                            }

                            bytes = await File.ReadAllBytesAsync(path);
                            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(path);
                        }
                        else
                        {
                            return new WsResponse
                            {
                                Type = "error",
                                Message = $"图片 {name} 缺少 data_base64 或 path",
                                Data = new { error_code = "IMAGE_SOURCE_MISSING", name }
                            };
                        }

                        images.Add(new MixedImageInput { Name = name, Data = bytes, Caption = caption });
                    }
                }

                var tags = new List<string>();
                if (data?.TryGetProperty("tags", out var tagsEl) == true && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in tagsEl.EnumerateArray())
                    {
                        var s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) tags.Add(s!);
                    }
                }

                var mixedRequest = new MixedIngestRequest
                {
                    KbId = kbId,
                    Texts = texts,
                    Images = images,
                    Source = data?.TryGetProperty("source", out var src) == true ? src.GetString() ?? "direct" : "direct",
                    Category = data?.TryGetProperty("category", out var cat) == true ? cat.GetString() ?? "" : "",
                    Tags = tags,
                    ChunkSize = data?.TryGetProperty("chunk_size", out var cs) == true ? cs.GetInt32() : 0,
                    ChunkOverlap = data?.TryGetProperty("chunk_overlap", out var co) == true ? co.GetInt32() : 0,
                    GroupId = data?.TryGetProperty("group_id", out var gid) == true ? gid.GetString() : null,
                    Force = data?.TryGetProperty("force", out var force) == true && force.GetBoolean()
                };

                await client.SendProgressAsync("ingest_mixed", $"开始图文混合入库：文本 {texts.Count} 段，图片 {images.Count} 张");

                var result = await MixedService.Instance.IngestMixedAsync(mixedRequest, client);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        error_code = result.ErrorCode,
                        kb_id = result.KbId,
                        group_id = result.GroupId,
                        text_chunks = result.TextChunks,
                        text_inserted = result.TextInserted,
                        text_skipped = result.TextSkipped,
                        image_inserted = result.ImageInserted,
                        elapsed_ms = result.ElapsedMs,
                        entries = result.Entries.Select(e => new
                        {
                            id = e.Id,
                            shard = e.Shard,
                            kind = e.Kind,
                            group_id = e.GroupId,
                            vector_dim = e.VectorDim,
                            text_length = e.TextLength,
                            chunk_index = e.ChunkIndex,
                            total_chunks = e.TotalChunks,
                            image_name = e.ImageName,
                            image_mime = e.ImageMime,
                            image_width = e.ImageWidth,
                            image_height = e.ImageHeight,
                            image_bytes = e.ImageBytes
                        })
                    }
                };
            });

            // recall_image: 图片检索（只检索图片向量），返回相似图片 + 关联文本
            RagActionHost.Instance.Router.Register("recall_image", async (request, client) =>
            {
                var data = request.Data;
                string kbId = data?.TryGetProperty("kb_id", out var kb) == true ? kb.GetString() ?? "default" : "default";
                int topK = data?.TryGetProperty("top_k", out var tk) == true ? tk.GetInt32() : ConfigManager.Instance.Config.Service.RecallTopK;
                float threshold = data?.TryGetProperty("threshold", out var th) == true ? (float)th.GetDouble() : 0f;
                int maxRelatedTexts = data?.TryGetProperty("max_related_texts", out var mr) == true ? mr.GetInt32() : 0;
                bool includeImageData = data?.TryGetProperty("include_image_data", out var iid) == true && iid.GetBoolean();

                List<string>? tags = null;
                if (data?.TryGetProperty("tags", out var tagsEl) == true && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    tags = new List<string>();
                    foreach (var item in tagsEl.EnumerateArray())
                    {
                        var s = item.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) tags.Add(s!);
                    }
                }

                string name = data?.TryGetProperty("name", out var nm) == true ? nm.GetString() ?? "" : "";
                byte[] bytes;
                if (data?.TryGetProperty("data_base64", out var b64) == true && b64.GetString() is string s64 && s64.Length > 0)
                {
                    try
                    {
                        bytes = Convert.FromBase64String(s64);
                    }
                    catch (FormatException)
                    {
                        return new WsResponse
                        {
                            Type = "error",
                            Message = "data_base64 不是合法的 base64",
                            Data = new { error_code = "IMAGE_INVALID_BASE64" }
                        };
                    }
                }
                else if (data?.TryGetProperty("path", out var pathEl) == true && pathEl.GetString() is string path && path.Length > 0)
                {
                    if (!File.Exists(path))
                    {
                        return new WsResponse
                        {
                            Type = "error",
                            Message = $"图片文件不存在: {path}",
                            Data = new { error_code = "IMAGE_FILE_NOT_FOUND", path }
                        };
                    }

                    bytes = await File.ReadAllBytesAsync(path);
                    if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(path);
                }
                else
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少查询图片：需要 data_base64 或 path",
                        Data = new { error_code = "IMAGE_SOURCE_MISSING" }
                    };
                }

                await client.SendProgressAsync("recall_image", $"正在检索相似图片（kb={kbId}, topK={topK}）...");

                var result = await MixedService.Instance.RecallImageAsync(kbId, bytes, name, topK, threshold, tags, maxRelatedTexts, client);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        error_code = result.ErrorCode,
                        kb_id = result.KbId,
                        query_name = result.QueryName,
                        query_dim = result.QueryDim,
                        embedder = MixedService.Instance.Embedder.Name,
                        total = result.Results.Count,
                        elapsed_ms = result.ElapsedMs,
                        results = result.Results.Select(r =>
                        {
                            string? imageBase64 = null;
                            if (includeImageData)
                            {
                                var imageBytes = RagHttpApi.GetImageBytes(kbId, r.Id, out _);
                                imageBase64 = imageBytes != null ? Convert.ToBase64String(imageBytes) : null;
                            }

                            return new
                            {
                                id = r.Id,
                                shard_id = r.ShardId,
                                score = Math.Round(r.Score, 4),
                                group_id = r.GroupId,
                                source = r.Source,
                                tags = r.Tags,
                                image = new
                                {
                                    name = r.ImageName,
                                    mime = r.ImageMime,
                                    width = r.ImageWidth,
                                    height = r.ImageHeight,
                                    bytes = r.ImageBytes,
                                    caption = r.Caption,
                                    url = $"/api/rag/image?kb_id={Uri.EscapeDataString(kbId)}&entry_id={r.Id}",
                                    data_base64 = imageBase64
                                },
                                texts = r.Texts.Select(t => new
                                {
                                    id = t.Id,
                                    text = t.Text,
                                    source = t.Source,
                                    tags = t.Tags,
                                    chunk_index = t.ChunkIndex,
                                    total_chunks = t.TotalChunks,
                                    timestamp = t.Timestamp
                                }).ToList()
                            };
                        }).ToList()
                    }
                };
            });

            // image_get: 读取入库图片的二进制（base64）
            RagActionHost.Instance.Router.Register("image_get", (request, client) =>
            {
                var data = request.Data;
                string kbId = data?.TryGetProperty("kb_id", out var kb) == true ? kb.GetString() ?? "default" : "default";
                string entryId = data?.TryGetProperty("entry_id", out var eid) == true ? eid.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(entryId))
                {
                    return Task.FromResult(new WsResponse { Type = "error", Message = "缺少 entry_id 参数" });
                }

                var bytes = RagHttpApi.GetImageBytes(kbId, entryId, out var mime);
                if (bytes == null)
                {
                    return Task.FromResult(new WsResponse
                    {
                        Type = "error",
                        Message = $"图片不存在或已删除: {entryId}",
                        Data = new { error_code = "IMAGE_NOT_FOUND", kb_id = kbId, entry_id = entryId }
                    });
                }

                return Task.FromResult(new WsResponse
                {
                    Type = "response",
                    Message = $"图片读取成功（{bytes.Length} 字节）",
                    Data = new
                    {
                        kb_id = kbId,
                        entry_id = entryId,
                        mime,
                        bytes = bytes.Length,
                        data_base64 = Convert.ToBase64String(bytes)
                    }
                });
            });
        }

        /// <summary>
        /// 注册词嵌入模块的 WebSocket Action
        /// </summary>
        private static void RegisterEmbeddingActions()
        {
            // test_embedding: 测试词嵌入接口连接
            RagActionHost.Instance.Router.Register("test_embedding", async (request, client) =>
            {
                RagLog.WriteLine("[Action] test_embedding: 测试词嵌入接口连接");
                await client.SendProgressAsync("test_embedding", "正在测试词嵌入接口...");

                var result = await EmbeddingService.Instance.TestConnectionAsync();

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        provider = result.Provider,
                        api_url = result.ApiUrl,
                        model_name = result.ModelName,
                        vector_dimension = result.VectorDimension
                    }
                };
            });

            // embedding: 获取文本向量
            RagActionHost.Instance.Router.Register("embedding", async (request, client) =>
            {
                var text = request.Data?.GetProperty("text").GetString() ?? "";

                if (string.IsNullOrWhiteSpace(text))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 text 参数"
                    };
                }

                RagLog.WriteLine($"[Action] embedding: 获取文本向量 (长度: {text.Length})");
                await client.SendProgressAsync("embedding", "正在生成向量...");

                try
                {
                    var embedding = await EmbeddingService.Instance.GetEmbeddingAsync(text);

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"向量生成成功，维度: {embedding.Length}",
                        Data = new
                        {
                            text_length = text.Length,
                            vector_dimension = embedding.Length,
                            vector = embedding
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"向量生成失败: {ex.Message}"
                    };
                }
            });

            // embedding_batch: 批量获取文本向量
            RagActionHost.Instance.Router.Register("embedding_batch", async (request, client) =>
            {
                var textsElement = request.Data?.GetProperty("texts");
                if (textsElement == null || textsElement.Value.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 texts 数组参数"
                    };
                }

                var texts = new List<string>();
                foreach (var item in textsElement.Value.EnumerateArray())
                {
                    var str = item.GetString();
                    if (str != null)
                    {
                        texts.Add(str);
                    }
                }

                if (texts.Count == 0)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "texts 数组为空"
                    };
                }

                RagLog.WriteLine($"[Action] embedding_batch: 批量生成向量 (数量: {texts.Count})");
                await client.SendProgressAsync("embedding_batch", $"正在生成 {texts.Count} 个向量...");

                try
                {
                    var embeddings = await EmbeddingService.Instance.GetEmbeddingsAsync(texts);

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"批量向量生成成功，共 {embeddings.Count} 个",
                        Data = new
                        {
                            count = embeddings.Count,
                            vector_dimension = embeddings.Count > 0 ? embeddings[0].Length : 0,
                            vectors = embeddings
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"批量向量生成失败: {ex.Message}"
                    };
                }
            });
        }

        /// <summary>
        /// 注册重排序模块的 WebSocket Action
        /// </summary>
        private static void RegisterRerankActions()
        {
            // test_rerank: 测试重排序接口连接
            RagActionHost.Instance.Router.Register("test_rerank", async (request, client) =>
            {
                RagLog.WriteLine("[Action] test_rerank: 测试重排序接口连接");
                await client.SendProgressAsync("test_rerank", "正在测试重排序接口...");

                var result = await RerankService.Instance.TestConnectionAsync();

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        configured = RerankService.IsConfigured(out var notConfiguredReason),
                        reason = result.Success ? "" : notConfiguredReason,
                        provider = result.Provider,
                        api_url = result.ApiUrl,
                        model_name = result.ModelName,
                        result_count = result.ResultCount
                    }
                };
            });

            // rerank: 对文档进行重排序
            RagActionHost.Instance.Router.Register("rerank", async (request, client) =>
            {
                var query = request.Data?.GetProperty("query").GetString() ?? "";
                var documentsElement = request.Data?.GetProperty("documents");
                var topK = request.Data?.TryGetProperty("top_k", out var tk) == true
                    ? tk.GetInt32() : 5;

                if (string.IsNullOrWhiteSpace(query))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 query 参数"
                    };
                }

                if (documentsElement == null || documentsElement.Value.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 documents 数组参数"
                    };
                }

                var documents = new List<string>();
                foreach (var item in documentsElement.Value.EnumerateArray())
                {
                    var str = item.GetString();
                    if (str != null)
                    {
                        documents.Add(str);
                    }
                }

                if (documents.Count == 0)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "documents 数组为空"
                    };
                }

                RagLog.WriteLine($"[Action] rerank: 重排序 (查询: {query}, 文档数: {documents.Count})");
                await client.SendProgressAsync("rerank", $"正在对 {documents.Count} 个文档进行重排序...");

                try
                {
                    var results = await RerankService.Instance.RerankAsync(query, documents, topK);

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"重排序完成，返回 {results.Count} 条结果",
                        Data = new
                        {
                            query = query,
                            document_count = documents.Count,
                            result_count = results.Count,
                            configured = true,
                            results = results.Select(r => new
                            {
                                index = r.Index,
                                document = r.Document,
                                score = r.Score
                            })
                        }
                    };
                }
                catch (RerankNotConfiguredException ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = ex.Message,
                        Data = new { configured = false, reason = ex.Message, error_code = "RERANK_NOT_CONFIGURED" }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"重排序失败: {ex.Message}",
                        Data = new { configured = true, error_code = "RERANK_FAILED" }
                    };
                }
            });
        }

        /// <summary>
        /// 注册配置管理模块的 WebSocket Action
        /// </summary>
        private static void RegisterConfigActions()
        {
            // get_config: 获取当前完整配置
            RagActionHost.Instance.Router.Register("get_config", async (request, client) =>
            {
                RagLog.WriteLine("[Action] get_config: 获取当前配置");

                var config = ConfigManager.Instance.Config;
                return new WsResponse
                {
                    Type = "response",
                    Message = "获取配置成功",
                    Data = new
                    {
                        model = new
                        {
                            embedding_provider = config.Model.EmbeddingProvider,
                            embedding_api_url = config.Model.EmbeddingApiUrl,
                            embedding_api_key = config.Model.EmbeddingApiKey,
                            embedding_model_name = config.Model.EmbeddingModelName,
                            rerank_provider = config.Model.RerankProvider,
                            rerank_api_url = config.Model.RerankApiUrl,
                            rerank_api_key = config.Model.RerankApiKey,
                            rerank_model_name = config.Model.RerankModelName,
                            embedding_configured = !string.IsNullOrWhiteSpace(config.Model.EmbeddingApiUrl),
                            rerank_configured = RerankService.IsConfigured(out _)
                        },
                        image = new
                        {
                            max_width = RagSystem.Image.ImageLimits.MaxWidth,
                            max_height = RagSystem.Image.ImageLimits.MaxHeight,
                            embedder = MixedService.Instance.Embedder.Name,
                            vector_dimension = MixedService.Instance.Embedder.Dimension
                        },
                        service = new
                        {
                            ws_ip = config.Service.WsIp,
                            ws_port = config.Service.WsPort,
                            backup_interval_hours = config.Service.BackupIntervalHours,
                            vector_db_shard_threshold = config.Service.VectorDbShardThreshold,
                            recall_top_k = config.Service.RecallTopK,
                            recall_temperature = config.Service.RecallTemperature,
                            recall_similarity_threshold = config.Service.RecallSimilarityThreshold,
                            chunk_size = config.Service.ChunkSize,
                            chunk_overlap = config.Service.ChunkOverlap,
                            // Alist 备份配置：密钥不回传，只给出是否已配置
                            alist_api_url = config.Service.AlistApiUrl,
                            alist_username = config.Service.AlistUsername,
                            alist_token = "",
                            alist_password = "",
                            alist_token_configured = !string.IsNullOrEmpty(config.Service.AlistToken),
                            alist_password_configured = !string.IsNullOrEmpty(config.Service.AlistPassword),
                            alist_backup_storage_name = config.Service.AlistBackupStorageName,
                            alist_backup_remote_path = config.Service.AlistBackupRemotePath,
                            alist_backup_interval_hours = config.Service.AlistBackupIntervalHours
                        }
                    }
                };
            });

            // update_config: 更新配置并保存
            RagActionHost.Instance.Router.Register("update_config", async (request, client) =>
            {
                RagLog.WriteLine("[Action] update_config: 更新配置");

                if (request.Data == null)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 data 参数，需提供要更新的配置字段"
                    };
                }

                // 将 data 部分序列化回 JSON 字符串
                string updateJson = request.Data.Value.GetRawText();

                string result = ConfigManager.Instance.UpdateAndSaveConfig(updateJson);
                bool success = result.StartsWith("配置更新成功");

                return new WsResponse
                {
                    Type = success ? "response" : "error",
                    Message = result
                };
            });

            // get_env_descriptions: 配置项说明（供 Web 页面渲染配置表单）
            RagActionHost.Instance.Router.Register("get_env_descriptions", (request, client) =>
            {
                return Task.FromResult(new WsResponse
                {
                    Type = "response",
                    Message = "配置项说明",
                    Data = new { env_descriptions = GetEnvDescriptions() }
                });
            });
        }

        /// <summary>
        /// 配置项说明列表。
        /// 功能描述：与 config.json 字段一一对应；path 指向 get_config 返回结构中的位置（model.xxx / service.xxx）。
        /// </summary>
        /// <returns>配置项说明列表。</returns>
        private static List<Dictionary<string, string>> GetEnvDescriptions()
        {
            return new List<Dictionary<string, string>>
            {
                // ===== 词嵌入 =====
                new() { ["key"] = "RAG_EMBEDDING_PROVIDER", ["path"] = "model.embedding_provider", ["group"] = "词嵌入", ["label"] = "嵌入服务提供方", ["desc"] = "词嵌入模型服务类型；openai=OpenAI兼容协议（硅基流动/OpenAI/DeepSeek/智谱等）；bailian=阿里云百炼；ollama=本地Ollama", ["default"] = "ollama", ["options"] = "ollama,bailian,openai,siliconflow" },
                new() { ["key"] = "RAG_EMBEDDING_API_URL", ["path"] = "model.embedding_api_url", ["group"] = "词嵌入", ["label"] = "嵌入 API 地址", ["desc"] = "词嵌入服务的完整 API URL（OpenAI兼容填 /v1/embeddings 结尾的地址）", ["default"] = "http://127.0.0.1:11434/api/embeddings" },
                new() { ["key"] = "RAG_EMBEDDING_API_KEY", ["path"] = "model.embedding_api_key", ["group"] = "词嵌入", ["label"] = "嵌入 API 密钥", ["desc"] = "词嵌入服务的认证密钥（百炼/siliconflow/openai 都需要）", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_EMBEDDING_MODEL_NAME", ["path"] = "model.embedding_model_name", ["group"] = "词嵌入", ["label"] = "嵌入模型名称", ["desc"] = "使用的词嵌入模型名称（硅基流动常用 BAAI/bge-m3；OpenAI 用 text-embedding-3-small）", ["default"] = "nomic-embed-text" },
                // ===== 重排序 =====
                new() { ["key"] = "RAG_RERANK_PROVIDER", ["path"] = "model.rerank_provider", ["group"] = "重排序", ["label"] = "重排序服务提供方", ["desc"] = "重排序模型服务类型；openai=OpenAI兼容协议（硅基流动/Cohere/Jina）；bailian=阿里云百炼；ollama=本地Ollama。留空表示未配置，检索时自动降级", ["default"] = "", ["options"] = "ollama,bailian,openai,siliconflow,cohere" },
                new() { ["key"] = "RAG_RERANK_API_URL", ["path"] = "model.rerank_api_url", ["group"] = "重排序", ["label"] = "重排序 API 地址", ["desc"] = "重排序服务的完整 API URL（OpenAI兼容填 /v1/rerank 结尾的地址）", ["default"] = "" },
                new() { ["key"] = "RAG_RERANK_API_KEY", ["path"] = "model.rerank_api_key", ["group"] = "重排序", ["label"] = "重排序 API 密钥", ["desc"] = "重排序服务的认证密钥", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_RERANK_MODEL_NAME", ["path"] = "model.rerank_model_name", ["group"] = "重排序", ["label"] = "重排序模型名称", ["desc"] = "使用的重排序模型名称（硅基流动常用 BAAI/bge-reranker-v2-m3）", ["default"] = "" },
                // ===== 服务基础 =====
                new() { ["key"] = "RAG_VECTOR_DB_SHARD_THRESHOLD", ["path"] = "service.vector_db_shard_threshold", ["group"] = "服务", ["label"] = "分片阈值", ["desc"] = "向量库每个分片的最大条目数，超过后自动创建新分片", ["default"] = "100000", ["type"] = "number" },
                new() { ["key"] = "RAG_BACKUP_INTERVAL_HOURS", ["path"] = "service.backup_interval_hours", ["group"] = "服务", ["label"] = "备份周期（小时）", ["desc"] = "自动备份的时间间隔", ["default"] = "24", ["type"] = "number" },
                // ===== 检索 =====
                new() { ["key"] = "RAG_RECALL_TOP_K", ["path"] = "service.recall_top_k", ["group"] = "检索", ["label"] = "召回条数", ["desc"] = "向量检索返回的最相似结果数量", ["default"] = "5", ["type"] = "number" },
                new() { ["key"] = "RAG_RECALL_TEMPERATURE", ["path"] = "service.recall_temperature", ["group"] = "检索", ["label"] = "温度值", ["desc"] = "控制检索结果的多样性（越高结果越多样）", ["default"] = "0.7", ["type"] = "number" },
                new() { ["key"] = "RAG_RECALL_SIMILARITY_THRESHOLD", ["path"] = "service.recall_similarity_threshold", ["group"] = "检索", ["label"] = "相似度阈值", ["desc"] = "低于此阈值的结果将被过滤", ["default"] = "0.5", ["type"] = "number" },
                // ===== 分块 =====
                new() { ["key"] = "RAG_CHUNK_SIZE", ["path"] = "service.chunk_size", ["group"] = "分块", ["label"] = "分块大小", ["desc"] = "文本分块的字符数", ["default"] = "500", ["type"] = "number" },
                new() { ["key"] = "RAG_CHUNK_OVERLAP", ["path"] = "service.chunk_overlap", ["group"] = "分块", ["label"] = "分块重叠", ["desc"] = "相邻分块之间的重叠字符数", ["default"] = "50", ["type"] = "number" },
                // ===== Alist备份 =====
                new() { ["key"] = "RAG_ALIST_API_URL", ["path"] = "service.alist_api_url", ["group"] = "Alist备份", ["label"] = "Alist API 地址", ["desc"] = "Alist 网盘服务的 API 基础 URL", ["default"] = "http://127.0.0.1:5244/api" },
                new() { ["key"] = "RAG_ALIST_TOKEN", ["path"] = "service.alist_token", ["group"] = "Alist备份", ["label"] = "Alist Token", ["desc"] = "Alist 服务的认证令牌（若已配置用户名/密码则可留空，系统会自动登录获取）", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_ALIST_USERNAME", ["path"] = "service.alist_username", ["group"] = "Alist备份", ["label"] = "Alist 用户名", ["desc"] = "Alist 账号用户名（用于自动获取 Token，优先级低于 Token）", ["default"] = "" },
                new() { ["key"] = "RAG_ALIST_PASSWORD", ["path"] = "service.alist_password", ["group"] = "Alist备份", ["label"] = "Alist 密码", ["desc"] = "Alist 账号密码", ["default"] = "", ["type"] = "password" },
                new() { ["key"] = "RAG_ALIST_BACKUP_STORAGE_NAME", ["path"] = "service.alist_backup_storage_name", ["group"] = "Alist备份", ["label"] = "备份存储名", ["desc"] = "Alist 中用于备份的存储驱动名称", ["default"] = "rag_backup" },
                new() { ["key"] = "RAG_ALIST_BACKUP_REMOTE_PATH", ["path"] = "service.alist_backup_remote_path", ["group"] = "Alist备份", ["label"] = "远程备份路径", ["desc"] = "Alist 中备份文件的存放路径", ["default"] = "/rag_backup" },
                new() { ["key"] = "RAG_ALIST_BACKUP_INTERVAL_HOURS", ["path"] = "service.alist_backup_interval_hours", ["group"] = "Alist备份", ["label"] = "Alist备份周期", ["desc"] = "自动备份到 Alist 的时间间隔（小时）", ["default"] = "24", ["type"] = "number" },
            };
        }

        /// <summary>
        /// 注册入库与分片管理模块的 WebSocket Action
        /// </summary>
        private static void RegisterIngestActions()
        {
            // === 别名：前端 webui 调用的别名（指向标准 action）===

            // ingest_text → ingest（前端 webui.html submitIngestText 用）
            RagActionHost.Instance.Router.Register("ingest_text", async (request, client) =>
            {
                RagLog.WriteLine("[Action] ingest_text → alias to ingest");
                var fakeReq = new RagSystem.Ws.WsRequest
                {
                    Action = "ingest",
                    Data = request.Data,
                    RequestId = request.RequestId
                };
                return await (await Task.FromResult(RagSystem.Ws.RagActionHost.Instance.Router.TryGetHandler("ingest", out var h) ? h! : (req, c) => Task.FromResult(new WsResponse { Type = "error", Message = "ingest handler missing" })))(fakeReq, client);
            });

            // ingest_file → ingest（前端 webui.html submitIngestFiles 用，逐条走 ingest）
            RagActionHost.Instance.Router.Register("ingest_file", async (request, client) =>
            {
                RagLog.WriteLine("[Action] ingest_file → alias to ingest");
                // 兼容两种字段名
                if (request.Data.HasValue && !request.Data.Value.TryGetProperty("text", out _) &&
                    request.Data.Value.TryGetProperty("content", out var contentEl))
                {
                    var d = request.Data.Value;
                    using var doc = System.Text.Json.JsonDocument.Parse(d.GetRawText());
                    var dict = new Dictionary<string, object?>();
                    foreach (var p in doc.RootElement.EnumerateObject()) dict[p.Name] = p.Value.Clone();
                    dict["text"] = contentEl.GetString() ?? "";
                    var json = System.Text.Json.JsonSerializer.Serialize(dict);
                    var newDoc = System.Text.Json.JsonDocument.Parse(json);
                    var fakeReq = new RagSystem.Ws.WsRequest
                    {
                        Action = "ingest",
                        Data = newDoc.RootElement,
                        RequestId = request.RequestId
                    };
                    if (RagSystem.Ws.RagActionHost.Instance.Router.TryGetHandler("ingest", out var h) && h != null)
                        return await h(fakeReq, client);
                }
                var fallback = new RagSystem.Ws.WsRequest { Action = "ingest", Data = request.Data, RequestId = request.RequestId };
                if (RagSystem.Ws.RagActionHost.Instance.Router.TryGetHandler("ingest", out var hf) && hf != null)
                    return await hf(fallback, client);
                return new WsResponse { Type = "error", Message = "ingest handler missing" };
            });

            // ingest_files → ingest_batch（前端监听器看到的旧名字）
            RagActionHost.Instance.Router.Register("ingest_files", async (request, client) =>
            {
                RagLog.WriteLine("[Action] ingest_files → alias to ingest_batch");
                var fakeReq = new RagSystem.Ws.WsRequest
                {
                    Action = "ingest_batch",
                    Data = request.Data,
                    RequestId = request.RequestId
                };
                if (RagSystem.Ws.RagActionHost.Instance.Router.TryGetHandler("ingest_batch", out var h) && h != null)
                    return await h(fakeReq, client);
                return new WsResponse { Type = "error", Message = "ingest_batch handler missing" };
            });

            // extract_keywords → keyword_search + extract_only=true
            RagActionHost.Instance.Router.Register("extract_keywords", async (request, client) =>
            {
                RagLog.WriteLine("[Action] extract_keywords → alias to keyword_search(extract_only=true)");
                // 复制 data 并强制 extract_only=true；同时兼容前端传入的 text 字段
                System.Text.Json.JsonElement newData;
                if (request.Data.HasValue)
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(request.Data.Value.GetRawText());
                    var dict = new Dictionary<string, System.Text.Json.JsonElement>();
                    foreach (var p in doc.RootElement.EnumerateObject()) dict[p.Name] = p.Value.Clone();
                    var merged = new Dictionary<string, object>();
                    foreach (var kv in dict) merged[kv.Key] = (object)kv.Value;
                    // 前端传 text 时，把它当 query
                    if (!merged.ContainsKey("query") && merged.TryGetValue("text", out var textVal) && textVal is System.Text.Json.JsonElement textEl && textEl.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        merged["query"] = textEl.GetString() ?? "";
                    }
                    merged["extract_only"] = true;
                    var newJson = System.Text.Json.JsonSerializer.Serialize(merged);
                    newData = System.Text.Json.JsonDocument.Parse(newJson).RootElement;
                }
                else
                {
                    newData = System.Text.Json.JsonDocument.Parse("{\"query\":\"\",\"extract_only\":true}").RootElement;
                }
                var fakeReq = new RagSystem.Ws.WsRequest { Action = "keyword_search", Data = newData, RequestId = request.RequestId };
                if (RagSystem.Ws.RagActionHost.Instance.Router.TryGetHandler("keyword_search", out var h) && h != null)
                {
                    var resp = await h(fakeReq, client);
                    // 把 data.keywords 提取出来放在顶层（前端监听器 1493 行期望 data.keywords）
                    if (resp.Data != null)
                    {
                        try
                        {
                            var respJson = System.Text.Json.JsonSerializer.Serialize(resp.Data);
                            using var respDoc = System.Text.Json.JsonDocument.Parse(respJson);
                            if (respDoc.RootElement.TryGetProperty("keywords", out var kws))
                            {
                                var kwsList = System.Text.Json.JsonSerializer.Deserialize<List<string>>(kws.GetRawText()) ?? new List<string>();
                                resp.Data = new { keywords = kwsList, query = respDoc.RootElement.TryGetProperty("query", out var q) ? q.GetString() : "" };
                            }
                        }
                        catch { }
                    }
                    return resp;
                }
                return new WsResponse { Type = "error", Message = "keyword_search handler missing" };
            });

            // parse_and_ingest → file_ingest（前端监听器看到的旧名字）
            RagActionHost.Instance.Router.Register("parse_and_ingest", async (request, client) =>
            {
                RagLog.WriteLine("[Action] parse_and_ingest → alias to file_ingest");
                var fakeReq = new RagSystem.Ws.WsRequest { Action = "file_ingest", Data = request.Data, RequestId = request.RequestId };
                if (RagSystem.Ws.RagActionHost.Instance.Router.TryGetHandler("file_ingest", out var h) && h != null)
                    return await h(fakeReq, client);
                return new WsResponse { Type = "error", Message = "file_ingest handler missing" };
            });

            // delete_entry → db_delete_entry
            RagActionHost.Instance.Router.Register("delete_entry", async (request, client) =>
            {
                RagLog.WriteLine("[Action] delete_entry → alias to db_delete_entry");
                var fakeReq = new RagSystem.Ws.WsRequest { Action = "db_delete_entry", Data = request.Data, RequestId = request.RequestId };
                if (RagSystem.Ws.RagActionHost.Instance.Router.TryGetHandler("db_delete_entry", out var h) && h != null)
                    return await h(fakeReq, client);
                return new WsResponse { Type = "error", Message = "db_delete_entry handler missing" };
            });

            // ingest: 单条文本入库（自动分块）
            RagActionHost.Instance.Router.Register("ingest", async (request, client) =>
            {
                var text = request.Data?.TryGetProperty("text", out var t) == true
                    ? t.GetString() ?? "" : "";
                var source = request.Data?.TryGetProperty("source", out var s) == true
                    ? s.GetString() ?? "direct" : "direct";
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                // 可选：分块参数（未传入时后端使用环境变量配置）
                int chunkSize = request.Data?.TryGetProperty("chunk_size", out var cs) == true
                    ? cs.GetInt32() : 0;
                int chunkOverlap = request.Data?.TryGetProperty("chunk_overlap", out var co) == true
                    ? co.GetInt32() : 0;

                // 标签参数
                List<string>? tags = null;
                var tagsElement = request.Data?.TryGetProperty("tags", out var te) == true ? te : (System.Text.Json.JsonElement?)null;
                if (tagsElement != null && tagsElement.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    tags = new List<string>();
                    foreach (var item in tagsElement.Value.EnumerateArray())
                    {
                        var tagStr = item.GetString();
                        if (!string.IsNullOrWhiteSpace(tagStr))
                            tags.Add(tagStr);
                    }
                    if (tags.Count == 0) tags = null;
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 text 参数"
                    };
                }

                RagLog.WriteLine($"[Action] ingest: 文本入库 (kb={kbId}, 长度={text.Length}, 来源={source}, tags={tags?.Count ?? 0}, chunk_size={chunkSize}, chunk_overlap={chunkOverlap})");
                await client.SendProgressAsync("ingest", $"开始入库，文本长度: {text.Length}");

                // 检查 embedding 指纹冲突：换模型会导致旧数据无法检索
                if (request.Data?.TryGetProperty("force", out var forceEl) != true || !forceEl.GetBoolean())
                {
                    var testVec = await EmbeddingService.Instance.GetEmbeddingAsync("__rag_fingerprint_probe__");
                    var curProv = ConfigManager.GetEnv("RAG_EMBEDDING_PROVIDER", "ollama");
                    var curModel = ConfigManager.GetEnv("RAG_EMBEDDING_MODEL_NAME", "");
                    var fpOk = KnowledgeBaseManager.Instance.TrySetEmbeddingFingerprint(kbId, curProv, curModel, testVec.Length);
                    if (!fpOk)
                    {
                        var (oldP, oldM, oldD) = KnowledgeBaseManager.Instance.GetEmbeddingFingerprint(kbId);
                        return new WsResponse
                        {
                            Type = "error",
                            Message = $"知识库 {kbId} 已用 [{oldP}/{oldM}/{oldD}维]，与当前 [{curProv}/{curModel}/{testVec.Length}维] 不匹配。" +
                                      $"若要换模型，请新建库或在调用时加 force=true 并配合重建库操作。",
                            Data = new
                            {
                                error_code = "EMBEDDING_MISMATCH",
                                old_provider = oldP, old_model = oldM, old_dim = oldD,
                                new_provider = curProv, new_model = curModel, new_dim = testVec.Length,
                                kb_id = kbId
                            }
                        };
                    }
                }

                try
                {
                    var result = await IngestService.Instance.IngestWithChunksAsync(text, source, tags, kbId, client, chunkSize, chunkOverlap);

                    return new WsResponse
                    {
                        Type = result.Success ? "response" : "error",
                        Message = result.Message,
                        Data = new
                        {
                            success = result.Success,
                            kb_id = kbId,
                            inserted = result.Inserted,
                            skipped = result.Skipped,
                            total_chunks = result.TotalChunks,
                            source = result.Source,
                            tags = tags ?? new List<string>(),
                            entries = result.Entries.Select(e => new
                            {
                                id = e.Id,
                                shard = e.Shard,
                                hash = e.Hash,
                                vector_dim = e.VectorDimension,
                                text_length = e.TextLength,
                                chunk_index = e.ChunkIndex,
                                total_chunks = e.TotalChunks
                            })
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"入库失败: {ex.Message}"
                    };
                }
            });

            // ingest_batch: 批量独立文本入库
            RagActionHost.Instance.Router.Register("ingest_batch", async (request, client) =>
            {
                var textsElement = request.Data?.TryGetProperty("texts", out var te) == true ? te : (System.Text.Json.JsonElement?)null;
                if (textsElement == null || textsElement.Value.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 texts 数组参数"
                    };
                }

                var texts = new List<string>();
                foreach (var item in textsElement.Value.EnumerateArray())
                {
                    var str = item.GetString();
                    if (str != null) texts.Add(str);
                }

                if (texts.Count == 0)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "texts 数组为空"
                    };
                }

                RagLog.WriteLine($"[Action] ingest_batch: 批量入库 (数量={texts.Count})");
                await client.SendProgressAsync("ingest_batch", $"开始批量入库，共 {texts.Count} 条");

                try
                {
                    var result = await IngestService.Instance.IngestBatchAsync(texts, "direct", client);

                    return new WsResponse
                    {
                        Type = result.Success ? "response" : "error",
                        Message = result.Message,
                        Data = new
                        {
                            success = result.Success,
                            inserted = result.Inserted,
                            skipped = result.Skipped,
                            entries = result.Entries.Select(e => new
                            {
                                id = e.Id,
                                shard = e.Shard,
                                hash = e.Hash,
                                vector_dim = e.VectorDimension,
                                text_length = e.TextLength
                            })
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"批量入库失败: {ex.Message}"
                    };
                }
            });

            // ingest_single: 单条文本直接入库（不分块）
            RagActionHost.Instance.Router.Register("ingest_single", async (request, client) =>
            {
                var text = request.Data?.TryGetProperty("text", out var t) == true
                    ? t.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(text))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 text 参数"
                    };
                }

                RagLog.WriteLine($"[Action] ingest_single: 单条入库 (长度={text.Length})");

                try
                {
                    var result = await IngestService.Instance.IngestSingleAsync(text, client);

                    return new WsResponse
                    {
                        Type = result.Success ? "response" : "error",
                        Message = result.Message,
                        Data = new
                        {
                            success = result.Success,
                            inserted = result.Inserted,
                            skipped = result.Skipped,
                            entries = result.Entries.Select(e => new
                            {
                                id = e.Id,
                                shard = e.Shard,
                                hash = e.Hash,
                                vector_dim = e.VectorDimension,
                                text_length = e.TextLength
                            })
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"入库失败: {ex.Message}"
                    };
                }
            });

            // db_status: 获取数据库状态（支持 kb_id="all" 聚合所有知识库）
            RagActionHost.Instance.Router.Register("db_status", async (request, client) =>
            {
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";
                RagLog.WriteLine($"[Action] db_status: 获取数据库状态 (kb={kbId})");

                if (kbId == "all")
                {
                    var allKbs = KnowledgeBaseManager.Instance.ListKnowledgeBases();
                    long totalDiskUsage = 0;
                    int totalShards = 0;
                    int totalEntries = 0;
                    int totalFtsDocs = 0;
                    int totalFtsTerms = 0;
                    var allShards = new List<object>();

                    foreach (var kbItem in allKbs)
                    {
                        try
                        {
                            var kbMgr = KnowledgeBaseManager.Instance.GetShardManager(kbItem.Id);
                            if (kbMgr == null) continue;

                            var kbMaster = kbMgr.GetMasterIndex();
                            var kbFtsStats = kbMgr.GetFTSStats();
                            long kbDiskUsage = GetDirectorySize(kbMgr.GetRagRootPath());

                            totalShards += kbMaster.Shards.Count;
                            totalEntries += kbMaster.TotalEntries;
                            totalFtsDocs += kbFtsStats.DocCount;
                            totalFtsTerms += kbFtsStats.TermCount;
                            totalDiskUsage += kbDiskUsage;

                            foreach (var s in kbMaster.Shards)
                            {
                                allShards.Add(new
                                {
                                    id = s.Id,
                                    kb_id = kbItem.Id,
                                    kb_name = kbItem.Name,
                                    entry_count = s.EntryCount,
                                    deleted_count = s.DeletedCount,
                                    is_readonly = s.IsReadOnly,
                                    created_at = s.CreatedAt,
                                    updated_at = s.UpdatedAt
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            RagLog.WriteLine($"[db_status] 聚合知识库 {kbItem.Id} 状态失败: {ex.Message}");
                        }
                    }

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"数据库状态: {totalShards} 个分片, {totalEntries} 条数据",
                        Data = new
                        {
                            kb_id = "all",
                            rag_path = KnowledgeBaseManager.Instance.GetKBRoot("default"),
                            total_shards = totalShards,
                            total_entries = totalEntries,
                            fts_docs = totalFtsDocs,
                            fts_terms = totalFtsTerms,
                            disk_usage_bytes = totalDiskUsage,
                            disk_usage_mb = Math.Round(totalDiskUsage / 1024.0 / 1024.0, 2),
                            shards = allShards
                        }
                    };
                }

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                var master = shardMgr.GetMasterIndex();
                var ftsStats = shardMgr.GetFTSStats();
                long diskUsage = GetDirectorySize(shardMgr.GetRagRootPath());

                return new WsResponse
                {
                    Type = "response",
                    Message = $"数据库状态: {master.Shards.Count} 个分片, {master.TotalEntries} 条数据",
                    Data = new
                    {
                        kb_id = kbId,
                        rag_path = shardMgr.GetRagRootPath(),
                        total_shards = master.Shards.Count,
                        total_entries = master.TotalEntries,
                        fts_docs = ftsStats.DocCount,
                        fts_terms = ftsStats.TermCount,
                        disk_usage_bytes = diskUsage,
                        disk_usage_mb = Math.Round(diskUsage / 1024.0 / 1024.0, 2),
                        shards = master.Shards.Select(s => new
                        {
                            id = s.Id,
                            kb_id = kbId,
                            kb_name = (KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId)?.Name) ?? kbId,
                            entry_count = s.EntryCount,
                            deleted_count = s.DeletedCount,
                            is_readonly = s.IsReadOnly,
                            created_at = s.CreatedAt,
                            updated_at = s.UpdatedAt
                        })
                    }
                };
            });

            // db_index: 获取主索引详情
            RagActionHost.Instance.Router.Register("db_index", async (request, client) =>
            {
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";
                RagLog.WriteLine($"[Action] db_index: 获取主索引 (kb={kbId})");

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                var master = shardMgr.GetMasterIndex();

                return new WsResponse
                {
                    Type = "response",
                    Message = "主索引获取成功",
                    Data = new
                    {
                        kb_id = kbId,
                        version = master.Version,
                        created_at = master.CreatedAt,
                        updated_at = master.UpdatedAt,
                        total_shards = master.TotalShards,
                        total_entries = master.TotalEntries,
                        shards = master.Shards
                    }
                };
            });

            // db_delete: 软删除条目
            RagActionHost.Instance.Router.Register("db_delete", async (request, client) =>
            {
                var shardId = request.Data?.TryGetProperty("shard_id", out var si) == true
                    ? si.GetString() ?? "" : "";
                var entryId = request.Data?.TryGetProperty("entry_id", out var ei) == true
                    ? ei.GetString() ?? "" : "";
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                if (string.IsNullOrWhiteSpace(entryId))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 entry_id 参数"
                    };
                }

                RagLog.WriteLine($"[Action] db_delete: 软删除 (kb={kbId}, 分片={shardId}, 条目={entryId})");

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                // 未指定分片时自动在所有分片中定位该条目
                if (string.IsNullOrWhiteSpace(shardId))
                {
                    if (!shardMgr.TryLocateEntry(entryId, out shardId, out _))
                    {
                        return new WsResponse { Type = "error", Message = "未找到该条目" };
                    }
                }

                bool ok = shardMgr.SoftDelete(shardId, entryId);

                return new WsResponse
                {
                    Type = ok ? "response" : "error",
                    Message = ok ? "已标记软删除" : "未找到该条目"
                };
            });

            // db_rebuild: 重建分片索引
            RagActionHost.Instance.Router.Register("db_rebuild", async (request, client) =>
            {
                var shardId = request.Data?.TryGetProperty("shard_id", out var si) == true
                    ? si.GetString() ?? "" : "";
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                await client.SendProgressAsync("db_rebuild", "正在重建分片索引...");

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                if (string.IsNullOrWhiteSpace(shardId))
                {
                    RagLog.WriteLine($"[Action] db_rebuild: 重建全部分片索引 (kb={kbId})");
                    shardMgr.RebuildAllShards();

                    return new WsResponse
                    {
                        Type = "response",
                        Message = "全部分片索引重建完成"
                    };
                }

                RagLog.WriteLine($"[Action] db_rebuild: 重建分片索引 (kb={kbId}, shard={shardId})");
                var index = shardMgr.RebuildShardIndex(shardId);

                return new WsResponse
                {
                    Type = "response",
                    Message = $"分片 {shardId} 索引重建完成: {index.Entries.Count} 条",
                    Data = new
                    {
                        kb_id = kbId,
                        shard_id = shardId,
                        entry_count = index.Entries.Count,
                        updated_at = index.UpdatedAt
                    }
                };
            });

            // db_read: 流式读取单条数据（按 UUID）
            RagActionHost.Instance.Router.Register("db_read", async (request, client) =>
            {
                var shardId = request.Data?.TryGetProperty("shard_id", out var si) == true
                    ? si.GetString() ?? "" : "";
                var entryId = request.Data?.TryGetProperty("entry_id", out var ei) == true
                    ? ei.GetString() ?? "" : "";
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                if (string.IsNullOrWhiteSpace(shardId) || string.IsNullOrWhiteSpace(entryId))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 shard_id 或 entry_id 参数"
                    };
                }

                RagLog.WriteLine($"[Action] db_read: 流式读取 (kb={kbId}, 分片={shardId}, 条目={entryId})");

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                var vector = shardMgr.ReadVector(shardId, entryId);
                var text = shardMgr.ReadSourceText(shardId, entryId);

                if (vector == null || text == null)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "未找到该条目或已被软删除"
                    };
                }

                return new WsResponse
                {
                    Type = "response",
                    Message = "读取成功",
                    Data = new
                    {
                        entry_id = entryId,
                        shard_id = shardId,
                        vector_dimension = vector.Length,
                        vector = vector,
                        text = text,
                        text_length = text.Length
                    }
                };
            });

            // vector_benchmark: 向量计算性能基准测试
            RagActionHost.Instance.Router.Register("vector_benchmark", async (request, client) =>
            {
                RagLog.WriteLine("[Action] vector_benchmark: 向量性能测试");
                await client.SendProgressAsync("vector_benchmark", "正在进行向量计算基准测试...");

                int dim = request.Data?.TryGetProperty("dimension", out var d) == true ? d.GetInt32() : 768;
                int count = request.Data?.TryGetProperty("count", out var c) == true ? c.GetInt32() : 1000;
                int iterations = request.Data?.TryGetProperty("iterations", out var it) == true ? it.GetInt32() : 100;

                // 生成随机测试数据
                var rng = new Random(42);
                var query = new float[dim];
                for (int i = 0; i < dim; i++) query[i] = (float)rng.NextDouble();

                var candidates = new List<SearchCandidate>();
                for (int j = 0; j < count; j++)
                {
                    var vec = new float[dim];
                    for (int i = 0; i < dim; i++) vec[i] = (float)rng.NextDouble();
                    candidates.Add(new SearchCandidate { Id = $"bench_{j}", Vector = vec });
                }

                // 基准测试
                double qps = VectorIndex.Benchmark(query, candidates, iterations);

                // Top-K 搜索测试
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var results = VectorIndex.Search(query, candidates, 5, 0);
                sw.Stop();

                string simdInfo = VectorIndex.SupportsAvx2 ? "AVX2" :
                                  VectorIndex.SupportsSse ? "SSE" : "Scalar";

                return new WsResponse
                {
                    Type = "response",
                    Message = $"基准测试完成: SIMD={simdInfo}, QPS={qps:F0}",
                    Data = new
                    {
                        simd_mode = simdInfo,
                        dimension = dim,
                        candidate_count = count,
                        iterations = iterations,
                        comparisons_per_second = Math.Round(qps, 0),
                        search_top5_ms = sw.Elapsed.TotalMilliseconds,
                        top_results = results.Select(r => new
                        {
                            id = r.Id,
                            score = Math.Round(r.Score, 4)
                        })
                    }
                };
            });
        }

        /// <summary>
        /// 注册非结构化文件处理模块的 WebSocket Action
        /// 
        /// 提供文件解析、数据审核、文件入库功能
        /// </summary>
        private static void RegisterUnstructuredActions()
        {
            // file_parse: 仅解析文件，不入库（预览用途）
            RagActionHost.Instance.Router.Register("file_parse", async (request, client) =>
            {
                var filePath = request.Data?.TryGetProperty("file_path", out var fp) == true
                    ? fp.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 file_path 参数"
                    };
                }

                try
                {
                    var sections = UnstructuredService.Instance.ParseFile(filePath);
                    
                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"解析完成: {sections.Count} 个段落",
                        Data = new
                        {
                            file_path = filePath,
                            total_sections = sections.Count,
                            total_chars = sections.Sum(s => s.Content?.Length ?? 0),
                            sections = sections.Select(s => new
                            {
                                heading = s.Heading,
                                content = s.Content,
                                level = s.Level,
                                content_length = s.Content?.Length ?? 0
                            })
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"文件解析失败: {ex.Message}"
                    };
                }
            });

            // file_audit: 解析并审核文件，返回审核报告（不入库）
            RagActionHost.Instance.Router.Register("file_audit", async (request, client) =>
            {
                var filePath = request.Data?.TryGetProperty("file_path", out var fp) == true
                    ? fp.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 file_path 参数"
                    };
                }

                try
                {
                    await client.SendProgressAsync("file_audit", $"开始审核文件: {Path.GetFileName(filePath)}");
                    
                    var sections = UnstructuredService.Instance.ParseFile(filePath);
                    var auditResult = UnstructuredService.Instance.AuditSections(sections, client);
                    var report = auditResult.GenerateReport();

                    RagLog.WriteLine(report);
                    await client.SendProgressAsync("file_audit", "审核完成");

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"审核完成: 通过 {auditResult.PassedCount}, 拒绝 {auditResult.RejectedCount}, 警告 {auditResult.WarningCount}",
                        Data = new
                        {
                            file_path = filePath,
                            total_sections = auditResult.TotalCount,
                            passed_count = auditResult.PassedCount,
                            rejected_count = auditResult.RejectedCount,
                            warning_count = auditResult.WarningCount,
                            has_severe_issues = auditResult.HasSevereIssues,
                            report = report,
                            rejected_details = auditResult.RejectedSections.Select(r => new
                            {
                                heading = r.Heading,
                                content_length = r.ContentLength,
                                garble_rate = r.GarbleRate,
                                issues = r.Issues.Select(i => new
                                {
                                    type = i.Type,
                                    severity = i.Severity.ToString(),
                                    message = i.Message,
                                    sample = i.Sample
                                })
                            }),
                            warning_details = auditResult.WarningSections.Select(w => new
                            {
                                heading = w.Heading,
                                content_length = w.ContentLength,
                                garble_rate = w.GarbleRate,
                                issues = w.Issues.Select(i => new
                                {
                                    type = i.Type,
                                    severity = i.Severity.ToString(),
                                    message = i.Message
                                })
                            })
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"文件审核失败: {ex.Message}"
                    };
                }
            });

            // file_ingest: 解析文件 → 审核 → 入库（完整流程）
            RagActionHost.Instance.Router.Register("file_ingest", async (request, client) =>
            {
                var filePath = request.Data?.TryGetProperty("file_path", out var fp) == true
                    ? fp.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 file_path 参数"
                    };
                }

                RagLog.WriteLine($"[Action] file_ingest: 文件入库 ({filePath})");
                await client.SendProgressAsync("file_ingest", $"开始处理文件: {Path.GetFileName(filePath)}");

                try
                {
                    var result = await UnstructuredService.Instance.IngestFileAsync(filePath, client);

                    return new WsResponse
                    {
                        Type = result.Success ? "response" : "error",
                        Message = result.Message,
                        Data = new
                        {
                            success = result.Success,
                            file_path = result.FilePath,
                            file_extension = result.FileExtension,
                            file_size_bytes = result.FileSizeBytes,
                            total_sections = result.TotalSections,
                            total_raw_chars = result.TotalRawChars,
                            ingest_chunks = result.IngestChunks,
                            elapsed_ms = result.ElapsedMs,
                            audit = result.AuditResult != null ? new
                            {
                                total = result.AuditResult.TotalCount,
                                passed = result.AuditResult.PassedCount,
                                rejected = result.AuditResult.RejectedCount,
                                warning = result.AuditResult.WarningCount,
                                has_severe_issues = result.AuditResult.HasSevereIssues,
                                report = result.AuditResult.GenerateReport()
                            } : null,
                            ingest = result.IngestResult != null ? new
                            {
                                success = result.IngestResult.Success,
                                inserted = result.IngestResult.Inserted,
                                skipped = result.IngestResult.Skipped,
                                message = result.IngestResult.Message
                            } : null
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"文件入库失败: {ex.Message}"
                    };
                }
            });

            // file_ingest_batch: 批量文件入库
            RagActionHost.Instance.Router.Register("file_ingest_batch", async (request, client) =>
            {
                var pathsElement = request.Data?.TryGetProperty("file_paths", out var pe) == true
                    ? pe : (System.Text.Json.JsonElement?)null;

                if (pathsElement == null || pathsElement.Value.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 file_paths 数组参数"
                    };
                }

                var filePaths = new List<string>();
                foreach (var item in pathsElement.Value.EnumerateArray())
                {
                    var str = item.GetString();
                    if (str != null) filePaths.Add(str);
                }

                if (filePaths.Count == 0)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "file_paths 数组为空"
                    };
                }

                RagLog.WriteLine($"[Action] file_ingest_batch: 批量文件入库 ({filePaths.Count} 个文件)");
                await client.SendProgressAsync("file_ingest_batch", $"开始批量处理 {filePaths.Count} 个文件");

                try
                {
                    var results = await UnstructuredService.Instance.IngestFilesAsync(filePaths, client);

                    var successCount = results.Count(r => r.Success);
                    var failedCount = results.Count(r => !r.Success);
                    var totalInserted = results.Where(r => r.Success).Sum(r => r.IngestResult?.Inserted ?? 0);
                    var totalSkipped = results.Where(r => r.Success).Sum(r => r.IngestResult?.Skipped ?? 0);

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"批量入库完成: {successCount}/{filePaths.Count} 成功, 插入 {totalInserted} 条, 跳过 {totalSkipped} 条",
                        Data = new
                        {
                            total_files = filePaths.Count,
                            success_count = successCount,
                            failed_count = failedCount,
                            total_inserted = totalInserted,
                            total_skipped = totalSkipped,
                            files = results.Select(r => new
                            {
                                file_path = r.FilePath,
                                success = r.Success,
                                message = r.Message,
                                sections = r.TotalSections,
                                chunks = r.IngestChunks,
                                elapsed_ms = r.ElapsedMs,
                                audit_passed = r.AuditResult?.PassedCount ?? 0,
                                audit_rejected = r.AuditResult?.RejectedCount ?? 0,
                                ingest_inserted = r.IngestResult?.Inserted ?? 0
                            })
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"批量文件入库失败: {ex.Message}"
                    };
                }
            });
        }

        /// <summary>
        /// 注册向量召回检索模块的 WebSocket Action
        /// </summary>
        private static void RegisterRecallActions()
        {
            // recall: 完整召回流程 (文本 → 向量化 → 向量检索 → 可选重排序 → 返回结果)
            RagActionHost.Instance.Router.Register("recall", async (request, client) =>
            {
                var query = request.Data?.TryGetProperty("query", out var q) == true
                    ? q.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(query))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 query 参数"
                    };
                }

                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                int topK = request.Data?.TryGetProperty("top_k", out var tk) == true
                    ? tk.GetInt32() : ConfigManager.Instance.Config.Service.RecallTopK;

                float threshold = request.Data?.TryGetProperty("threshold", out var th) == true
                    ? (float)th.GetDouble() : (float)ConfigManager.Instance.Config.Service.RecallSimilarityThreshold;

                bool useRerank = request.Data?.TryGetProperty("rerank", out var rr) == true
                    ? rr.GetBoolean() : true;

                // 缓存控制参数
                bool useCache = request.Data?.TryGetProperty("use_cache", out var uc) == true
                    ? uc.GetBoolean() : true;  // 默认使用缓存
                
                bool deepSearch = request.Data?.TryGetProperty("deep_search", out var ds) == true
                    ? ds.GetBoolean() : false;  // 深度查询模式（跳过缓存）

                // 标签筛选
                List<string>? tags = null;
                var tagsElement = request.Data?.TryGetProperty("tags", out var te) == true ? te : (System.Text.Json.JsonElement?)null;
                if (tagsElement != null && tagsElement.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    tags = new List<string>();
                    foreach (var item in tagsElement.Value.EnumerateArray())
                    {
                        var tagStr = item.GetString();
                        if (!string.IsNullOrWhiteSpace(tagStr))
                            tags.Add(tagStr);
                    }
                    if (tags.Count == 0) tags = null;
                }

                // 深度查询时强制禁用缓存
                if (deepSearch)
                {
                    useCache = false;
                }

                RagLog.WriteLine($"[Action] recall: 召回检索 (kb={kbId}, query='{query.Substring(0, Math.Min(50, query.Length))}...', topK={topK}, threshold={threshold}, rerank={useRerank}, cache={useCache}, deep={deepSearch}, tags={tags?.Count ?? 0})");

                var sw = System.Diagnostics.Stopwatch.StartNew();

                try
                {
                    var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                    if (shardMgr == null)
                    {
                        return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                    }

                    // Step 1: 文本向量化
                    await client.SendProgressAsync("recall", "Step 1/3: 正在生成查询向量...");
                    var queryVector = await EmbeddingService.Instance.GetEmbeddingAsync(query);

                    // Step 2: 全分片向量检索 + 按需加载文本（多线程加速 + 缓存）
                    await client.SendProgressAsync("recall", $"Step 2/3: 向量检索中 (topK={topK})...");
                    var recallResults = shardMgr.Recall(
                        queryVector, 
                        query,  // 传入查询文本用于缓存
                        topK * 2,  // 多召回一些用于重排序
                        threshold,
                        useCache: useCache,
                        tags: tags
                    );

                    // 缓存命中的结果只有 id/score/text：补齐分片、元数据与关联组，保证关联图片不丢失
                    if (recallResults.Any(r => string.IsNullOrEmpty(r.ShardId)))
                    {
                        shardMgr.FillResultDetails(recallResults);
                    }

                    if (recallResults.Count == 0)
                    {
                        sw.Stop();
                        return new WsResponse
                        {
                            Type = "response",
                            Message = "未找到匹配结果",
                            Data = new
                            {
                                query = query,
                                kb_id = kbId,
                                results = Array.Empty<object>(),
                                total = 0,
                                elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                                embedding_dim = queryVector.Length
                            }
                        };
                    }

                    // Step 3: 可选重排序（未配置或调用失败时优雅降级，保留向量相似度排序）
                    var rerankApplied = false;
                    string rerankReason = "";
                    var ordered = new List<SearchResult>();
                    var rerankScores = new List<float>();

                    if (useRerank && recallResults.Count > 1)
                    {
                        await client.SendProgressAsync("recall", $"Step 3/3: 重排序中 ({recallResults.Count} 条候选)...");
                        try
                        {
                            var documents = recallResults.Select(r => r.Text).ToList();
                            var rerankResults = await RerankService.Instance.RerankAsync(query, documents, topK);
                            foreach (var ranked in rerankResults)
                            {
                                ordered.Add(recallResults[ranked.Index]);
                                rerankScores.Add(ranked.Score);
                            }

                            rerankApplied = true;
                        }
                        catch (RerankNotConfiguredException ex)
                        {
                            rerankReason = ex.Message;
                        }
                        catch (Exception ex)
                        {
                            rerankReason = $"重排序接口调用失败，已按向量相似度返回：{ex.Message}";
                        }

                        if (!rerankApplied)
                        {
                            ordered = recallResults.Take(topK).ToList();
                        }
                    }
                    else
                    {
                        ordered = recallResults.Take(topK).ToList();
                        if (useRerank)
                        {
                            rerankReason = "候选不足 2 条，无需重排序";
                        }
                    }

                    // 关联图片：按命中条目的关联组查出同批次入库的图片（没有关联图片时返回空列表）
                    var groupIds = ordered.Select(r => r.GroupId).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct().ToList();
                    var relatedImages = groupIds.Count > 0
                        ? MixedService.Instance.GetRelatedImages(kbId, groupIds)
                        : new List<RelatedItem>();
                    var imagesByGroup = relatedImages
                        .GroupBy(i => i.GroupId, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

                    var finalResults = new List<object>();
                    for (var i = 0; i < ordered.Count; i++)
                    {
                        var r = ordered[i];
                        var item = new Dictionary<string, object?>
                        {
                            ["id"] = r.Id,
                            ["text"] = r.Text,
                            ["shard_id"] = r.ShardId,
                            ["text_length"] = r.Text.Length,
                            ["source"] = r.Source,
                            ["category"] = r.Category,
                            ["tags"] = r.Tags,
                            ["chunk_index"] = r.ChunkIndex,
                            ["total_chunks"] = r.TotalChunks,
                            ["timestamp"] = r.Timestamp,
                            ["kind"] = r.Kind,
                            ["group_id"] = r.GroupId,
                            ["images"] = imagesByGroup.TryGetValue(r.GroupId, out var groupImages)
                                ? groupImages.Select(img => new
                                {
                                    id = img.Id,
                                    name = img.ImageName,
                                    mime = img.ImageMime,
                                    width = img.ImageWidth,
                                    height = img.ImageHeight,
                                    bytes = img.ImageBytes,
                                    caption = img.Text,
                                    url = $"/api/rag/image?kb_id={Uri.EscapeDataString(kbId)}&entry_id={img.Id}"
                                }).ToList()
                                : new List<object>()
                        };

                        if (rerankApplied)
                        {
                            item["vector_score"] = Math.Round(r.Score, 4);
                            item["rerank_score"] = Math.Round(rerankScores[i], 4);
                        }
                        else
                        {
                            item["score"] = Math.Round(r.Score, 4);
                        }

                        finalResults.Add(item);
                    }

                    sw.Stop();

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"召回完成: {finalResults.Count} 条结果, 耗时 {sw.Elapsed.TotalMilliseconds:F0}ms",
                        Data = new
                        {
                            query = query,
                            kb_id = kbId,
                            results = finalResults,
                            total = finalResults.Count,
                            elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                            embedding_dim = queryVector.Length,
                            reranked = rerankApplied,
                            rerank = new
                            {
                                requested = useRerank,
                                applied = rerankApplied,
                                reason = rerankReason
                            }
                        }
                    };
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"召回失败: {ex.Message}"
                    };
                }
            });

            // keyword_search: 关键词查询（提取关键词后用 FTS 检索，不走向量）
            RagActionHost.Instance.Router.Register("keyword_search", async (request, client) =>
            {
                var query = request.Data?.TryGetProperty("query", out var q) == true
                    ? q.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(query))
                {
                    return new WsResponse { Type = "error", Message = "缺少 query 参数" };
                }

                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                int topK = request.Data?.TryGetProperty("top_k", out var tk) == true
                    ? tk.GetInt32() : ConfigManager.Instance.Config.Service.RecallTopK;

                double minScore = request.Data?.TryGetProperty("min_score", out var ms) == true
                    ? ms.GetDouble() : 0.0;

                bool useRerank = request.Data?.TryGetProperty("rerank", out var rr) == true
                    ? rr.GetBoolean() : false;

                bool extractOnly = request.Data?.TryGetProperty("extract_only", out var eo) == true
                    ? eo.GetBoolean() : false;

                RagLog.WriteLine($"[Action] keyword_search: 关键词查询 (kb={kbId}, query='{query.Substring(0, Math.Min(50, query.Length))}...', topK={topK})");

                var sw = System.Diagnostics.Stopwatch.StartNew();

                try
                {
                    var keywords = KeywordExtractor.Extract(query);
                    await client.SendProgressAsync("keyword_search",
                        $"提取到 {keywords.Count} 个关键词: {string.Join(", ", keywords.Take(10))}");

                    if (extractOnly)
                    {
                        sw.Stop();
                        return new WsResponse
                        {
                            Type = "response",
                            Message = $"提取到 {keywords.Count} 个关键词",
                            Data = new
                            {
                                query = query,
                                keywords = keywords,
                                elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                            }
                        };
                    }

                    var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                    if (shardMgr == null)
                    {
                        return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                    }

                    if (keywords.Count == 0)
                    {
                        sw.Stop();
                        return new WsResponse
                        {
                            Type = "response",
                            Message = "未提取到关键词",
                            Data = new
                            {
                                query = query,
                                keywords = Array.Empty<string>(),
                                results = Array.Empty<object>(),
                                total = 0,
                                elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                            }
                        };
                    }

                    // 用每个关键词分别 FTS 检索，合并去重
                    var docScores = new Dictionary<string, double>();
                    var docMatchedKeywords = new Dictionary<string, List<string>>();
                    var docTextCache = new Dictionary<string, string>();
                    var docShardCache = new Dictionary<string, string>();

                    foreach (var kw in keywords)
                    {
                        await client.SendProgressAsync("keyword_search", $"正在检索关键词: {kw}...");
                        var ftsResults = shardMgr.SearchFTS(kw, topK * 2);

                        foreach (var fr in ftsResults)
                        {
                            if (!docScores.ContainsKey(fr.Id))
                            {
                                docScores[fr.Id] = 0;
                                docMatchedKeywords[fr.Id] = new List<string>();
                                docTextCache[fr.Id] = fr.Text;
                                docShardCache[fr.Id] = fr.ShardId;
                            }
                            docScores[fr.Id] += fr.Score;
                            if (!docMatchedKeywords[fr.Id].Contains(kw))
                                docMatchedKeywords[fr.Id].Add(kw);
                        }
                    }

                    var rankedResults = docScores
                        .Where(kv => kv.Value >= minScore)
                        .OrderByDescending(kv => kv.Value)
                        .Take(topK)
                        .ToList();

                    var finalResults = new List<object>();
                    var rerankApplied = false;
                    string rerankReason = "";

                    if (useRerank && rankedResults.Count > 1)
                    {
                        await client.SendProgressAsync("keyword_search",
                            $"重排序 {rankedResults.Count} 条候选...");
                        var documents = rankedResults
                            .Select(kv => docTextCache[kv.Key])
                            .ToList();

                        try
                        {
                            var rerankResults = await RerankService.Instance.RerankAsync(query, documents, topK);

                            finalResults = rerankResults.Select(rr =>
                            {
                                var docId = rankedResults[rr.Index].Key;
                                return (object)new
                                {
                                    id = docId,
                                    text = docTextCache[docId],
                                    fts_score = Math.Round(rankedResults[rr.Index].Value, 4),
                                    rerank_score = Math.Round(rr.Score, 4),
                                    matched_keywords = docMatchedKeywords[docId],
                                    keyword_count = docMatchedKeywords[docId].Count,
                                    shard_id = docShardCache[docId],
                                    text_length = docTextCache[docId].Length
                                };
                            }).ToList();
                            rerankApplied = true;
                        }
                        catch (RerankNotConfiguredException ex)
                        {
                            rerankReason = ex.Message;
                        }
                        catch (Exception ex)
                        {
                            rerankReason = $"重排序接口调用失败，已按关键词得分返回：{ex.Message}";
                        }
                    }

                    if (!rerankApplied)
                    {
                        finalResults = rankedResults.Select(kv => (object)new
                        {
                            id = kv.Key,
                            text = docTextCache[kv.Key],
                            score = Math.Round(kv.Value, 4),
                            matched_keywords = docMatchedKeywords[kv.Key],
                            keyword_count = docMatchedKeywords[kv.Key].Count,
                            shard_id = docShardCache[kv.Key],
                            text_length = docTextCache[kv.Key].Length
                        }).ToList();
                    }

                    sw.Stop();

                    return new WsResponse
                    {
                        Type = "response",
                        Message = $"关键词查询完成: {finalResults.Count} 条结果, 耗时 {sw.Elapsed.TotalMilliseconds:F0}ms",
                        Data = new
                        {
                            query = query,
                            kb_id = kbId,
                            keywords = keywords,
                            results = finalResults,
                            total = finalResults.Count,
                            elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                            reranked = rerankApplied,
                            rerank = new
                            {
                                requested = useRerank,
                                applied = rerankApplied,
                                reason = rerankReason
                            }
                        }
                    };
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    return new WsResponse
                    {
                        Type = "error",
                        Message = $"关键词查询失败: {ex.Message}"
                    };
                }
            });

            // recall_direct: 直接向量检索（调试用，跳过 embedding 和 rerank）
            RagActionHost.Instance.Router.Register("recall_direct", async (request, client) =>
            {
                var shardId = request.Data?.TryGetProperty("shard_id", out var si) == true
                    ? si.GetString() ?? "" : "";
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                if (string.IsNullOrWhiteSpace(shardId))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 shard_id 参数"
                    };
                }

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                // 从分片中随机取一条向量作为查询（用于调试）
                var candidates = shardMgr.GetShardCandidates(shardId);
                if (candidates.Count == 0)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "该分片无数据"
                    };
                }

                // 用第一条向量查询
                var queryVec = candidates[0].Vector;
                int topK = request.Data?.TryGetProperty("top_k", out var tk) == true ? tk.GetInt32() : 5;

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var results = VectorIndex.Search(queryVec, candidates, topK, 0);
                sw.Stop();

                // 加载文本
                var masterIndex = shardMgr.GetMasterIndex();
                var shard = masterIndex.Shards.FirstOrDefault(s => s.Id == shardId);
                var texts = shard != null
                    ? shardMgr.BatchReadSourceText(shard.Id, results.Select(r => r.Id).ToList())
                    : new Dictionary<string, string>();

                return new WsResponse
                {
                    Type = "response",
                    Message = $"直接检索完成: {results.Count} 条, 耗时 {sw.Elapsed.TotalMilliseconds:F2}ms",
                    Data = new
                    {
                        kb_id = kbId,
                        query_id = candidates[0].Id,
                        shard_id = shardId,
                        total_candidates = candidates.Count,
                        results = results.Select(r => new
                        {
                            id = r.Id,
                            score = Math.Round(r.Score, 4),
                            text = texts.ContainsKey(r.Id) ? texts[r.Id] : "(无文本)",
                            text_length = texts.ContainsKey(r.Id) ? texts[r.Id].Length : 0
                        }),
                        elapsed_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                    }
                };
            });

            // recall_stats: 召回模块统计信息
            RagActionHost.Instance.Router.Register("recall_stats", async (request, client) =>
            {
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                RagLog.WriteLine($"[Action] recall_stats: 获取召回统计 (kb={kbId})");

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                var masterIndex = shardMgr.GetMasterIndex();
                int totalVectors = 0;
                var shardStats = new List<object>();

                foreach (var shard in masterIndex.Shards)
                {
                    var candidates = shardMgr.GetShardCandidates(shard.Id);
                    totalVectors += candidates.Count;

                    int vectorDim = candidates.Count > 0 ? candidates[0].Vector.Length : 0;
                    long vectorBytes = (long)candidates.Count * (4 + vectorDim * 4); // dim(int) + floats

                    shardStats.Add(new
                    {
                        shard_id = shard.Id,
                        vector_count = candidates.Count,
                        vector_dim = vectorDim,
                        vector_data_mb = Math.Round(vectorBytes / 1024.0 / 1024.0, 2),
                        simd_mode = VectorIndex.SupportsAvx2 ? "AVX2" :
                                    VectorIndex.SupportsSse ? "SSE" : "Scalar"
                    });
                }

                return new WsResponse
                {
                    Type = "response",
                    Message = $"统计: {totalVectors} 个向量, {masterIndex.Shards.Count} 个分片",
                    Data = new
                    {
                        kb_id = kbId,
                        total_vectors = totalVectors,
                        total_shards = masterIndex.Shards.Count,
                        simd_support = VectorIndex.SupportsAvx2 ? "AVX2" :
                                      VectorIndex.SupportsSse ? "SSE" : "Scalar",
                        recall_config = new
                        {
                            top_k = ConfigManager.Instance.Config.Service.RecallTopK,
                            threshold = ConfigManager.Instance.Config.Service.RecallSimilarityThreshold,
                            temperature = ConfigManager.Instance.Config.Service.RecallTemperature
                        },
                        shards = shardStats
                    }
                };
            });
        }

        /// <summary>
        /// 注册线程管理器模块的 WebSocket Action
        /// </summary>
        private static void RegisterThreadPoolActions()
        {
            // thread_status: 获取线程管理器状态
            RagActionHost.Instance.Router.Register("thread_status", async (request, client) =>
            {
                RagLog.WriteLine("[Action] thread_status: 获取线程管理器状态");

                var status = ThreadPoolManager.Instance.GetStatus();

                return new WsResponse
                {
                    Type = "response",
                    Message = $"线程池状态: 写={status.ActiveWriteCount}/{status.MaxWriteConcurrency}, 读={status.ActiveReadCount}/{status.MaxReadConcurrency}",
                    Data = new
                    {
                        max_write_concurrency = status.MaxWriteConcurrency,
                        max_read_concurrency = status.MaxReadConcurrency,
                        active_write_count = status.ActiveWriteCount,
                        active_read_count = status.ActiveReadCount,
                        pending_tasks = status.PendingTasks,
                        running_tasks = status.RunningTasks,
                        completed_tasks = status.CompletedTasks,
                        failed_tasks = status.FailedTasks,
                        cancelled_tasks = status.CancelledTasks,
                        cpu_cores = status.CpuCores,
                        total_memory_mb = status.TotalMemoryMB,
                        available_memory_mb = status.AvailableMemoryMB,
                        uptime_seconds = status.UptimeSeconds,
                        is_write_locked = status.IsWriteLocked,
                        read_lock_count = status.ReadLockCount
                    }
                };
            });

            // thread_tasks: 获取所有任务状态
            RagActionHost.Instance.Router.Register("thread_tasks", async (request, client) =>
            {
                RagLog.WriteLine("[Action] thread_tasks: 获取任务列表");

                var tasks = ThreadPoolManager.Instance.GetTaskStatuses();

                return new WsResponse
                {
                    Type = "response",
                    Message = $"共 {tasks.Count} 个任务",
                    Data = new
                    {
                        total = tasks.Count,
                        tasks = tasks
                    }
                };
            });

            // thread_cancel: 取消指定任务
            RagActionHost.Instance.Router.Register("thread_cancel", async (request, client) =>
            {
                var taskId = request.Data?.TryGetProperty("task_id", out var ti) == true
                    ? ti.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(taskId))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 task_id 参数"
                    };
                }

                RagLog.WriteLine($"[Action] thread_cancel: 取消任务 (id={taskId})");

                bool ok = ThreadPoolManager.Instance.CancelTask(taskId);

                return new WsResponse
                {
                    Type = ok ? "response" : "error",
                    Message = ok ? "任务取消请求已发送" : "未找到该任务"
                };
            });

            // thread_adjust: 动态调整写并发数
            RagActionHost.Instance.Router.Register("thread_adjust", async (request, client) =>
            {
                var newMax = request.Data?.TryGetProperty("max_write_concurrency", out var mc) == true
                    ? mc.GetInt32() : 0;

                if (newMax < 1 || newMax > 32)
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "max_write_concurrency 必须在 1-32 之间"
                    };
                }

                RagLog.WriteLine($"[Action] thread_adjust: 调整写并发数为 {newMax}");

                ThreadPoolManager.Instance.AdjustWriteConcurrency(newMax);

                var status = ThreadPoolManager.Instance.GetStatus();

                return new WsResponse
                {
                    Type = "response",
                    Message = $"写并发已调整为 {newMax}",
                    Data = new
                    {
                        max_write_concurrency = status.MaxWriteConcurrency,
                        max_read_concurrency = status.MaxReadConcurrency
                    }
                };
            });
        }

        private static void RegisterBackupActions()
        {
            // alist_login: 用用户名/密码自动登录 Alist 获取 Token
            RagActionHost.Instance.Router.Register("alist_login", async (request, client) =>
            {
                RagLog.WriteLine("[Action] alist_login: 尝试用用户名/密码登录 Alist");
                var (ok, token, msg) = await AlistBackupManager.Instance.LoginAndGetTokenAsync();
                if (ok)
                {
                    return new WsResponse
                    {
                        Type = "response",
                        Message = msg,
                        Data = new
                        {
                            success = true,
                            message = msg,
                            token_preview = token.Length > 12 ? token[..12] + "..." : token
                        }
                    };
                }
                else
                {
                    return new WsResponse { Type = "error", Message = msg };
                }
            });

            // backup_now: 立即执行备份
            RagActionHost.Instance.Router.Register("backup_now", async (request, client) =>
            {
                var forceFull = request.Data?.TryGetProperty("force_full", out var ff) == true
                    ? ff.GetBoolean() : false;

                RagLog.WriteLine($"[Action] backup_now: 执行备份 (forceFull={forceFull})");
                await client.SendProgressAsync("backup_now", "正在执行备份...");

                var result = await AlistBackupManager.Instance.BackupAsync(forceFull);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        total_shards = result.TotalShards,
                        changed_shards = result.ChangedShards,
                        zip_hash = result.ZipHash,
                        zip_size = result.ZipSize,
                        remote_path = result.RemotePath
                    }
                };
            });

            // backup_list: 列出所有备份
            RagActionHost.Instance.Router.Register("backup_list", async (request, client) =>
            {
                RagLog.WriteLine("[Action] backup_list: 列出备份");
                await client.SendProgressAsync("backup_list", "正在获取备份列表...");

                var backups = await AlistBackupManager.Instance.ListBackupsAsync();

                return new WsResponse
                {
                    Type = "response",
                    Message = $"共 {backups.Count} 个备份",
                    Data = new
                    {
                        total = backups.Count,
                        backups = backups.Select(b => new
                        {
                            file_name = b.FileName,
                            remote_path = b.RemotePath,
                            size = b.Size,
                            modified_time = b.ModifiedTime,
                            date = b.Date
                        }).ToList()
                    }
                };
            });

            // backup_restore: 恢复到指定备份
            RagActionHost.Instance.Router.Register("backup_restore", async (request, client) =>
            {
                var remotePath = request.Data?.TryGetProperty("remote_path", out var rp) == true
                    ? rp.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(remotePath))
                {
                    return new WsResponse
                    {
                        Type = "error",
                        Message = "缺少 remote_path 参数"
                    };
                }

                RagLog.WriteLine($"[Action] backup_restore: 恢复备份 ({remotePath})");
                await client.SendProgressAsync("backup_restore", "正在恢复备份，这可能需要几分钟...");

                var result = await AlistBackupManager.Instance.RestoreAsync(remotePath);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        restored_hash = result.RestoredHash
                    }
                };
            });

            // backup_cleanup: 清理旧备份
            RagActionHost.Instance.Router.Register("backup_cleanup", async (request, client) =>
            {
                var keepCount = request.Data?.TryGetProperty("keep_count", out var kc) == true
                    ? kc.GetInt32() : 10;

                RagLog.WriteLine($"[Action] backup_cleanup: 清理旧备份 (保留 {keepCount} 个)");
                await client.SendProgressAsync("backup_cleanup", "正在清理旧备份...");

                var deletedCount = await AlistBackupManager.Instance.CleanupOldBackupsAsync(keepCount);

                return new WsResponse
                {
                    Type = "response",
                    Message = $"已删除 {deletedCount} 个旧备份",
                    Data = new
                    {
                        deleted_count = deletedCount,
                        keep_count = keepCount
                    }
                };
            });

            // backup_status: 获取备份状态
            RagActionHost.Instance.Router.Register("backup_status", async (request, client) =>
            {
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";

                RagLog.WriteLine($"[Action] backup_status: 获取备份状态 (kb={kbId})");

                var config = ConfigManager.Instance.Config.Service;
                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                var ragRoot = shardMgr.GetRagRootPath();
                var statePath = Path.Combine(ragRoot, ".backup_state.json");

                BackupState? state = null;
                if (File.Exists(statePath))
                {
                    try
                    {
                        var json = File.ReadAllText(statePath);
                        state = System.Text.Json.JsonSerializer.Deserialize<BackupState>(json);
                    }
                    catch { }
                }

                return new WsResponse
                {
                    Type = "response",
                    Message = "备份状态已获取",
                    Data = new
                    {
                        kb_id = kbId,
                        alist_api_url = config.AlistApiUrl,
                        alist_backup_storage_name = config.AlistBackupStorageName,
                        alist_backup_remote_path = config.AlistBackupRemotePath,
                        alist_backup_interval_hours = config.AlistBackupIntervalHours,
                        last_backup_time = state?.LastBackupTime,
                        last_zip_hash = state?.LastZipHash ?? "",
                        tracked_shards = state?.Shards.Count ?? 0,
                        config_loaded = !string.IsNullOrEmpty(config.AlistApiUrl)
                    }
                };
            });

            // ====== 多知识库备份/回滚接口 ======

            // backup_kb: 按知识库备份
            RagActionHost.Instance.Router.Register("backup_kb", async (request, client) =>
            {
                var kbId = request.Data?.TryGetProperty("kb_id", out var k) == true
                    ? k.GetString() ?? "default" : "default";
                var forceFull = request.Data?.TryGetProperty("force_full", out var ff) == true
                    && ff.GetBoolean();

                RagLog.WriteLine($"[Action] backup_kb: 备份知识库 {kbId} (forceFull={forceFull})");
                await client.SendProgressAsync("backup_kb", $"正在备份知识库 {kbId}...");

                var result = await AlistBackupManager.Instance.BackupKbAsync(kbId, forceFull);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        kb_id = result.KbId,
                        total_shards = result.TotalShards,
                        changed_shards = result.ChangedShards,
                        zip_hash = result.ZipHash,
                        zip_size = result.ZipSize,
                        remote_path = result.RemotePath
                    }
                };
            });

            // restore_kb: 按知识库回滚
            RagActionHost.Instance.Router.Register("restore_kb", async (request, client) =>
            {
                var kbId = request.Data?.TryGetProperty("kb_id", out var k) == true
                    ? k.GetString() ?? "" : "";
                var remotePath = request.Data?.TryGetProperty("remote_path", out var rp) == true
                    ? rp.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(kbId))
                {
                    return new WsResponse { Type = "error", Message = "缺少 kb_id 参数" };
                }
                if (string.IsNullOrWhiteSpace(remotePath))
                {
                    return new WsResponse { Type = "error", Message = "缺少 remote_path 参数" };
                }

                RagLog.WriteLine($"[Action] restore_kb: 恢复知识库 {kbId} ({remotePath})");
                await client.SendProgressAsync("restore_kb", $"正在恢复知识库 {kbId}，这可能需要几分钟...");

                var result = await AlistBackupManager.Instance.RestoreKbAsync(kbId, remotePath);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        kb_id = result.KbId,
                        restored_hash = result.RestoredHash
                    }
                };
            });

            // list_kb_backups: 列出指定知识库的备份
            RagActionHost.Instance.Router.Register("list_kb_backups", async (request, client) =>
            {
                var kbId = request.Data?.TryGetProperty("kb_id", out var k) == true
                    ? k.GetString() ?? "default" : "default";

                RagLog.WriteLine($"[Action] list_kb_backups: 列出知识库 {kbId} 的备份");
                await client.SendProgressAsync("list_kb_backups", "正在获取备份列表...");

                var backups = await AlistBackupManager.Instance.ListKbBackupsAsync(kbId);

                return new WsResponse
                {
                    Type = "response",
                    Message = $"知识库 {kbId} 共 {backups.Count} 个备份",
                    Data = new
                    {
                        kb_id = kbId,
                        backups = backups.Select(b => new
                        {
                            file_name = b.FileName,
                            remote_path = b.RemotePath,
                            size = b.Size,
                            size_mb = Math.Round(b.Size / 1024.0 / 1024.0, 2),
                            modified_time = b.ModifiedTime,
                            date = b.Date
                        })
                    }
                };
            });

            // backup_all: 全库批量备份
            RagActionHost.Instance.Router.Register("backup_all", async (request, client) =>
            {
                var forceFull = request.Data?.TryGetProperty("force_full", out var ff) == true
                    && ff.GetBoolean();

                RagLog.WriteLine($"[Action] backup_all: 全库批量备份 (forceFull={forceFull})");
                await client.SendProgressAsync("backup_all", "正在全库批量备份，请稍候...");

                var result = await AlistBackupManager.Instance.BackupAllAsync(forceFull);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        elapsed_seconds = result.ElapsedSeconds,
                        results = result.Results.ToDictionary(
                            r => r.Key,
                            r => new
                            {
                                success = r.Value.Success,
                                message = r.Value.Message,
                                total_shards = r.Value.TotalShards,
                                changed_shards = r.Value.ChangedShards,
                                zip_hash = r.Value.ZipHash,
                                remote_path = r.Value.RemotePath
                            }
                        )
                    }
                };
            });

            // create_backup_all: 创建全库统一备份包
            RagActionHost.Instance.Router.Register("create_backup_all", async (request, client) =>
            {
                RagLog.WriteLine("[Action] create_backup_all: 创建全库统一备份包");
                await client.SendProgressAsync("create_backup_all", "正在创建全库统一备份包，请稍候...");

                var result = await AlistBackupManager.Instance.CreateFullBackupAsync();

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        elapsed_seconds = result.ElapsedSeconds,
                        zip_hash = result.ZipHash,
                        zip_size = result.ZipSize,
                        zip_size_mb = Math.Round(result.ZipSize / 1024.0 / 1024.0, 2),
                        remote_path = result.RemotePath
                    }
                };
            });

            // list_all_backups: 列出全库统一备份
            RagActionHost.Instance.Router.Register("list_all_backups", async (request, client) =>
            {
                RagLog.WriteLine("[Action] list_all_backups: 列出全库统一备份");
                await client.SendProgressAsync("list_all_backups", "正在获取全库备份列表...");

                var backups = await AlistBackupManager.Instance.ListAllBackupsAsync();

                return new WsResponse
                {
                    Type = "response",
                    Message = $"共 {backups.Count} 个全库统一备份",
                    Data = new
                    {
                        backups = backups.Select(b => new
                        {
                            file_name = b.FileName,
                            remote_path = b.RemotePath,
                            size = b.Size,
                            size_mb = Math.Round(b.Size / 1024.0 / 1024.0, 2),
                            modified_time = b.ModifiedTime,
                            date = b.Date
                        })
                    }
                };
            });

            // restore_all: 从全库统一备份包恢复
            RagActionHost.Instance.Router.Register("restore_all", async (request, client) =>
            {
                var remotePath = request.Data?.TryGetProperty("remote_path", out var rp) == true
                    ? rp.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(remotePath))
                {
                    return new WsResponse { Type = "error", Message = "缺少 remote_path 参数" };
                }

                RagLog.WriteLine($"[Action] restore_all: 全库批量恢复 ({remotePath})");
                await client.SendProgressAsync("restore_all", "正在全库批量恢复，这可能需要几分钟...");

                var result = await AlistBackupManager.Instance.RestoreAllAsync(remotePath);

                return new WsResponse
                {
                    Type = result.Success ? "response" : "error",
                    Message = result.Message,
                    Data = new
                    {
                        success = result.Success,
                        elapsed_seconds = result.ElapsedSeconds,
                        results = result.Results.ToDictionary(
                            r => r.Key,
                            r => new
                            {
                                success = r.Value.Success,
                                message = r.Value.Message
                            }
                        )
                    }
                };
            });
        }

        private static void RegisterKBActions()
        {
            // list_kb_contents: 分页列出知识库所有条目（含文本）
            RagActionHost.Instance.Router.Register("list_kb_contents", async (request, client) =>
            {
                string kbId = request.Data?.TryGetProperty("kb_id", out var kb) == true
                    ? kb.GetString() ?? "default" : "default";
                int page = request.Data?.TryGetProperty("page", out var pg) == true
                    ? pg.GetInt32() : 1;
                int pageSize = request.Data?.TryGetProperty("page_size", out var ps) == true
                    ? ps.GetInt32() : 20;
                bool includeText = request.Data?.TryGetProperty("include_text", out var it) == true
                    ? it.GetBoolean() : true;

                if (page < 1) page = 1;
                if (pageSize < 1) pageSize = 20;
                if (pageSize > 200) pageSize = 200;

                RagLog.WriteLine($"[Action] list_kb_contents: kb={kbId}, page={page}, page_size={pageSize}");

                var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                if (shardMgr == null)
                {
                    return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                }

                await client.SendProgressAsync("list_kb_contents", $"正在扫描知识库 {kbId}...");

                var allEntries = shardMgr.ListAllEntrySummaries();
                int total = allEntries.Count;
                int totalPages = (int)Math.Ceiling(total / (double)pageSize);
                if (totalPages < 1) totalPages = 1;
                if (page > totalPages) page = totalPages;

                int skip = (page - 1) * pageSize;
                var pageEntries = allEntries.Skip(skip).Take(pageSize).ToList();

                // 批量读取当前页的文本
                var resultItems = new List<object>();
                if (includeText)
                {
                    var byShard = pageEntries.GroupBy(e => e.ShardId);
                    foreach (var grp in byShard)
                    {
                        var ids = grp.Select(e => e.EntryId).ToList();
                        var texts = shardMgr.BatchReadSourceText(grp.Key, ids);
                        foreach (var entry in grp)
                        {
                            texts.TryGetValue(entry.EntryId, out var text);
                            resultItems.Add(new
                            {
                                entry_id = entry.EntryId,
                                shard_id = entry.ShardId,
                                timestamp = entry.Timestamp,
                                hash = entry.Hash,
                                source = entry.Source,
                                category = entry.Category,
                                tags = entry.Tags,
                                chunk_index = entry.ChunkIndex,
                                total_chunks = entry.TotalChunks,
                                text_length = entry.TextLength,
                                kind = entry.Kind,
                                group_id = entry.GroupId,
                                image_name = entry.ImageName,
                                image_mime = entry.ImageMime,
                                image_width = entry.ImageWidth,
                                image_height = entry.ImageHeight,
                                image_bytes = entry.ImageBytes,
                                image_url = entry.Kind == ShardManager.KindImage
                                    ? $"/api/rag/image?kb_id={Uri.EscapeDataString(kbId)}&entry_id={entry.EntryId}"
                                    : "",
                                text = text ?? ""
                            });
                        }
                    }
                }
                else
                {
                    foreach (var entry in pageEntries)
                    {
                        resultItems.Add(new
                        {
                            entry_id = entry.EntryId,
                            shard_id = entry.ShardId,
                            timestamp = entry.Timestamp,
                            hash = entry.Hash,
                            source = entry.Source,
                            category = entry.Category,
                            tags = entry.Tags,
                            chunk_index = entry.ChunkIndex,
                            total_chunks = entry.TotalChunks,
                            text_length = entry.TextLength,
                            kind = entry.Kind,
                            group_id = entry.GroupId,
                            image_name = entry.ImageName,
                            image_mime = entry.ImageMime,
                            image_width = entry.ImageWidth,
                            image_height = entry.ImageHeight,
                            image_bytes = entry.ImageBytes,
                            image_url = entry.Kind == ShardManager.KindImage
                                ? $"/api/rag/image?kb_id={Uri.EscapeDataString(kbId)}&entry_id={entry.EntryId}"
                                : "",
                            text = ""
                        });
                    }
                }

                return new WsResponse
                {
                    Type = "response",
                    Message = $"共 {total} 条，第 {page}/{totalPages} 页",
                    Data = new
                    {
                        kb_id = kbId,
                        total = total,
                        page = page,
                        page_size = pageSize,
                        total_pages = totalPages,
                        entries = resultItems
                    }
                };
            });

            RagActionHost.Instance.Router.Register("kb_list", async (request, client) =>
            {
                var kbs = KnowledgeBaseManager.Instance.ListKnowledgeBases();
                var enriched = kbs.Select(kb =>
                {
                    try
                    {
                        var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kb.Id);
                        if (shardMgr == null)
                        {
                            return new
                            {
                                id = kb.Id,
                                name = kb.Name,
                                description = kb.Description,
                                created_at = kb.CreatedAt,
                                updated_at = kb.UpdatedAt,
                                is_default = kb.IsDefault,
                                entry_count = 0,
                                shard_count = 0,
                                fts_docs = 0,
                                fts_terms = 0,
                                text_count = 0,
                                image_count = 0
                            };
                        }

                        var master = shardMgr.GetMasterIndex();
                        var ftsStats = shardMgr.GetFTSStats();
                        var (textCount, imageCount) = shardMgr.CountEntriesByKind();
                        return new
                        {
                            id = kb.Id,
                            name = kb.Name,
                            description = kb.Description,
                            created_at = kb.CreatedAt,
                            updated_at = kb.UpdatedAt,
                            is_default = kb.IsDefault,
                            entry_count = master.TotalEntries,
                            shard_count = master.TotalShards,
                            fts_docs = ftsStats.DocCount,
                            fts_terms = ftsStats.TermCount,
                            text_count = textCount,
                            image_count = imageCount
                        };
                    }
                    catch (Exception ex)
                    {
                        RagLog.WriteLine($"[kb_list] 获取知识库 {kb.Id} 状态失败: {ex.Message}");
                        return new
                        {
                            id = kb.Id,
                            name = kb.Name,
                            description = kb.Description,
                            created_at = kb.CreatedAt,
                            updated_at = kb.UpdatedAt,
                            is_default = kb.IsDefault,
                            entry_count = 0,
                            shard_count = 0,
                            fts_docs = 0,
                            fts_terms = 0,
                            text_count = 0,
                            image_count = 0
                        };
                    }
                }).ToList();

                return new WsResponse
                {
                    Type = "response",
                    Message = $"共 {enriched.Count} 个知识库",
                    Data = new { knowledge_bases = enriched }
                };
            });

            RagActionHost.Instance.Router.Register("kb_create", async (request, client) =>
            {
                var kbId = request.Data?.TryGetProperty("kb_id", out var ki) == true
                    ? ki.GetString() ?? "" : "";
                var name = request.Data?.TryGetProperty("name", out var n) == true
                    ? n.GetString() ?? "" : "";
                var description = request.Data?.TryGetProperty("description", out var d) == true
                    ? d.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(name))
                {
                    return new WsResponse { Type = "error", Message = "缺少 name 参数" };
                }

                var kb = KnowledgeBaseManager.Instance.CreateKnowledgeBase(name, description,
                    string.IsNullOrWhiteSpace(kbId) ? null : kbId);
                if (kb == null)
                {
                    return new WsResponse { Type = "error", Message = "创建知识库失败，可能 ID 已存在或无效" };
                }

                return new WsResponse
                {
                    Type = "response",
                    Message = "知识库创建成功",
                    Data = new { knowledge_base = kb }
                };
            });

            RagActionHost.Instance.Router.Register("kb_update", async (request, client) =>
            {
                var kbId = request.Data?.TryGetProperty("kb_id", out var k) == true
                    ? k.GetString() ?? "" : "";
                var name = request.Data?.TryGetProperty("name", out var n) == true
                    ? n.GetString() : null;
                var description = request.Data?.TryGetProperty("description", out var d) == true
                    ? d.GetString() : null;

                if (string.IsNullOrWhiteSpace(kbId))
                {
                    return new WsResponse { Type = "error", Message = "缺少 kb_id 参数" };
                }

                bool ok = KnowledgeBaseManager.Instance.UpdateKnowledgeBase(kbId, name, description);
                if (!ok)
                {
                    return new WsResponse { Type = "error", Message = "更新失败，知识库不存在或为默认知识库" };
                }

                var kb = KnowledgeBaseManager.Instance.GetKnowledgeBase(kbId);
                return new WsResponse
                {
                    Type = "response",
                    Message = "更新成功",
                    Data = new { knowledge_base = kb }
                };
            });

            RagActionHost.Instance.Router.Register("kb_delete", async (request, client) =>
            {
                var kbId = request.Data?.TryGetProperty("kb_id", out var k) == true
                    ? k.GetString() ?? "" : "";

                if (string.IsNullOrWhiteSpace(kbId))
                {
                    return new WsResponse { Type = "error", Message = "缺少 kb_id 参数" };
                }

                bool ok = KnowledgeBaseManager.Instance.DeleteKnowledgeBase(kbId);
                if (!ok)
                {
                    return new WsResponse { Type = "error", Message = "删除失败，知识库不存在或为默认知识库" };
                }

                return new WsResponse
                {
                    Type = "response",
                    Message = "删除成功"
                };
            });

            RagActionHost.Instance.Router.Register("kb_status", async (request, client) =>
            {
                var kbId = request.Data?.TryGetProperty("kb_id", out var k) == true
                    ? k.GetString() ?? "default" : "default";

                try
                {
                    var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
                    if (shardMgr == null)
                    {
                        return new WsResponse { Type = "error", Message = $"知识库不存在: {kbId}" };
                    }

                    var master = shardMgr.GetMasterIndex();
                    var ftsStats = shardMgr.GetFTSStats();

                    int totalVectors = 0;
                    int totalDeleted = 0;
                    foreach (var shard in master.Shards)
                    {
                        totalVectors += shard.EntryCount;
                        totalDeleted += shard.DeletedCount;
                    }

                    return new WsResponse
                    {
                        Type = "response",
                        Message = "知识库状态",
                        Data = new
                        {
                            kb_id = kbId,
                            shard_count = master.Shards.Count,
                            total_entries = totalVectors,
                            deleted_entries = totalDeleted,
                            fts_docs = ftsStats.DocCount,
                            fts_terms = ftsStats.TermCount,
                            created_at = master.CreatedAt,
                            updated_at = master.UpdatedAt
                        }
                    };
                }
                catch (Exception ex)
                {
                    return new WsResponse { Type = "error", Message = $"获取状态失败: {ex.Message}" };
                }
            });
        }

        private static System.Threading.Timer? _backupTimer;


        /// <summary>
        /// 停止自动备份调度器
        /// </summary>
        public static void StopBackupScheduler()
        {
            if (_backupTimer != null)
            {
                _backupTimer.Dispose();
                _backupTimer = null;
                RagLog.WriteLine("[BackupScheduler] 自动备份已停止");
            }
        }

        /// <summary>
        /// 重启自动备份调度器（配置更新时调用）
        /// </summary>
        public static void RestartBackupScheduler()
        {
            StopBackupScheduler();
            _ = StartBackupScheduler();
        }

        /// <summary>
        /// 启动自动备份调度器
        /// 仅在配置了 Alist API URL 时启用
        /// </summary>
        public static async Task StartBackupScheduler()
        {
            var config = ConfigManager.Instance.Config.Service;
            
            // 检查是否配置了 Alist
            if (string.IsNullOrWhiteSpace(config.AlistApiUrl) || 
                config.AlistApiUrl == "http://127.0.0.1:5244/api")
            {
                RagLog.WriteLine("[BackupScheduler] 未配置 Alist API 地址，自动备份已禁用");
                return;
            }

            if (string.IsNullOrWhiteSpace(config.AlistToken) &&
                (string.IsNullOrWhiteSpace(config.AlistUsername) || string.IsNullOrWhiteSpace(config.AlistPassword)))
            {
                RagLog.WriteLine("[BackupScheduler] 未配置 Alist Token 或用户名/密码，自动备份已禁用");
                return;
            }

            // 若仅有用户名/密码，自动登录获取 Token
            if (string.IsNullOrWhiteSpace(config.AlistToken))
            {
                RagLog.WriteLine("[BackupScheduler] 检测到未配置 Token，尝试用用户名/密码登录...");
                var (ok, _, msg) = await AlistBackupManager.Instance.LoginAndGetTokenAsync();
                if (!ok)
                {
                    RagLog.WriteLine($"[BackupScheduler] 自动登录失败: {msg}，自动备份已禁用");
                    return;
                }
                RagLog.WriteLine("[BackupScheduler] 自动登录成功，Token 已保存");
            }

            var intervalHours = config.AlistBackupIntervalHours;
            if (intervalHours < 1)
            {
                RagLog.WriteLine("[BackupScheduler] 备份周期无效，自动备份已禁用");
                return;
            }

            var intervalMs = intervalHours * 60 * 60 * 1000; // 转换为毫秒
            
            RagLog.WriteLine($"[BackupScheduler] 自动备份已启用，周期: {intervalHours} 小时");
            RagLog.WriteLine($"[BackupScheduler] 存储名: {config.AlistBackupStorageName}");
            RagLog.WriteLine($"[BackupScheduler] 远程路径: {config.AlistBackupRemotePath}");

            // 创建定时器，首次延迟 30 秒后执行（等待系统稳定）
            _backupTimer = new System.Threading.Timer(
                async _ => await ExecuteScheduledBackup(),
                null,
                30000, // 首次延迟 30 秒
                intervalMs // 之后每隔 intervalHours 小时执行
            );
        }

        /// <summary>
        /// 执行定时备份任务
        /// </summary>
        private static async Task ExecuteScheduledBackup()
        {
            try
            {
                RagLog.WriteLine($"[BackupScheduler] 开始执行定时备份 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
                
                var result = await RagSystem.Backup.AlistBackupManager.Instance.BackupAsync(forceFull: false);
                
                if (result.Success)
                {
                    RagLog.WriteLine($"[BackupScheduler] ✅ 定时备份成功: {result.Message}");
                    
                    // 备份成功后自动清理旧备份（保留最近 10 个）
                    var deleted = await RagSystem.Backup.AlistBackupManager.Instance.CleanupOldBackupsAsync(10);
                    if (deleted > 0)
                    {
                        RagLog.WriteLine($"[BackupScheduler] 已自动清理 {deleted} 个旧备份");
                    }
                }
                else
                {
                    RagLog.WriteLine($"[BackupScheduler] ❌ 定时备份失败: {result.Message}");
                }
            }
            catch (Exception ex)
            {
                RagLog.WriteLine($"[BackupScheduler] 定时备份异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 计算目录大小（递归）
        /// </summary>
        private static long GetDirectorySize(string path)
        {
            if (!Directory.Exists(path)) return 0;
            long size = 0;
            try
            {
                foreach (var file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        size += new FileInfo(file).Length;
                    }
                    catch { }
                }
            }
            catch { }
            return size;
        }

        private static async Task ProgressReportAsync(WsClientContext? client, string action, string message)
        {
            if (client != null)
                await client.SendProgressAsync(action, message);
        }

    }
}
