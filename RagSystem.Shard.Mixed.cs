#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using RagSystem.Config;
using RagSystem.FTS;

namespace RagSystem.Shard
{
    /// <summary>
    /// 待写入分片的一条记录。
    /// 功能描述：文本入库与图文混合入库共用的写入模型；Kind=image 时附带图片二进制，
    /// 由 <see cref="ShardManager.AddEntriesMixed"/> 写入向量库（带图片向量标头）、源数据库与 C 库（data3.bin）。
    /// </summary>
    public sealed class ShardWriteItem
    {
        /// <summary>向量（文本向量或图片向量）。</summary>
        public float[] Vector { get; init; } = Array.Empty<float>();

        /// <summary>源文本；图片条目为图片说明（可为空）。</summary>
        public string Text { get; init; } = "";

        /// <summary>分类。</summary>
        public string? Category { get; init; }

        /// <summary>来源。</summary>
        public string? Source { get; init; }

        /// <summary>标签。</summary>
        public List<string>? Tags { get; init; }

        /// <summary>分块序号。</summary>
        public int ChunkIndex { get; init; }

        /// <summary>总分块数。</summary>
        public int TotalChunks { get; init; }

        /// <summary>条目类型：text（默认）或 image。</summary>
        public string Kind { get; init; } = ShardManager.KindText;

        /// <summary>关联组 ID：同一批次入库的文本与图片共享同一个组，用于双向关联检索。</summary>
        public string GroupId { get; init; } = "";

        /// <summary>图片二进制（仅图片条目）。</summary>
        public byte[]? ImageBytes { get; init; }

        /// <summary>图片名称。</summary>
        public string ImageName { get; init; } = "";

        /// <summary>图片 MIME 类型。</summary>
        public string ImageMime { get; init; } = "";

        /// <summary>图片宽度（像素）。</summary>
        public int ImageWidth { get; init; }

        /// <summary>图片高度（像素）。</summary>
        public int ImageHeight { get; init; }

        /// <summary>图片二进制 SHA256。</summary>
        public string ImageSha256 { get; init; } = "";
    }

    /// <summary>
    /// C 库（data3.bin）单条图片记录的元信息。
    /// 功能描述：随图片二进制一起写入 C 库，使 C 库自描述——重建索引时无需依赖 offset.index 即可恢复图片属性。
    /// </summary>
    public sealed class ImageRecordMeta
    {
        /// <summary>图片名称。</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        /// <summary>MIME 类型。</summary>
        [JsonPropertyName("mime")]
        public string Mime { get; set; } = "";

        /// <summary>宽度（像素）。</summary>
        [JsonPropertyName("width")]
        public int Width { get; set; }

        /// <summary>高度（像素）。</summary>
        [JsonPropertyName("height")]
        public int Height { get; set; }

        /// <summary>图片二进制 SHA256。</summary>
        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = "";

        /// <summary>关联组 ID。</summary>
        [JsonPropertyName("group_id")]
        public string GroupId { get; set; } = "";

        /// <summary>图片说明。</summary>
        [JsonPropertyName("caption")]
        public string Caption { get; set; } = "";
    }

    /// <summary>
    /// 分片管理器 —— 图文混合扩展（v1.1）。
    /// 功能描述：在原 A/B 库基础上新增 C 库（data3.bin）存放图片二进制；图片向量与文本向量存同一向量库（data.bin），
    /// 但图片向量记录带 8 字节标头（魔数 + 类型 + 版本），检索时据此区分：文本检索不查图片向量，图片检索不查文本向量。
    /// </summary>
    public partial class ShardManager
    {
        /// <summary>文本条目类型标记。</summary>
        public const string KindText = "text";

        /// <summary>图片条目类型标记。</summary>
        public const string KindImage = "image";

        /// <summary>图片向量标头长度（字节）。</summary>
        public const int VectorHeaderSize = 8;

        /// <summary>图片向量标头魔数：0xFF 'C' 'A' 'T'（作为 int32 远大于任何合法维度，不会与旧格式的维度头混淆）。</summary>
        private static readonly byte[] VectorHeaderMagic = { 0xFF, (byte)'C', (byte)'A', (byte)'T' };

        /// <summary>标头中的类型字节：图片向量。</summary>
        private const byte VectorHeaderKindImage = 1;

        /// <summary>标头格式版本。</summary>
        private const byte VectorHeaderVersion = 1;

        /// <summary>C 库文件名（图片二进制库）。</summary>
        public const string ImageLibraryFileName = "data3.bin";

        /// <summary>单条向量允许的最大维度（防御损坏数据）。</summary>
        private const int MaxVectorDimension = 65536;

        #region 向量记录读写（标头识别）

        /// <summary>
        /// 判断一个条目是否为图片条目。
        /// 功能描述：以 offset.index 中的 vector_kind 为准；旧数据没有该字段，按文本处理。
        /// </summary>
        /// <param name="entry">偏移索引条目。</param>
        /// <returns>图片条目返回 true。</returns>
        internal static bool IsImageEntry(OffsetEntry? entry)
            => entry?.Metadata != null && string.Equals(entry.Metadata.VectorKind, KindImage, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 把一条向量记录写入向量库。
        /// 功能描述：图片向量先写 8 字节标头（魔数 + 类型 + 版本 + 保留），再写 [int32 维度][float32 数组]；
        /// 文本向量保持原格式（无标头），因此旧数据与新文本数据完全兼容。
        /// </summary>
        /// <param name="writer">二进制写入器。</param>
        /// <param name="vector">向量。</param>
        /// <param name="isImage">是否为图片向量。</param>
        internal static void WriteVectorRecord(BinaryWriter writer, float[] vector, bool isImage)
        {
            if (isImage)
            {
                writer.Write(VectorHeaderMagic);
                writer.Write(VectorHeaderKindImage);
                writer.Write(VectorHeaderVersion);
                writer.Write((ushort)0);
            }

            writer.Write(vector.Length);
            foreach (var f in vector)
            {
                writer.Write(f);
            }
        }

        /// <summary>
        /// 从向量库读取一条向量记录。
        /// 功能描述：读取偏移量处的记录，自动识别是否带图片向量标头；数据不完整或维度非法时返回 false。
        /// </summary>
        /// <param name="fs">已打开的 data.bin 文件流。</param>
        /// <param name="offset">记录起始偏移量。</param>
        /// <param name="vector">读取到的向量。</param>
        /// <param name="kind">记录类型：text 或 image。</param>
        /// <returns>读取成功返回 true。</returns>
        internal static bool TryReadVectorRecord(FileStream fs, long offset, out float[] vector, out string kind)
        {
            vector = Array.Empty<float>();
            kind = KindText;

            if (offset < 0 || offset > fs.Length - 4)
            {
                return false;
            }

            fs.Seek(offset, SeekOrigin.Begin);

            var dimBuffer = new byte[4];
            if (!ReadExactly(fs, dimBuffer, 0, 4))
            {
                return false;
            }

            // 文本向量：维度就在记录开头（offset）；图片向量：维度在 8 字节标头之后（offset + 8）
            long dimOffset = offset;
            if (dimBuffer[0] == VectorHeaderMagic[0] && dimBuffer[1] == VectorHeaderMagic[1]
                && dimBuffer[2] == VectorHeaderMagic[2] && dimBuffer[3] == VectorHeaderMagic[3])
            {
                // 图片向量：先读完标头剩余 4 字节（类型、版本、保留），再读维度
                var headerRest = new byte[VectorHeaderSize - 4];
                if (!ReadExactly(fs, headerRest, 0, headerRest.Length))
                {
                    return false;
                }

                kind = headerRest[0] == VectorHeaderKindImage ? KindImage : KindText;
                dimOffset = offset + VectorHeaderSize;

                if (!ReadExactly(fs, dimBuffer, 0, 4))
                {
                    return false;
                }
            }

            var dim = BitConverter.ToInt32(dimBuffer, 0);
            if (dim <= 0 || dim > MaxVectorDimension)
            {
                return false;
            }

            var byteCount = (long)dim * 4;
            if (dimOffset + 4 + byteCount > fs.Length)
            {
                return false;
            }

            var buffer = new byte[byteCount];
            if (!ReadExactly(fs, buffer, 0, buffer.Length))
            {
                return false;
            }

            var result = new float[dim];
            Buffer.BlockCopy(buffer, 0, result, 0, buffer.Length);
            vector = result;
            return true;
        }

        /// <summary>
        /// 从文件流精确读取指定字节数。
        /// 功能描述：FileStream.Read 可能返回不足请求的字节数，这里循环读取直到读满或到达文件末尾。
        /// </summary>
        /// <param name="fs">文件流。</param>
        /// <param name="buffer">目标缓冲区。</param>
        /// <param name="offset">缓冲区偏移。</param>
        /// <param name="count">需要读取的字节数。</param>
        /// <returns>读满返回 true；提前到达文件末尾返回 false。</returns>
        private static bool ReadExactly(FileStream fs, byte[] buffer, int offset, int count)
        {
            var total = 0;
            while (total < count)
            {
                var read = fs.Read(buffer, offset + total, count - total);
                if (read <= 0)
                {
                    return false;
                }

                total += read;
            }

            return true;
        }

        #endregion

        #region 图文混合写入

        /// <summary>
        /// 批量写入图文混合记录（带文件锁重试）。
        /// 功能描述：同一批次可同时包含文本条目与图片条目；文本写 A/B 库，图片额外写 C 库并给向量加标头。
        /// </summary>
        /// <param name="shardId">目标分片 ID。</param>
        /// <param name="items">待写入记录列表。</param>
        /// <param name="maxRetries">遇到文件锁时的最大重试次数。</param>
        /// <returns>写入后的条目 ID 列表（顺序与 items 一致）。</returns>
        public List<string> AddEntriesMixed(string shardId, List<ShardWriteItem> items, int maxRetries = 10)
        {
            if (items is null || items.Count == 0)
            {
                return new List<string>();
            }

            var shardLockObj = _shardWriteLocks.GetOrAdd(shardId, _ => new object());
            Exception? lastException = null;

            lock (shardLockObj)
            {
                for (var attempt = 0; attempt <= maxRetries; attempt++)
                {
                    try
                    {
                        return AddEntriesMixedCore(shardId, items);
                    }
                    catch (IOException ex) when (attempt < maxRetries && IsFileLockError(ex))
                    {
                        lastException = ex;
                        var delayMs = (int)Math.Pow(2, Math.Min(attempt, 6)) * 50 + Random.Shared.Next(0, 50);
                        RagLog.WriteLine($"[ShardManager] 图文写入遇到文件锁，{delayMs}ms 后重试 ({attempt + 1}/{maxRetries}): {ex.Message}");
                        Thread.Sleep(delayMs);
                    }
                }
            }

            throw new IOException($"写入分片 {shardId} 失败，已重试 {maxRetries} 次，上次错误: {lastException?.Message}");
        }

        /// <summary>
        /// 图文混合写入的核心实现。
        /// 功能描述：单次锁内完成向量库、源数据库、C 库的追加写入与偏移索引更新；只把文本条目写入 FTS 倒排索引。
        /// </summary>
        /// <param name="shardId">目标分片 ID。</param>
        /// <param name="items">待写入记录列表。</param>
        /// <returns>写入后的条目 ID 列表。</returns>
        private List<string> AddEntriesMixedCore(string shardId, List<ShardWriteItem> items)
        {
            lock (_lock)
            {
                var shardPath = Path.Combine(_ragRoot, shardId);
                var dataBinPath = Path.Combine(shardPath, "data.bin");
                var data2BinPath = Path.Combine(shardPath, "data2.bin");
                var data3BinPath = Path.Combine(shardPath, ImageLibraryFileName);

                var offsetIndex = LoadOffsetIndexFromPath(shardPath);
                var entryIds = new List<string>(items.Count);
                var hasImages = items.Any(i => string.Equals(i.Kind, KindImage, StringComparison.OrdinalIgnoreCase));

                using (var dataFs = new FileStream(dataBinPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var dataBw = new BinaryWriter(dataFs, Encoding.UTF8, false))
                using (var srcFs = new FileStream(data2BinPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var srcBw = new BinaryWriter(srcFs, Encoding.UTF8, false))
                {
                    FileStream? imgFs = null;
                    BinaryWriter? imgBw = null;
                    try
                    {
                        dataFs.Seek(0, SeekOrigin.End);
                        srcFs.Seek(0, SeekOrigin.End);

                        if (hasImages)
                        {
                            imgFs = new FileStream(data3BinPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                            imgBw = new BinaryWriter(imgFs, Encoding.UTF8, false);
                            imgFs.Seek(0, SeekOrigin.End);
                        }

                        foreach (var item in items)
                        {
                            var entryId = Guid.NewGuid().ToString("N");
                            var isImage = string.Equals(item.Kind, KindImage, StringComparison.OrdinalIgnoreCase);
                            var timestamp = Now();

                            // A 库（data.bin）：向量；图片向量带标头
                            var dataOffset = dataFs.Position;
                            WriteVectorRecord(dataBw, item.Vector, isImage);
                            var dataLength = (int)(dataFs.Position - dataOffset);

                            // B 库（data2.bin）：源文本；图片条目写图片说明
                            var text = item.Text ?? string.Empty;
                            var textBytes = Encoding.UTF8.GetBytes(text);
                            var data2Offset = srcFs.Position;
                            srcBw.Write(textBytes.Length);
                            srcBw.Write(textBytes);
                            var data2Length = (int)(srcFs.Position - data2Offset);

                            // C 库（data3.bin）：图片二进制，多张图片存同一文件，记录偏移量
                            long data3Offset = 0;
                            var data3Length = 0;
                            if (isImage && imgFs != null && imgBw != null)
                            {
                                var imageBytes = item.ImageBytes ?? Array.Empty<byte>();
                                var meta = new ImageRecordMeta
                                {
                                    Name = item.ImageName,
                                    Mime = item.ImageMime,
                                    Width = item.ImageWidth,
                                    Height = item.ImageHeight,
                                    Sha256 = item.ImageSha256,
                                    GroupId = item.GroupId ?? "",
                                    Caption = text
                                };
                                var metaBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(meta));

                                data3Offset = imgFs.Position;
                                imgBw.Write(metaBytes.Length);
                                imgBw.Write(metaBytes);
                                imgBw.Write(imageBytes.Length);
                                imgBw.Write(imageBytes);
                                data3Length = (int)(imgFs.Position - data3Offset);
                            }

                            var hash = isImage && item.ImageSha256.Length >= 16
                                ? item.ImageSha256[..16]
                                : ComputeHash(text);

                            offsetIndex.Entries[entryId] = new OffsetEntry
                            {
                                DataOffset = dataOffset,
                                DataLength = dataLength,
                                Data2Offset = data2Offset,
                                Data2Length = data2Length,
                                Data3Offset = data3Offset,
                                Data3Length = data3Length,
                                Hash = hash,
                                Timestamp = timestamp,
                                IsDeleted = false,
                                Metadata = new EntryMetadata
                                {
                                    Source = item.Source ?? "",
                                    Category = item.Category ?? "",
                                    Tags = item.Tags ?? new List<string>(),
                                    ChunkIndex = item.ChunkIndex,
                                    TotalChunks = item.TotalChunks,
                                    VectorKind = isImage ? KindImage : KindText,
                                    GroupId = item.GroupId ?? "",
                                    ImageName = item.ImageName,
                                    ImageMime = item.ImageMime,
                                    ImageWidth = item.ImageWidth,
                                    ImageHeight = item.ImageHeight,
                                    ImageSize = isImage ? (item.ImageBytes?.Length ?? 0) : 0,
                                    ImageSha256 = item.ImageSha256
                                }
                            };

                            entryIds.Add(entryId);
                        }

                        dataBw.Flush();
                        srcBw.Flush();
                        dataFs.Flush(true);
                        srcFs.Flush(true);

                        if (imgFs != null && imgBw != null)
                        {
                            imgBw.Flush();
                            imgFs.Flush(true);
                        }
                    }
                    finally
                    {
                        imgBw?.Dispose();
                        imgFs?.Dispose();
                    }
                }

                offsetIndex.UpdatedAt = Now();
                SaveOffsetIndex(shardPath, offsetIndex);
                UpdateShardCount(shardId, offsetIndex);

                RagLog.WriteLine($"[ShardManager] 图文混合写入 {items.Count} 条到分片 {shardId}（图片 {items.Count(i => string.Equals(i.Kind, KindImage, StringComparison.OrdinalIgnoreCase))} 条）");

                VectorMemoryCache.Invalidate(shardId);

                // FTS 倒排索引只收录文本条目，图片条目不参与文本检索
                if (_ftsIndex != null)
                {
                    var docs = new Dictionary<string, string>();
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (!string.Equals(items[i].Kind, KindImage, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrEmpty(items[i].Text))
                        {
                            docs[entryIds[i]] = items[i].Text;
                        }
                    }

                    if (docs.Count > 0)
                    {
                        _ftsIndex.IndexDocuments(docs);
                    }
                }

                return entryIds;
            }
        }

        #endregion

        #region 按类型检索与关联查询

        /// <summary>
        /// 按向量类型检索（图片检索用）。
        /// 功能描述：全量扫描所有分片，只保留指定类型的向量（图片检索只查图片向量，文本检索只查文本向量），
        /// 计算余弦相似度后返回 Top-K，并补齐文本与元数据。不使用查询缓存与 FTS。
        /// </summary>
        /// <param name="queryVector">查询向量。</param>
        /// <param name="kind">要检索的向量类型：image 或 text。</param>
        /// <param name="topK">返回条数。</param>
        /// <param name="threshold">最低相似度阈值。</param>
        /// <param name="tags">标签筛选；null 表示不过滤。</param>
        /// <returns>按相似度降序排列的结果列表。</returns>
        public List<SearchResult> RecallByKind(float[] queryVector, string kind, int topK = 5, float threshold = 0.0f, List<string>? tags = null)
        {
            var masterIndex = GetMasterIndex();
            var candidates = new List<SearchCandidate>();

            foreach (var shard in masterIndex.Shards)
            {
                candidates.AddRange(GetShardCandidates(shard.Id));
            }

            candidates = candidates
                .Where(c => string.Equals(c.Kind, kind, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count == 0)
            {
                return new List<SearchResult>();
            }

            if (tags is { Count: > 0 })
            {
                candidates = FilterByTags(candidates, tags);
            }

            if (candidates.Count == 0)
            {
                return new List<SearchResult>();
            }

            var results = VectorIndex.Search(queryVector, candidates, topK, threshold, useParallel: true);
            FillResultDetails(results);
            return results;
        }

        /// <summary>
        /// 按标签过滤候选条目。
        /// 功能描述：只保留包含任意一个指定标签的条目。
        /// </summary>
        /// <param name="candidates">候选条目。</param>
        /// <param name="tags">标签列表。</param>
        /// <returns>过滤后的候选条目。</returns>
        private List<SearchCandidate> FilterByTags(List<SearchCandidate> candidates, List<string> tags)
        {
            var tagSet = new HashSet<string>(tags.Where(t => !string.IsNullOrWhiteSpace(t)));
            if (tagSet.Count == 0)
            {
                return candidates;
            }

            var filtered = new List<SearchCandidate>();
            foreach (var shard in GetMasterIndex().Shards)
            {
                var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                foreach (var candidate in candidates)
                {
                    if (offsetIndex.Entries.TryGetValue(candidate.Id, out var entry)
                        && entry.Metadata?.Tags != null
                        && entry.Metadata.Tags.Any(t => tagSet.Contains(t)))
                    {
                        filtered.Add(candidate);
                    }
                }
            }

            RagLog.WriteLine($"[Recall] 标签筛选: {candidates.Count} → {filtered.Count} 条 (标签: {string.Join(",", tags)})");
            return filtered;
        }

        /// <summary>
        /// 补齐检索结果的文本、分片与元数据。
        /// 功能描述：按分片批量读取源文本，并从 offset.index 填充来源、标签、类型、关联组与图片信息。
        /// 缓存命中的结果只有 id/score/text，也通过这里补齐，保证关联图片等信息不丢失。
        /// </summary>
        /// <param name="results">待补齐的结果列表（原地修改）。</param>
        public void FillResultDetails(List<SearchResult> results)
        {
            if (results.Count == 0)
            {
                return;
            }

            var masterIndex = GetMasterIndex();
            var idsByShard = new Dictionary<string, List<string>>();

            foreach (var r in results)
            {
                foreach (var shard in masterIndex.Shards)
                {
                    var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                    if (offsetIndex.Entries.ContainsKey(r.Id))
                    {
                        if (!idsByShard.ContainsKey(shard.Id))
                        {
                            idsByShard[shard.Id] = new List<string>();
                        }

                        idsByShard[shard.Id].Add(r.Id);
                        break;
                    }
                }
            }

            var textMap = new Dictionary<string, string>();
            foreach (var (shardId, ids) in idsByShard)
            {
                foreach (var kv in BatchReadSourceText(shardId, ids))
                {
                    textMap[kv.Key] = kv.Value;
                }
            }

            var entryToShard = new Dictionary<string, string>();
            var entryMeta = new Dictionary<string, OffsetEntry>();

            foreach (var (shardId, ids) in idsByShard)
            {
                var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shardId));
                foreach (var id in ids)
                {
                    entryToShard[id] = shardId;
                    if (offsetIndex.Entries.TryGetValue(id, out var offsetEntry))
                    {
                        entryMeta[id] = offsetEntry;
                    }
                }
            }

            foreach (var r in results)
            {
                if (textMap.TryGetValue(r.Id, out var text))
                {
                    r.Text = text;
                }

                if (entryToShard.TryGetValue(r.Id, out var sid))
                {
                    r.ShardId = sid;
                }

                if (entryMeta.TryGetValue(r.Id, out var entry))
                {
                    var meta = entry.Metadata ?? new EntryMetadata();
                    r.Source = meta.Source;
                    r.Category = meta.Category;
                    r.Tags = meta.Tags ?? new List<string>();
                    r.ChunkIndex = meta.ChunkIndex;
                    r.TotalChunks = meta.TotalChunks;
                    r.Timestamp = entry.Timestamp;
                    r.Kind = string.IsNullOrEmpty(meta.VectorKind) ? KindText : meta.VectorKind;
                    r.GroupId = meta.GroupId;
                    r.ImageName = meta.ImageName;
                    r.ImageMime = meta.ImageMime;
                    r.ImageWidth = meta.ImageWidth;
                    r.ImageHeight = meta.ImageHeight;
                    r.ImageBytes = meta.ImageSize;
                }
                else
                {
                    r.Kind = KindText;
                }
            }
        }

        /// <summary>
        /// 按关联组查询另一侧的条目。
        /// 功能描述：给定一组关联组 ID，返回这些组内指定类型（text 或 image）的全部未删除条目，
        /// 用于“文本检索返回关联图片 / 图片检索返回关联文本”。
        /// </summary>
        /// <param name="groupIds">关联组 ID 集合。</param>
        /// <param name="kind">要返回的条目类型。</param>
        /// <param name="maxPerGroup">每组最多返回的条数（0 表示不限制）。</param>
        /// <returns>匹配到的条目列表。</returns>
        public List<SearchResult> FindByGroupIds(IEnumerable<string> groupIds, string kind, int maxPerGroup = 0)
        {
            var result = new List<SearchResult>();
            var groupSet = new HashSet<string>(groupIds.Where(g => !string.IsNullOrWhiteSpace(g)), StringComparer.Ordinal);
            if (groupSet.Count == 0)
            {
                return result;
            }

            var perGroupCount = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var shard in GetMasterIndex().Shards)
            {
                var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                var matchedIds = new List<string>();

                foreach (var (id, entry) in offsetIndex.Entries)
                {
                    if (entry.IsDeleted || entry.Metadata == null)
                    {
                        continue;
                    }

                    if (!groupSet.Contains(entry.Metadata.GroupId))
                    {
                        continue;
                    }

                    var entryKind = string.IsNullOrEmpty(entry.Metadata.VectorKind) ? KindText : entry.Metadata.VectorKind;
                    if (!string.Equals(entryKind, kind, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (maxPerGroup > 0)
                    {
                        perGroupCount.TryGetValue(entry.Metadata.GroupId, out var count);
                        if (count >= maxPerGroup)
                        {
                            continue;
                        }

                        perGroupCount[entry.Metadata.GroupId] = count + 1;
                    }

                    matchedIds.Add(id);
                }

                if (matchedIds.Count == 0)
                {
                    continue;
                }

                var texts = BatchReadSourceText(shard.Id, matchedIds);
                foreach (var id in matchedIds)
                {
                    var entry = offsetIndex.Entries[id];
                    var meta = entry.Metadata ?? new EntryMetadata();
                    result.Add(new SearchResult
                    {
                        Id = id,
                        ShardId = shard.Id,
                        Text = texts.TryGetValue(id, out var text) ? text : "",
                        Score = 0f,
                        Source = meta.Source,
                        Category = meta.Category,
                        Tags = meta.Tags ?? new List<string>(),
                        ChunkIndex = meta.ChunkIndex,
                        TotalChunks = meta.TotalChunks,
                        Timestamp = entry.Timestamp,
                        Kind = string.IsNullOrEmpty(meta.VectorKind) ? KindText : meta.VectorKind,
                        GroupId = meta.GroupId,
                        ImageName = meta.ImageName,
                        ImageMime = meta.ImageMime,
                        ImageWidth = meta.ImageWidth,
                        ImageHeight = meta.ImageHeight,
                        ImageBytes = meta.ImageSize
                    });
                }
            }

            return result;
        }

        /// <summary>
        /// 在所有分片中定位一个条目。
        /// 功能描述：按条目 ID 找到所属分片与偏移索引记录；用于读取图片二进制等场景。
        /// </summary>
        /// <param name="entryId">条目 ID。</param>
        /// <param name="shardId">所属分片 ID。</param>
        /// <param name="entry">偏移索引记录。</param>
        /// <returns>找到返回 true。</returns>
        public bool TryLocateEntry(string entryId, out string shardId, out OffsetEntry entry)
        {
            shardId = "";
            entry = new OffsetEntry();

            if (string.IsNullOrWhiteSpace(entryId))
            {
                return false;
            }

            foreach (var shard in GetMasterIndex().Shards)
            {
                var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                if (offsetIndex.Entries.TryGetValue(entryId, out var found))
                {
                    shardId = shard.Id;
                    entry = found;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 从 C 库读取图片二进制。
        /// 功能描述：按 offset.index 记录的 data3_offset / data3_length 局部读取 data3.bin。
        /// </summary>
        /// <param name="shardId">分片 ID。</param>
        /// <param name="entryId">条目 ID。</param>
        /// <returns>图片字节；不存在或已删除返回 null。</returns>
        public byte[]? ReadImageBytes(string shardId, string entryId)
        {
            var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shardId));
            if (!offsetIndex.Entries.TryGetValue(entryId, out var entry) || entry.IsDeleted)
            {
                return null;
            }

            if (entry.Data3Length <= 0)
            {
                return null;
            }

            var data3Path = Path.Combine(_ragRoot, shardId, ImageLibraryFileName);
            if (!File.Exists(data3Path))
            {
                return null;
            }

            using var fs = new FileStream(data3Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(entry.Data3Offset, SeekOrigin.Begin);
            using var br = new BinaryReader(fs, Encoding.UTF8, false);

            var metaLen = br.ReadInt32();
            if (metaLen < 0 || metaLen > entry.Data3Length)
            {
                return null;
            }

            br.ReadBytes(metaLen);
            var dataLen = br.ReadInt32();
            if (dataLen < 0)
            {
                return null;
            }

            var bytes = br.ReadBytes(dataLen);
            return bytes.Length == dataLen ? bytes : null;
        }

        /// <summary>
        /// 统计文本与图片条目数量。
        /// 功能描述：扫描各分片 offset.index 统计未删除条目的类型分布。
        /// </summary>
        /// <returns>（文本条目数，图片条目数）。</returns>
        public (int TextCount, int ImageCount) CountEntriesByKind()
        {
            var text = 0;
            var image = 0;

            foreach (var shard in GetMasterIndex().Shards)
            {
                var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                foreach (var entry in offsetIndex.Entries.Values)
                {
                    if (entry.IsDeleted)
                    {
                        continue;
                    }

                    if (IsImageEntry(entry))
                    {
                        image++;
                    }
                    else
                    {
                        text++;
                    }
                }
            }

            return (text, image);
        }

        /// <summary>
        /// 统计未删除的文本条目数量。
        /// 功能描述：FTS 倒排索引只收录文本条目，重建判断时用这个数量与索引文档数比较。
        /// </summary>
        /// <returns>未删除的文本条目数。</returns>
        private int CountTextEntries()
        {
            var count = 0;
            foreach (var shard in GetMasterIndex().Shards)
            {
                var offsetIndex = LoadOffsetIndexFromPath(Path.Combine(_ragRoot, shard.Id));
                foreach (var entry in offsetIndex.Entries.Values)
                {
                    if (!entry.IsDeleted && !IsImageEntry(entry))
                    {
                        count++;
                    }
                }
            }

            return count;
        }

        #endregion
    }
}
