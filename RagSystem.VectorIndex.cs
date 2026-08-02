#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using RagSystem.Config;

namespace RagSystem.Shard
{
    /// <summary>
    /// 纯 C# 向量索引 —— 暴力余弦相似度 + AVX2/SSE SIMD 加速
    /// 无第三方依赖，跨平台 Windows/Linux 通吃
    /// </summary>
    public class VectorIndex
    {
        /// <summary>
        /// 是否支持 AVX2 指令集
        /// </summary>
        public static bool SupportsAvx2 => Avx2.IsSupported;

        /// <summary>
        /// 是否支持 SSE 指令集
        /// </summary>
        public static bool SupportsSse => Sse.IsSupported;

        /// <summary>
        /// 计算两个向量的余弦相似度（自动选择最优路径）
        /// </summary>
        public static float CosineSimilarity(float[] a, float[] b)
        {
            if (a.Length != b.Length)
                throw new ArgumentException($"向量维度不一致: {a.Length} vs {b.Length}");

            if (Avx2.IsSupported && a.Length >= 8)
                return CosineSimilarityAvx2(a, b);
            if (Sse.IsSupported && a.Length >= 4)
                return CosineSimilaritySse(a, b);
            return CosineSimilarityScalar(a, b);
        }

        /// <summary>
        /// AVX2 加速版 —— 每次处理 8 个 float
        /// </summary>
        private static float CosineSimilarityAvx2(float[] a, float[] b)
        {
            int len = a.Length;
            var sumDot = Vector256<float>.Zero;
            var sumA = Vector256<float>.Zero;
            var sumB = Vector256<float>.Zero;

            unsafe
            {
                fixed (float* pa = a, pb = b)
                {
                    int i = 0;
                    for (; i <= len - 8; i += 8)
                    {
                        var va = Avx.LoadVector256(pa + i);
                        var vb = Avx.LoadVector256(pb + i);
                        sumDot = Avx.Add(sumDot, Avx.Multiply(va, vb));
                        sumA = Avx.Add(sumA, Avx.Multiply(va, va));
                        sumB = Avx.Add(sumB, Avx.Multiply(vb, vb));
                    }

                    float dot = HorizontalSum256(sumDot);
                    float normA = HorizontalSum256(sumA);
                    float normB = HorizontalSum256(sumB);

                    // 处理尾部元素
                    for (; i < len; i++)
                    {
                        dot += pa[i] * pb[i];
                        normA += pa[i] * pa[i];
                        normB += pb[i] * pb[i];
                    }

                    float denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
                    return denom == 0 ? 0 : dot / denom;
                }
            }
        }

        /// <summary>
        /// SSE 加速版 —— 每次处理 4 个 float
        /// </summary>
        private static float CosineSimilaritySse(float[] a, float[] b)
        {
            int len = a.Length;
            var sumDot = Vector128<float>.Zero;
            var sumA = Vector128<float>.Zero;
            var sumB = Vector128<float>.Zero;

            unsafe
            {
                fixed (float* pa = a, pb = b)
                {
                    int i = 0;
                    for (; i <= len - 4; i += 4)
                    {
                        var va = Sse.LoadVector128(pa + i);
                        var vb = Sse.LoadVector128(pb + i);
                        sumDot = Sse.Add(sumDot, Sse.Multiply(va, vb));
                        sumA = Sse.Add(sumA, Sse.Multiply(va, va));
                        sumB = Sse.Add(sumB, Sse.Multiply(vb, vb));
                    }

                    float dot = HorizontalSum128(sumDot);
                    float normA = HorizontalSum128(sumA);
                    float normB = HorizontalSum128(sumB);

                    for (; i < len; i++)
                    {
                        dot += pa[i] * pb[i];
                        normA += pa[i] * pa[i];
                        normB += pb[i] * pb[i];
                    }

                    float denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
                    return denom == 0 ? 0 : dot / denom;
                }
            }
        }

        /// <summary>
        /// 标量版（兜底方案）
        /// </summary>
        private static float CosineSimilarityScalar(float[] a, float[] b)
        {
            float dot = 0, normA = 0, normB = 0;
            for (int i = 0; i < a.Length; i++)
            {
                dot += a[i] * b[i];
                normA += a[i] * a[i];
                normB += b[i] * b[i];
            }
            float denom = MathF.Sqrt(normA) * MathF.Sqrt(normB);
            return denom == 0 ? 0 : dot / denom;
        }

        #region 水平求和辅助

        private static unsafe float HorizontalSum256(Vector256<float> v)
        {
            // 将 256 位拆成两个 128 位相加
            var lo = v.GetLower();
            var hi = v.GetUpper();
            var sum = Sse.Add(lo, hi);
            return HorizontalSum128(sum);
        }

        private static unsafe float HorizontalSum128(Vector128<float> v)
        {
            // shuffle + add 将 4 个 float 归约到 1 个
            var shuf = Sse.Shuffle(v, v, 0x4E); // [2,3,0,1]
            var sum = Sse.Add(v, shuf);          // [0+2, 1+3, 2+0, 3+1]
            shuf = Sse.Shuffle(sum, sum, 0xB1);  // [1,0,3,2]
            sum = Sse.Add(sum, shuf);            // [0+2+1+3, ...]
            return sum.ToScalar();
        }

        #endregion

        /// <summary>
        /// 在向量集合中搜索 Top-K 最相似的向量（多线程加速版）
        /// 仅返回 Id + Score，文本需通过 BatchReadSourceText 按需加载
        /// </summary>
        /// <param name="query">查询向量</param>
        /// <param name="entries">候选条目列表（id + 向量）</param>
        /// <param name="topK">返回条数</param>
        /// <param name="threshold">最低相似度阈值</param>
        /// <param name="useParallel">是否使用多线程加速（默认 true）</param>
        /// <returns>按相似度降序排列的结果列表</returns>
        public static List<SearchResult> Search(
            float[] query,
            List<SearchCandidate> entries,
            int topK = 5,
            float threshold = 0.0f,
            bool useParallel = true)
        {
            if (entries.Count == 0)
                return new List<SearchResult>();

            // 从配置文件读取并行阈值（默认 50 条）
            // 大于此阈值使用多线程加速，否则单线程
            int parallelThreshold = ConfigManager.GetEnvInt("RAG_SEARCH_PARALLEL_THRESHOLD", 50);

            if (entries.Count < parallelThreshold || !useParallel)
            {
                return SearchSingleThread(query, entries, topK, threshold);
            }

            // 大数据量使用多线程并行
            return SearchParallel(query, entries, topK, threshold);
        }

        /// <summary>
        /// 单线程搜索（小数据量）
        /// </summary>
        private static List<SearchResult> SearchSingleThread(
            float[] query,
            List<SearchCandidate> entries,
            int topK,
            float threshold)
        {
            var scored = new List<(string id, float score)>(entries.Count);
            int skippedDim = 0;

            foreach (var entry in entries)
            {
                // 维度不匹配（换模型后旧数据混存场景）：跳过而非抛异常
                if (entry.Vector == null || entry.Vector.Length != query.Length) { skippedDim++; continue; }
                float score = CosineSimilarity(query, entry.Vector);
                if (score >= threshold)
                {
                    scored.Add((entry.Id, score));
                }
            }
            if (skippedDim > 0)
                Console.WriteLine($"[VectorIndex] ⚠ 跳过 {skippedDim} 个维度不匹配向量（疑似旧模型残留数据）");

            return scored
                .OrderByDescending(x => x.score)
                .Take(topK)
                .Select(x => new SearchResult
                {
                    Id = x.id,
                    Score = x.score
                })
                .ToList();
        }

        /// <summary>
        /// 多线程并行搜索（大数据量）
        /// 使用分块并行 + 无锁合并，优化性能
        /// </summary>
        private static List<SearchResult> SearchParallel(
            float[] query,
            List<SearchCandidate> entries,
            int topK,
            float threshold)
        {
            int totalEntries = entries.Count;
            int numWorkers = Math.Min(Environment.ProcessorCount, 8); // 最多 8 线程，避免过度竞争
            int[] skippedByWorker = new int[numWorkers];

            // 计算每个线程的工作量
            int chunkSize = (totalEntries + numWorkers - 1) / numWorkers;
            var workerResults = new List<(string id, float score)>[numWorkers];

            // 并行处理每个块
            Parallel.For(0, numWorkers, workerId =>
            {
                int start = workerId * chunkSize;
                int end = Math.Min(start + chunkSize, totalEntries);
                
                if (start >= totalEntries)
                {
                    workerResults[workerId] = new List<(string id, float score)>();
                    return;
                }

                var localResults = new List<(string id, float score)>(topK * 2);

                for (int i = start; i < end; i++)
                {
                    var entry = entries[i];
                    // 维度不匹配跳过（防御性兜底，避免换模型后整个召回失败）
                    if (entry.Vector == null || entry.Vector.Length != query.Length) { skippedByWorker[workerId]++; continue; }
                    float score = CosineSimilarity(query, entry.Vector);

                    if (score >= threshold)
                    {
                        localResults.Add((entry.Id, score));

                        // 本地剪枝：保持 topK * 2 条
                        if (localResults.Count > topK * 4)
                        {
                            localResults = localResults
                                .OrderByDescending(x => x.score)
                                .Take(topK * 2)
                                .ToList();
                        }
                    }
                }

                // 最终本地排序
                workerResults[workerId] = localResults
                    .OrderByDescending(x => x.score)
                    .Take(topK * 2)
                    .ToList();
            });

            int totalSkipped = 0;
            for (int i = 0; i < skippedByWorker.Length; i++) totalSkipped += skippedByWorker[i];
            if (totalSkipped > 0)
                Console.WriteLine($"[VectorIndex] ⚠ 跳过 {totalSkipped} 个维度不匹配向量（疑似旧模型残留数据）");

            // 合并所有线程的结果（无锁）
            return workerResults
                .Where(r => r != null)
                .SelectMany(r => r)
                .OrderByDescending(x => x.score)
                .Take(topK)
                .Select(x => new SearchResult
                {
                    Id = x.id,
                    Score = x.score
                })
                .ToList();
        }

        /// <summary>
        /// 批量性能测试（返回每秒可完成的查询次数 QPS）
        /// </summary>
        public static double Benchmark(float[] query, List<SearchCandidate> entries, int iterations = 100)
        {
            // 预热
            for (int i = 0; i < 5; i++)
                CosineSimilarity(query, entries[0].Vector);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
            {
                foreach (var entry in entries)
                    CosineSimilarity(query, entry.Vector);
            }
            sw.Stop();

            double totalComparisons = (double)iterations * entries.Count;
            double seconds = sw.Elapsed.TotalSeconds;
            return totalComparisons / seconds;
        }
    }

    // SearchCandidate 和 SearchResult 已移至 RagSystem.Shard.cs
}
