#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RagSystem.Config;
using RagSystem.Embedding;
using RagSystem.Image;
using RagSystem.Ingest;
using RagSystem.KB;
using RagSystem.Shard;
using RagSystem.Ws;

namespace RagSystem.Mixed
{
    /// <summary>
    /// 图文混合入库的图片输入。
    /// 功能描述：一张待入库的图片（原始字节 + 名称 + 可选说明）。
    /// </summary>
    public sealed class MixedImageInput
    {
        /// <summary>图片名称（文件名或标识）。</summary>
        public string Name { get; init; } = "";

        /// <summary>图片原始字节。</summary>
        public byte[] Data { get; init; } = Array.Empty<byte>();

        /// <summary>图片说明（可为空）；会作为该图片条目的源文本存入 B 库。</summary>
        public string Caption { get; init; } = "";
    }

    /// <summary>
    /// 图文混合入库请求。
    /// 功能描述：同一批次可同时携带文本片段与图片；批次内所有条目共享同一个关联组 ID。
    /// </summary>
    public sealed class MixedIngestRequest
    {
        /// <summary>目标知识库 ID。</summary>
        public string KbId { get; init; } = "default";

        /// <summary>文本片段列表（每个片段独立分块）。</summary>
        public List<string> Texts { get; init; } = new();

        /// <summary>图片列表。</summary>
        public List<MixedImageInput> Images { get; init; } = new();

        /// <summary>来源。</summary>
        public string Source { get; init; } = "direct";

        /// <summary>分类。</summary>
        public string Category { get; init; } = "";

        /// <summary>标签。</summary>
        public List<string> Tags { get; init; } = new();

        /// <summary>分块大小（字符）；小于等于 0 时使用配置值。</summary>
        public int ChunkSize { get; init; }

        /// <summary>分块重叠（字符）；小于等于 0 时使用配置值。</summary>
        public int ChunkOverlap { get; init; }

        /// <summary>指定关联组 ID；为空时自动生成。</summary>
        public string? GroupId { get; init; }

        /// <summary>是否跳过嵌入模型指纹检查（换模型后强制写入）。</summary>
        public bool Force { get; init; }
    }

    /// <summary>
    /// 入库后的条目信息。
    /// 功能描述：返回给调用方的单条记录摘要。
    /// </summary>
    public sealed class MixedEntryInfo
    {
        /// <summary>条目 ID。</summary>
        public string Id { get; set; } = "";

        /// <summary>所属分片。</summary>
        public string Shard { get; set; } = "";

        /// <summary>类型：text 或 image。</summary>
        public string Kind { get; set; } = "";

        /// <summary>关联组 ID。</summary>
        public string GroupId { get; set; } = "";

        /// <summary>向量维度。</summary>
        public int VectorDim { get; set; }

        /// <summary>文本长度（图片条目为说明长度）。</summary>
        public int TextLength { get; set; }

        /// <summary>分块序号。</summary>
        public int ChunkIndex { get; set; }

        /// <summary>总分块数。</summary>
        public int TotalChunks { get; set; }

        /// <summary>图片名称。</summary>
        public string ImageName { get; set; } = "";

        /// <summary>图片 MIME。</summary>
        public string ImageMime { get; set; } = "";

        /// <summary>图片宽度。</summary>
        public int ImageWidth { get; set; }

        /// <summary>图片高度。</summary>
        public int ImageHeight { get; set; }

        /// <summary>图片入库后字节数。</summary>
        public int ImageBytes { get; set; }
    }

    /// <summary>
    /// 图文混合入库结果。
    /// 功能描述：成功时给出关联组与各条目信息；失败时给出错误码与明确原因（整批驳回，不写入任何数据）。
    /// </summary>
    public sealed class MixedIngestResult
    {
        /// <summary>是否成功。</summary>
        public bool Success { get; set; }

        /// <summary>结果描述。</summary>
        public string Message { get; set; } = "";

        /// <summary>错误码：EMPTY_BATCH / KB_NOT_FOUND / IMAGE_* / EMBEDDING_MISMATCH / EMBEDDING_FAILED / WRITE_FAILED。</summary>
        public string ErrorCode { get; set; } = "";

        /// <summary>知识库 ID。</summary>
        public string KbId { get; set; } = "";

        /// <summary>关联组 ID。</summary>
        public string GroupId { get; set; } = "";

        /// <summary>文本分块总数。</summary>
        public int TextChunks { get; set; }

        /// <summary>实际写入的文本条目数。</summary>
        public int TextInserted { get; set; }

        /// <summary>因重复跳过的文本分块数。</summary>
        public int TextSkipped { get; set; }

        /// <summary>实际写入的图片条目数。</summary>
        public int ImageInserted { get; set; }

        /// <summary>写入的条目列表。</summary>
        public List<MixedEntryInfo> Entries { get; set; } = new();

        /// <summary>耗时（毫秒）。</summary>
        public long ElapsedMs { get; set; }
    }

    /// <summary>
    /// 关联条目。
    /// 功能描述：文本检索返回的关联图片 / 图片检索返回的关联文本。
    /// </summary>
    public sealed class RelatedItem
    {
        /// <summary>条目 ID。</summary>
        public string Id { get; set; } = "";

        /// <summary>所属分片。</summary>
        public string ShardId { get; set; } = "";

        /// <summary>类型：text 或 image。</summary>
        public string Kind { get; set; } = "";

        /// <summary>关联组 ID。</summary>
        public string GroupId { get; set; } = "";

        /// <summary>文本内容（图片条目为说明）。</summary>
        public string Text { get; set; } = "";

        /// <summary>来源。</summary>
        public string Source { get; set; } = "";

        /// <summary>分类。</summary>
        public string Category { get; set; } = "";

        /// <summary>标签。</summary>
        public List<string> Tags { get; set; } = new();

        /// <summary>分块序号。</summary>
        public int ChunkIndex { get; set; }

        /// <summary>总分块数。</summary>
        public int TotalChunks { get; set; }

        /// <summary>时间戳。</summary>
        public string Timestamp { get; set; } = "";

        /// <summary>图片名称。</summary>
        public string ImageName { get; set; } = "";

        /// <summary>图片 MIME。</summary>
        public string ImageMime { get; set; } = "";

        /// <summary>图片宽度。</summary>
        public int ImageWidth { get; set; }

        /// <summary>图片高度。</summary>
        public int ImageHeight { get; set; }

        /// <summary>图片字节数。</summary>
        public int ImageBytes { get; set; }
    }

    /// <summary>
    /// 图片检索命中项。
    /// 功能描述：一张相似图片及其关联文本。
    /// </summary>
    public sealed class ImageHit
    {
        /// <summary>条目 ID。</summary>
        public string Id { get; set; } = "";

        /// <summary>所属分片。</summary>
        public string ShardId { get; set; } = "";

        /// <summary>相似度。</summary>
        public float Score { get; set; }

        /// <summary>关联组 ID。</summary>
        public string GroupId { get; set; } = "";

        /// <summary>图片名称。</summary>
        public string ImageName { get; set; } = "";

        /// <summary>图片 MIME。</summary>
        public string ImageMime { get; set; } = "";

        /// <summary>图片宽度。</summary>
        public int ImageWidth { get; set; }

        /// <summary>图片高度。</summary>
        public int ImageHeight { get; set; }

        /// <summary>图片字节数。</summary>
        public int ImageBytes { get; set; }

        /// <summary>图片说明。</summary>
        public string Caption { get; set; } = "";

        /// <summary>来源。</summary>
        public string Source { get; set; } = "";

        /// <summary>标签。</summary>
        public List<string> Tags { get; set; } = new();

        /// <summary>关联文本（同一批次入库的文本片段）；没有关联文本时为空列表。</summary>
        public List<RelatedItem> Texts { get; set; } = new();
    }

    /// <summary>
    /// 图片检索结果。
    /// 功能描述：相似图片列表及整体信息。
    /// </summary>
    public sealed class ImageRecallResult
    {
        /// <summary>是否成功。</summary>
        public bool Success { get; set; }

        /// <summary>结果描述。</summary>
        public string Message { get; set; } = "";

        /// <summary>错误码（失败时）。</summary>
        public string ErrorCode { get; set; } = "";

        /// <summary>知识库 ID。</summary>
        public string KbId { get; set; } = "";

        /// <summary>查询图片名称。</summary>
        public string QueryName { get; set; } = "";

        /// <summary>查询向量维度。</summary>
        public int QueryDim { get; set; }

        /// <summary>命中的图片列表。</summary>
        public List<ImageHit> Results { get; set; } = new();

        /// <summary>耗时（毫秒）。</summary>
        public long ElapsedMs { get; set; }
    }

    /// <summary>
    /// 图文混合 RAG 服务。
    /// 功能描述：提供“图片 + 文本”同批次入库，以及图片检索（返回相似图片 + 关联文本）、
    /// 文本检索的关联图片查询。图片入库前统一做尺寸校验与压缩（超 1920x1080 驳回），
    /// 图片二进制写入 C 库并记录偏移量，图片向量带标头写入向量库。
    /// </summary>
    public class MixedService
    {
        /// <summary>全局唯一实例。</summary>
        private static readonly Lazy<MixedService> _instance = new(() => new MixedService());

        /// <summary>
        /// 获取全局实例。
        /// 功能描述：action 处理器与宿主都通过它完成图文混合操作。
        /// </summary>
        public static MixedService Instance => _instance.Value;

        /// <summary>图片向量化器（默认本地感知特征）。</summary>
        private IImageEmbedder _embedder = CreateDefaultEmbedder();

        /// <summary>
        /// 创建默认图片向量化器。
        /// 功能描述：Windows 上使用本地感知特征；其他平台没有可用的图片解码器，返回一个调用即报错的占位实现。
        /// </summary>
        /// <returns>图片向量化器。</returns>
        private static IImageEmbedder CreateDefaultEmbedder()
        {
            if (OperatingSystem.IsWindows())
            {
                return new LocalImageEmbedder();
            }

            return new UnsupportedImageEmbedder();
        }

        /// <summary>
        /// 获取当前图片向量化器。
        /// 功能描述：供接口返回与日志展示。
        /// </summary>
        public IImageEmbedder Embedder => _embedder;

        /// <summary>
        /// 替换图片向量化器。
        /// 功能描述：宿主可注入自定义实现（例如远程多模态嵌入）；替换后新旧图片向量维度可能不同，检索时会自动跳过维度不匹配的向量。
        /// </summary>
        /// <param name="embedder">新的向量化器。</param>
        public void SetEmbedder(IImageEmbedder embedder)
        {
            _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        }

        /// <summary>
        /// 图文混合入库。
        /// 功能描述：校验图片（超限驳回）→ 文本分块 → 文本嵌入 → 图片向量化 → 一次性写入分片。
        /// 任何一张图片校验失败都会整批驳回，不写入任何数据。
        /// </summary>
        /// <param name="request">入库请求。</param>
        /// <param name="client">调用方上下文；可为空。</param>
        /// <returns>入库结果。</returns>
        public async Task<MixedIngestResult> IngestMixedAsync(MixedIngestRequest request, WsClientContext? client = null)
        {
            var sw = Stopwatch.StartNew();
            var result = new MixedIngestResult
            {
                KbId = request.KbId,
                GroupId = string.IsNullOrWhiteSpace(request.GroupId) ? Guid.NewGuid().ToString("N") : request.GroupId!
            };

            var texts = request.Texts.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            var images = request.Images.Where(i => i.Data is { Length: > 0 }).ToList();

            if (texts.Count == 0 && images.Count == 0)
            {
                result.ErrorCode = "EMPTY_BATCH";
                result.Message = "入库内容为空：至少需要一个文本片段或一张图片";
                return result;
            }

            var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(request.KbId);
            if (shardMgr == null)
            {
                result.ErrorCode = "KB_NOT_FOUND";
                result.Message = $"知识库不存在: {request.KbId}";
                return result;
            }

            // ── 1. 图片校验与压缩（任何一张不合规都整批驳回）──
            var processed = new List<ImageProcessResult>();
            if (images.Count > 0)
            {
                if (!OperatingSystem.IsWindows())
                {
                    result.ErrorCode = "IMAGE_UNSUPPORTED_PLATFORM";
                    result.Message = "图片入库依赖 System.Drawing，仅 Windows 可用";
                    return result;
                }

                foreach (var image in images)
                {
                    var p = ImageProcessor.Process(image.Data, string.IsNullOrWhiteSpace(image.Name) ? "未命名图片" : image.Name);
                    processed.Add(p);
                }
            }

            var rejected = processed.Where(p => !p.Ok).ToList();
            if (rejected.Count > 0)
            {
                result.ErrorCode = rejected[0].ErrorCode;
                result.Message = "图片校验未通过，已整批驳回：" + string.Join("；", rejected.Select(r => r.ErrorMessage));
                RagLog.WriteLine($"[Mixed] {result.Message}");
                return result;
            }

            foreach (var p in processed)
            {
                RagLog.WriteLine($"[Mixed] 图片处理 {p.Describe()}");
            }

            await ProgressAsync(client, "ingest_mixed", $"图片校验通过 {processed.Count} 张，文本片段 {texts.Count} 段");

            // ── 2. 文本分块 ──
            var chunkSize = request.ChunkSize > 0 ? request.ChunkSize : ConfigManager.GetEnvInt("RAG_CHUNK_SIZE", 500);
            var chunkOverlap = request.ChunkOverlap > 0 ? request.ChunkOverlap : ConfigManager.GetEnvInt("RAG_CHUNK_OVERLAP", 50);

            var chunks = new List<(string Text, int Index, int Total)>();
            foreach (var text in texts)
            {
                var parts = IngestService.ChunkText(text, chunkSize, chunkOverlap);
                for (var i = 0; i < parts.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(parts[i]))
                    {
                        chunks.Add((parts[i], i, parts.Count));
                    }
                }
            }

            result.TextChunks = chunks.Count;

            // ── 3. 文本嵌入（含指纹检查）──
            var textVectors = new List<float[]>();
            if (chunks.Count > 0)
            {
                try
                {
                    if (!request.Force)
                    {
                        var probe = await EmbeddingService.Instance.GetEmbeddingAsync("__rag_fingerprint_probe__");
                        var provider = ConfigManager.GetEnv("RAG_EMBEDDING_PROVIDER", "ollama");
                        var model = ConfigManager.GetEnv("RAG_EMBEDDING_MODEL_NAME", "");
                        if (!KnowledgeBaseManager.Instance.TrySetEmbeddingFingerprint(request.KbId, provider, model, probe.Length))
                        {
                            var (oldP, oldM, oldD) = KnowledgeBaseManager.Instance.GetEmbeddingFingerprint(request.KbId);
                            result.ErrorCode = "EMBEDDING_MISMATCH";
                            result.Message = $"知识库 {request.KbId} 已用 [{oldP}/{oldM}/{oldD}维]，与当前 [{provider}/{model}/{probe.Length}维] 不匹配；如确需换模型，请加 force=true。";
                            return result;
                        }
                    }

                    await ProgressAsync(client, "ingest_mixed", $"正在为 {chunks.Count} 个文本分块生成向量...");

                    var maxConcurrency = Math.Max(1, ConfigManager.GetEnvInt("RAG_EMBED_CONCURRENCY", Environment.ProcessorCount * 2));
                    using var semaphore = new SemaphoreSlim(maxConcurrency);
                    var tasks = chunks.Select(async chunk =>
                    {
                        await semaphore.WaitAsync();
                        try
                        {
                            return await EmbeddingService.Instance.GetEmbeddingAsync(chunk.Text);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }).ToList();

                    textVectors = (await Task.WhenAll(tasks)).ToList();
                }
                catch (Exception ex)
                {
                    result.ErrorCode = "EMBEDDING_FAILED";
                    result.Message = $"文本向量生成失败（请检查嵌入接口配置）：{ex.Message}";
                    RagLog.WriteLine($"[Mixed] {result.Message}");
                    return result;
                }
            }

            // ── 4. 图片向量化 ──
            var imageVectors = new List<float[]>();
            try
            {
                foreach (var p in processed)
                {
                    imageVectors.Add(_embedder.Embed(p.Data));
                }
            }
            catch (Exception ex)
            {
                result.ErrorCode = "IMAGE_EMBED_FAILED";
                result.Message = $"图片向量生成失败：{ex.Message}";
                return result;
            }

            // ── 5. 组装写入项（文本去重）──
            var items = new List<ShardWriteItem>();
            var skipped = 0;
            for (var i = 0; i < chunks.Count; i++)
            {
                if (shardMgr.IsDuplicate(chunks[i].Text))
                {
                    skipped++;
                    continue;
                }

                items.Add(new ShardWriteItem
                {
                    Vector = textVectors[i],
                    Text = chunks[i].Text,
                    Category = request.Category,
                    Source = request.Source,
                    Tags = request.Tags,
                    ChunkIndex = chunks[i].Index,
                    TotalChunks = chunks[i].Total,
                    Kind = ShardManager.KindText,
                    GroupId = result.GroupId
                });
            }

            for (var i = 0; i < processed.Count; i++)
            {
                var p = processed[i];
                var caption = images[i].Caption ?? "";
                items.Add(new ShardWriteItem
                {
                    Vector = imageVectors[i],
                    Text = caption,
                    Category = request.Category,
                    Source = request.Source,
                    Tags = request.Tags,
                    Kind = ShardManager.KindImage,
                    GroupId = result.GroupId,
                    ImageBytes = p.Data,
                    ImageName = p.Name,
                    ImageMime = p.Mime,
                    ImageWidth = p.Width,
                    ImageHeight = p.Height,
                    ImageSha256 = p.Sha256
                });
            }

            if (items.Count == 0)
            {
                result.Success = true;
                result.TextSkipped = skipped;
                result.Message = $"没有新数据需要写入（{skipped} 个文本分块重复）";
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            // ── 6. 一次性写入分片 ──
            try
            {
                var shard = shardMgr.GetOrCreateActiveShard();
                var entryIds = shardMgr.AddEntriesMixed(shard.Id, items);

                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var isImage = string.Equals(item.Kind, ShardManager.KindImage, StringComparison.OrdinalIgnoreCase);
                    result.Entries.Add(new MixedEntryInfo
                    {
                        Id = entryIds[i],
                        Shard = shard.Id,
                        Kind = item.Kind,
                        GroupId = item.GroupId,
                        VectorDim = item.Vector.Length,
                        TextLength = item.Text.Length,
                        ChunkIndex = item.ChunkIndex,
                        TotalChunks = item.TotalChunks,
                        ImageName = item.ImageName,
                        ImageMime = item.ImageMime,
                        ImageWidth = item.ImageWidth,
                        ImageHeight = item.ImageHeight,
                        ImageBytes = item.ImageBytes?.Length ?? 0
                    });

                    if (isImage)
                    {
                        result.ImageInserted++;
                    }
                    else
                    {
                        result.TextInserted++;
                    }
                }

                result.TextSkipped = skipped;
                result.Success = true;
                result.Message = $"图文混合入库完成：文本 {result.TextInserted} 条（重复跳过 {skipped}），图片 {result.ImageInserted} 张，关联组 {result.GroupId}";
            }
            catch (Exception ex)
            {
                result.ErrorCode = "WRITE_FAILED";
                result.Message = $"写入失败：{ex.Message}";
                RagLog.WriteLine($"[Mixed] {result.Message}");
            }

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            RagLog.WriteLine($"[Mixed] {result.Message}（耗时 {result.ElapsedMs}ms）");
            return result;
        }

        /// <summary>
        /// 图片检索。
        /// 功能描述：查询图片先做同样的校验/压缩与向量化，然后只在图片向量中检索（不检索文本向量），
        /// 返回相似图片及其关联文本；某张图片没有关联文本时，texts 为空列表。
        /// </summary>
        /// <param name="kbId">知识库 ID。</param>
        /// <param name="imageBytes">查询图片字节。</param>
        /// <param name="name">查询图片名称。</param>
        /// <param name="topK">返回条数。</param>
        /// <param name="threshold">最低相似度阈值。</param>
        /// <param name="tags">标签筛选；可为空。</param>
        /// <param name="maxRelatedTexts">每张图片最多返回的关联文本条数（0 表示不限制）。</param>
        /// <param name="client">调用方上下文；可为空。</param>
        /// <returns>图片检索结果。</returns>
        public Task<ImageRecallResult> RecallImageAsync(
            string kbId,
            byte[] imageBytes,
            string name,
            int topK = 5,
            float threshold = 0.0f,
            List<string>? tags = null,
            int maxRelatedTexts = 0,
            WsClientContext? client = null)
        {
            var sw = Stopwatch.StartNew();
            var result = new ImageRecallResult { KbId = kbId, QueryName = name };

            var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
            if (shardMgr == null)
            {
                result.ErrorCode = "KB_NOT_FOUND";
                result.Message = $"知识库不存在: {kbId}";
                return Task.FromResult(result);
            }

            if (!OperatingSystem.IsWindows())
            {
                result.ErrorCode = "IMAGE_UNSUPPORTED_PLATFORM";
                result.Message = "图片检索依赖 System.Drawing，仅 Windows 可用";
                return Task.FromResult(result);
            }

            var processed = ImageProcessor.Process(imageBytes, string.IsNullOrWhiteSpace(name) ? "查询图片" : name);
            if (!processed.Ok)
            {
                result.ErrorCode = processed.ErrorCode;
                result.Message = processed.ErrorMessage;
                return Task.FromResult(result);
            }

            float[] queryVector;
            try
            {
                queryVector = _embedder.Embed(processed.Data);
            }
            catch (Exception ex)
            {
                result.ErrorCode = "IMAGE_EMBED_FAILED";
                result.Message = $"查询图片向量生成失败：{ex.Message}";
                return Task.FromResult(result);
            }

            result.QueryDim = queryVector.Length;

            // 只在图片向量中检索
            var hits = shardMgr.RecallByKind(queryVector, ShardManager.KindImage, topK, threshold, tags);

            var groupIds = hits.Select(h => h.GroupId).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct().ToList();
            var relatedTexts = groupIds.Count > 0
                ? shardMgr.FindByGroupIds(groupIds, ShardManager.KindText, maxRelatedTexts)
                : new List<SearchResult>();

            foreach (var hit in hits)
            {
                var item = new ImageHit
                {
                    Id = hit.Id,
                    ShardId = hit.ShardId,
                    Score = hit.Score,
                    GroupId = hit.GroupId,
                    ImageName = hit.ImageName,
                    ImageMime = hit.ImageMime,
                    ImageWidth = hit.ImageWidth,
                    ImageHeight = hit.ImageHeight,
                    ImageBytes = hit.ImageBytes,
                    Caption = hit.Text,
                    Source = hit.Source,
                    Tags = hit.Tags
                };

                if (!string.IsNullOrWhiteSpace(hit.GroupId))
                {
                    item.Texts = relatedTexts
                        .Where(t => string.Equals(t.GroupId, hit.GroupId, StringComparison.Ordinal))
                        .Select(ToRelatedItem)
                        .ToList();
                }

                result.Results.Add(item);
            }

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            result.Success = true;
            result.Message = result.Results.Count > 0
                ? $"图片检索完成：命中 {result.Results.Count} 张，耗时 {result.ElapsedMs}ms"
                : "未找到相似图片";
            RagLog.WriteLine($"[Mixed] {result.Message}");
            return Task.FromResult(result);
        }

        /// <summary>
        /// 查询关联图片。
        /// 功能描述：给定关联组 ID 集合，返回这些组内的图片条目（用于文本检索结果附带关联图片）。
        /// </summary>
        /// <param name="kbId">知识库 ID。</param>
        /// <param name="groupIds">关联组 ID 集合。</param>
        /// <param name="maxPerGroup">每组最多返回的图片数（0 表示不限制）。</param>
        /// <returns>关联图片列表；没有关联图片时为空列表。</returns>
        public List<RelatedItem> GetRelatedImages(string kbId, IEnumerable<string> groupIds, int maxPerGroup = 0)
        {
            var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
            if (shardMgr == null)
            {
                return new List<RelatedItem>();
            }

            return shardMgr.FindByGroupIds(groupIds, ShardManager.KindImage, maxPerGroup).Select(ToRelatedItem).ToList();
        }

        /// <summary>
        /// 查询关联文本。
        /// 功能描述：给定关联组 ID 集合，返回这些组内的文本条目。
        /// </summary>
        /// <param name="kbId">知识库 ID。</param>
        /// <param name="groupIds">关联组 ID 集合。</param>
        /// <param name="maxPerGroup">每组最多返回的文本条数（0 表示不限制）。</param>
        /// <returns>关联文本列表；没有关联文本时为空列表。</returns>
        public List<RelatedItem> GetRelatedTexts(string kbId, IEnumerable<string> groupIds, int maxPerGroup = 0)
        {
            var shardMgr = KnowledgeBaseManager.Instance.GetShardManager(kbId);
            if (shardMgr == null)
            {
                return new List<RelatedItem>();
            }

            return shardMgr.FindByGroupIds(groupIds, ShardManager.KindText, maxPerGroup).Select(ToRelatedItem).ToList();
        }

        /// <summary>
        /// 把检索结果转换为关联条目。
        /// 功能描述：统一关联条目的字段，便于接口序列化。
        /// </summary>
        /// <param name="r">检索结果。</param>
        /// <returns>关联条目。</returns>
        private static RelatedItem ToRelatedItem(SearchResult r) => new()
        {
            Id = r.Id,
            ShardId = r.ShardId,
            Kind = r.Kind,
            GroupId = r.GroupId,
            Text = r.Text,
            Source = r.Source,
            Category = r.Category,
            Tags = r.Tags,
            ChunkIndex = r.ChunkIndex,
            TotalChunks = r.TotalChunks,
            Timestamp = r.Timestamp,
            ImageName = r.ImageName,
            ImageMime = r.ImageMime,
            ImageWidth = r.ImageWidth,
            ImageHeight = r.ImageHeight,
            ImageBytes = r.ImageBytes
        };

        /// <summary>
        /// 推送进度消息。
        /// 功能描述：上下文为空时只写日志。
        /// </summary>
        /// <param name="client">调用方上下文；可为空。</param>
        /// <param name="action">action 名称。</param>
        /// <param name="message">进度文本。</param>
        /// <returns>已完成的任务。</returns>
        private static Task ProgressAsync(WsClientContext? client, string action, string message)
        {
            if (client != null)
            {
                return client.SendProgressAsync(action, message);
            }

            RagLog.WriteLine($"[Progress] {action}: {message}");
            return Task.CompletedTask;
        }
    }
}
