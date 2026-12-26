#nullable enable
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace RagSystem.Image
{
    /// <summary>
    /// 图片处理结果。
    /// 功能描述：承载“校验 + 压缩”之后的图片数据与元信息；失败时带明确的错误码与错误描述。
    /// </summary>
    public sealed class ImageProcessResult
    {
        /// <summary>是否处理成功。</summary>
        public bool Ok { get; set; }

        /// <summary>错误码：IMAGE_EMPTY / IMAGE_TOO_LARGE / IMAGE_TOO_LARGE_BYTES / IMAGE_UNSUPPORTED / IMAGE_PROCESS_FAILED。</summary>
        public string ErrorCode { get; set; } = "";

        /// <summary>错误描述（面向用户，可直接展示）。</summary>
        public string ErrorMessage { get; set; } = "";

        /// <summary>图片名称（文件名或调用方给的标识）。</summary>
        public string Name { get; set; } = "";

        /// <summary>入库时实际存储的字节（压缩后的 JPEG，或压缩后反而更大时保留的原字节）。</summary>
        public byte[] Data { get; set; } = Array.Empty<byte>();

        /// <summary>入库数据的 MIME 类型。</summary>
        public string Mime { get; set; } = "";

        /// <summary>入库数据的宽（像素）。</summary>
        public int Width { get; set; }

        /// <summary>入库数据的高（像素）。</summary>
        public int Height { get; set; }

        /// <summary>原始图片的宽（像素）。</summary>
        public int OriginalWidth { get; set; }

        /// <summary>原始图片的高（像素）。</summary>
        public int OriginalHeight { get; set; }

        /// <summary>原始字节数。</summary>
        public long OriginalBytes { get; set; }

        /// <summary>是否真的重新压缩过（false 表示保留了原字节）。</summary>
        public bool Compressed { get; set; }

        /// <summary>入库数据的 SHA256（十六进制小写）。</summary>
        public string Sha256 { get; set; } = "";

        /// <summary>
        /// 生成成功摘要文本。
        /// 功能描述：用于日志与接口返回，例如“pcb.png 800x600 → JPEG 120KB（压缩 62%）”。
        /// </summary>
        /// <returns>摘要文本。</returns>
        public string Describe()
        {
            if (!Ok)
            {
                return $"{Name}: {ErrorCode} {ErrorMessage}";
            }

            var sizeKb = Data.Length / 1024.0;
            if (Compressed && OriginalBytes > 0)
            {
                var ratio = (1.0 - (double)Data.Length / OriginalBytes) * 100.0;
                return $"{Name}: {OriginalWidth}x{OriginalHeight} → {Mime} {sizeKb:F1}KB（压缩 {ratio:F0}%）";
            }

            return $"{Name}: {Width}x{Height} {Mime} {sizeKb:F1}KB（保留原图）";
        }
    }

    /// <summary>
    /// 图片入库限制。
    /// 功能描述：与平台无关的常量集合，供接口、页面与校验逻辑引用。
    /// </summary>
    public static class ImageLimits
    {
        /// <summary>允许的最大宽度（像素）；超过即驳回。</summary>
        public const int MaxWidth = 1920;

        /// <summary>允许的最大高度（像素）；超过即驳回。</summary>
        public const int MaxHeight = 1080;

        /// <summary>允许的最大输入字节数（32MB），防止超大文件耗尽内存。</summary>
        public const long MaxInputBytes = 32L * 1024 * 1024;
    }

    /// <summary>
    /// 图片入库前处理器。
    /// 功能描述：入库前对图片做尺寸校验与压缩：尺寸超过 1920x1080 的图片直接驳回并返回明确错误；
    /// 未超限的图片统一重编码为 JPEG（质量 85），若重编码后体积不小于原图且原图已是压缩格式，则保留原字节。
    /// 依赖 System.Drawing.Common，仅在 Windows 上可用。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class ImageProcessor
    {
        /// <summary>允许的最大宽度（像素）。</summary>
        public const int MaxWidth = ImageLimits.MaxWidth;

        /// <summary>允许的最大高度（像素）。</summary>
        public const int MaxHeight = ImageLimits.MaxHeight;

        /// <summary>允许的最大输入字节数（32MB），防止超大文件耗尽内存。</summary>
        public const long MaxInputBytes = ImageLimits.MaxInputBytes;

        /// <summary>JPEG 压缩质量。</summary>
        public const long JpegQuality = 85L;

        /// <summary>
        /// 校验并压缩一张图片。
        /// 功能描述：空数据 → IMAGE_EMPTY；超过字节上限 → IMAGE_TOO_LARGE_BYTES；无法解码 → IMAGE_UNSUPPORTED；
        /// 宽或高超过 1920x1080 → IMAGE_TOO_LARGE（驳回）；其余重编码为 JPEG。
        /// </summary>
        /// <param name="input">原始图片字节。</param>
        /// <param name="name">图片名称（用于错误提示）。</param>
        /// <returns>处理结果。</returns>
        public static ImageProcessResult Process(byte[]? input, string name = "")
        {
            var result = new ImageProcessResult { Name = name };

            if (input is null || input.Length == 0)
            {
                result.ErrorCode = "IMAGE_EMPTY";
                result.ErrorMessage = $"图片 {name} 内容为空，已驳回";
                return result;
            }

            result.OriginalBytes = input.Length;

            if (input.LongLength > MaxInputBytes)
            {
                result.ErrorCode = "IMAGE_TOO_LARGE_BYTES";
                result.ErrorMessage = $"图片 {name} 大小 {input.LongLength / 1024 / 1024}MB 超过上限 {MaxInputBytes / 1024 / 1024}MB，已驳回";
                return result;
            }

            try
            {
                using var inStream = new MemoryStream(input, writable: false);
                using var image = System.Drawing.Image.FromStream(inStream, useEmbeddedColorManagement: false, validateImageData: false);

                result.OriginalWidth = image.Width;
                result.OriginalHeight = image.Height;

                if (image.Width > MaxWidth || image.Height > MaxHeight)
                {
                    result.ErrorCode = "IMAGE_TOO_LARGE";
                    result.ErrorMessage =
                        $"图片 {name} 尺寸 {image.Width}x{image.Height} 超过上限 {MaxWidth}x{MaxHeight}，已驳回";
                    return result;
                }

                using var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(Color.White);
                    graphics.CompositingQuality = CompositingQuality.HighQuality;
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.SmoothingMode = SmoothingMode.HighQuality;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    graphics.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height),
                        0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
                }

                using var outStream = new MemoryStream();
                using (var encoderParams = new EncoderParameters(1))
                {
                    encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
                    bitmap.Save(outStream, GetJpegCodec(), encoderParams);
                }

                var compressed = outStream.ToArray();
                var originalMime = DetectMime(input);

                if (compressed.Length >= input.Length && IsCompressedFormat(originalMime))
                {
                    // 重编码后没有变小：保留原字节，避免“压缩”反而增大
                    result.Data = input;
                    result.Mime = originalMime;
                    result.Compressed = false;
                }
                else
                {
                    result.Data = compressed;
                    result.Mime = "image/jpeg";
                    result.Compressed = true;
                }

                result.Width = image.Width;
                result.Height = image.Height;
                result.Sha256 = Convert.ToHexString(SHA256.HashData(result.Data)).ToLowerInvariant();
                result.Ok = true;
                return result;
            }
            catch (ArgumentException)
            {
                result.ErrorCode = "IMAGE_UNSUPPORTED";
                result.ErrorMessage = $"图片 {name} 不是受支持的图片格式（支持 PNG/JPEG/BMP/GIF/TIFF），已驳回";
                return result;
            }
            catch (OutOfMemoryException)
            {
                result.ErrorCode = "IMAGE_UNSUPPORTED";
                result.ErrorMessage = $"图片 {name} 数据损坏或过大，无法解码，已驳回";
                return result;
            }
            catch (Exception ex)
            {
                result.ErrorCode = "IMAGE_PROCESS_FAILED";
                result.ErrorMessage = $"图片 {name} 处理失败：{ex.Message}";
                return result;
            }
        }

        /// <summary>
        /// 根据文件头判断图片 MIME 类型。
        /// 功能描述：只读前几个字节，不解码整张图片；等价于 <see cref="ImageMime.Detect"/>。
        /// </summary>
        /// <param name="data">图片字节。</param>
        /// <returns>MIME 类型；无法识别时返回 application/octet-stream。</returns>
        public static string DetectMime(byte[] data) => ImageMime.Detect(data);

        /// <summary>
        /// 判断 MIME 是否已经是压缩格式。
        /// 功能描述：JPEG/PNG/GIF 已是压缩格式，重编码后变大时保留原字节。
        /// </summary>
        /// <param name="mime">MIME 类型。</param>
        /// <returns>已是压缩格式返回 true。</returns>
        private static bool IsCompressedFormat(string mime)
            => mime is "image/jpeg" or "image/png" or "image/gif";

        /// <summary>
        /// 获取 JPEG 编码器。
        /// 功能描述：从 GDI+ 编码器列表中查找 image/jpeg 编码器。
        /// </summary>
        /// <returns>JPEG 编码器信息。</returns>
        private static ImageCodecInfo GetJpegCodec()
        {
            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec is null)
            {
                throw new InvalidOperationException("当前系统缺少 JPEG 编码器");
            }

            return codec;
        }
    }

    /// <summary>
    /// 图片 MIME 识别。
    /// 功能描述：纯字节判断，不依赖任何平台 API；跨平台可用。
    /// </summary>
    public static class ImageMime
    {
        /// <summary>
        /// 根据文件头判断图片 MIME 类型。
        /// 功能描述：只读前几个字节，不解码整张图片。
        /// </summary>
        /// <param name="data">图片字节。</param>
        /// <returns>MIME 类型；无法识别时返回 application/octet-stream。</returns>
        public static string Detect(byte[] data)
        {
            if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            {
                return "image/png";
            }

            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                return "image/jpeg";
            }

            if (data.Length >= 6 && data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38)
            {
                return "image/gif";
            }

            if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D)
            {
                return "image/bmp";
            }

            return "application/octet-stream";
        }
    }

    /// <summary>
    /// 图片向量化接口。
    /// 功能描述：把图片字节转换为定长 float 向量，存储方式与文本向量一致（同一向量库、按偏移量记录）。
    /// 当前默认实现是本地感知特征（<see cref="LocalImageEmbedder"/>），不依赖任何外部模型服务。
    /// </summary>
    public interface IImageEmbedder
    {
        /// <summary>实现名称（写入日志与接口返回）。</summary>
        string Name { get; }

        /// <summary>输出向量维度。</summary>
        int Dimension { get; }

        /// <summary>
        /// 计算图片向量。
        /// 功能描述：输入为已通过校验/压缩的图片字节。
        /// </summary>
        /// <param name="imageBytes">图片字节。</param>
        /// <returns>定长向量（已 L2 归一化）。</returns>
        float[] Embed(byte[] imageBytes);
    }

    /// <summary>
    /// 不可用的图片向量化器。
    /// 功能描述：非 Windows 平台没有可用的图片解码器，使用这个占位实现；调用 Embed 时抛出明确异常。
    /// </summary>
    public sealed class UnsupportedImageEmbedder : IImageEmbedder
    {
        /// <summary>实现名称。</summary>
        public string Name => "unsupported";

        /// <summary>输出向量维度（不可用时为 0）。</summary>
        public int Dimension => 0;

        /// <summary>
        /// 计算图片向量。
        /// 功能描述：始终抛出平台不支持异常。
        /// </summary>
        /// <param name="imageBytes">图片字节。</param>
        /// <returns>不会返回。</returns>
        /// <exception cref="PlatformNotSupportedException">始终抛出。</exception>
        public float[] Embed(byte[] imageBytes)
            => throw new PlatformNotSupportedException("图片向量化依赖 System.Drawing，仅 Windows 可用");
    }

    /// <summary>
    /// 本地图片感知特征向量化器。
    /// 功能描述：纯本地、无外部依赖的确定性实现，输出 192 维向量，由三部分拼接而成：
    /// 1) 8x8 分块平均亮度（64 维，z-score 后归一化）——刻画整体明暗布局；
    /// 2) 9x8 差分哈希 dHash（64 维，±1）——刻画边缘与结构；
    /// 3) 4x4x4 RGB 颜色直方图（64 维，平方根归一化）——刻画配色。
    /// 三部分各自归一化后按权重拼接并整体 L2 归一化，因此可直接用余弦相似度比较。
    /// 相同图片的向量完全一致；视觉上相近的图片相似度较高。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class LocalImageEmbedder : IImageEmbedder
    {
        /// <summary>输出向量维度。</summary>
        public const int VectorDimension = 192;

        /// <summary>分析画布边长（像素）。</summary>
        private const int CanvasSize = 32;

        /// <summary>亮度布局权重。</summary>
        private const float WeightLayout = 0.45f;

        /// <summary>结构哈希权重。</summary>
        private const float WeightHash = 0.35f;

        /// <summary>颜色直方图权重。</summary>
        private const float WeightColor = 0.20f;

        /// <summary>
        /// 实现名称。
        /// 功能描述：固定为 local-perceptual。
        /// </summary>
        public string Name => "local-perceptual";

        /// <summary>
        /// 输出向量维度。
        /// 功能描述：固定 192 维。
        /// </summary>
        public int Dimension => VectorDimension;

        /// <summary>
        /// 计算图片向量。
        /// 功能描述：把图片缩放到 32x32 画布后提取三组特征并拼接归一化。
        /// </summary>
        /// <param name="imageBytes">图片字节。</param>
        /// <returns>192 维向量。</returns>
        public float[] Embed(byte[] imageBytes)
        {
            if (imageBytes is null || imageBytes.Length == 0)
            {
                throw new ArgumentException("图片字节为空，无法计算向量", nameof(imageBytes));
            }

            using var inStream = new MemoryStream(imageBytes, writable: false);
            using var image = System.Drawing.Image.FromStream(inStream, useEmbeddedColorManagement: false, validateImageData: false);

            var canvas = RenderToCanvas(image, CanvasSize, CanvasSize);
            var hashCanvas = RenderToCanvas(image, 9, 8);

            try
            {
                var layout = ComputeLayoutFeature(canvas);
                var hash = ComputeHashFeature(hashCanvas);
                var color = ComputeColorFeature(canvas);

                var vector = new float[VectorDimension];
                Array.Copy(layout, 0, vector, 0, 64);
                Array.Copy(hash, 0, vector, 64, 64);
                Array.Copy(color, 0, vector, 128, 64);

                for (var i = 0; i < 64; i++)
                {
                    vector[i] *= WeightLayout;
                    vector[64 + i] *= WeightHash;
                    vector[128 + i] *= WeightColor;
                }

                Normalize(vector);
                return vector;
            }
            finally
            {
                canvas.Dispose();
                hashCanvas.Dispose();
            }
        }

        /// <summary>
        /// 把图片渲染到指定尺寸的画布。
        /// 功能描述：白底、高质量插值；统一成 24 位 RGB 以便按字节读取。
        /// </summary>
        /// <param name="image">源图片。</param>
        /// <param name="width">画布宽。</param>
        /// <param name="height">画布高。</param>
        /// <returns>渲染后的位图（调用方负责释放）。</returns>
        private static Bitmap RenderToCanvas(System.Drawing.Image image, int width, int height)
        {
            var canvas = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using var graphics = Graphics.FromImage(canvas);
            graphics.Clear(Color.White);
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(image, new Rectangle(0, 0, width, height),
                0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            return canvas;
        }

        /// <summary>
        /// 读取位图全部像素。
        /// 功能描述：按 BGR 顺序返回每行像素字节。
        /// </summary>
        /// <param name="bitmap">位图。</param>
        /// <returns>像素字节（长度 = 宽 * 高 * 3）。</returns>
        private static byte[] ReadPixels(Bitmap bitmap)
        {
            var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var stride = data.Stride;
                var raw = new byte[stride * bitmap.Height];
                Marshal.Copy(data.Scan0, raw, 0, raw.Length);

                if (stride == bitmap.Width * 3)
                {
                    return raw;
                }

                // 行末有对齐填充时逐行拷贝
                var pixels = new byte[bitmap.Width * bitmap.Height * 3];
                for (var y = 0; y < bitmap.Height; y++)
                {
                    Buffer.BlockCopy(raw, y * stride, pixels, y * bitmap.Width * 3, bitmap.Width * 3);
                }

                return pixels;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        /// <summary>
        /// 计算 8x8 分块平均亮度特征。
        /// 功能描述：32x32 画布按 4x4 像素分块求平均亮度，z-score 后归一化为单位向量。
        /// </summary>
        /// <param name="canvas">32x32 画布。</param>
        /// <returns>64 维特征。</returns>
        private static float[] ComputeLayoutFeature(Bitmap canvas)
        {
            var pixels = ReadPixels(canvas);
            var blocks = new float[64];
            var blockSize = CanvasSize / 8;

            for (var by = 0; by < 8; by++)
            {
                for (var bx = 0; bx < 8; bx++)
                {
                    double sum = 0;
                    for (var y = 0; y < blockSize; y++)
                    {
                        for (var x = 0; x < blockSize; x++)
                        {
                            var px = bx * blockSize + x;
                            var py = by * blockSize + y;
                            var idx = (py * CanvasSize + px) * 3;
                            sum += 0.114 * pixels[idx] + 0.587 * pixels[idx + 1] + 0.299 * pixels[idx + 2];
                        }
                    }

                    blocks[by * 8 + bx] = (float)(sum / (blockSize * blockSize));
                }
            }

            var mean = blocks.Average();
            double variance = 0;
            for (var i = 0; i < 64; i++)
            {
                variance += (blocks[i] - mean) * (blocks[i] - mean);
            }

            var std = Math.Sqrt(variance / 64.0);
            if (std < 1e-6)
            {
                return new float[64];
            }

            for (var i = 0; i < 64; i++)
            {
                blocks[i] = (float)((blocks[i] - mean) / std);
            }

            Normalize(blocks);
            return blocks;
        }

        /// <summary>
        /// 计算 9x8 差分哈希特征。
        /// 功能描述：比较相邻像素亮度，左亮右暗记 +1，否则 -1。
        /// </summary>
        /// <param name="canvas">9x8 画布。</param>
        /// <returns>64 维特征（±1，已归一化）。</returns>
        private static float[] ComputeHashFeature(Bitmap canvas)
        {
            var pixels = ReadPixels(canvas);
            var hash = new float[64];
            var index = 0;

            for (var y = 0; y < 8; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var left = (y * 9 + x) * 3;
                    var right = (y * 9 + x + 1) * 3;
                    var leftLum = 0.114 * pixels[left] + 0.587 * pixels[left + 1] + 0.299 * pixels[left + 2];
                    var rightLum = 0.114 * pixels[right] + 0.587 * pixels[right + 1] + 0.299 * pixels[right + 2];
                    hash[index++] = leftLum > rightLum ? 1f : -1f;
                }
            }

            Normalize(hash);
            return hash;
        }

        /// <summary>
        /// 计算 4x4x4 RGB 颜色直方图特征。
        /// 功能描述：每个通道量化成 4 级，统计频率后开平方（Hellinger），再归一化。
        /// </summary>
        /// <param name="canvas">32x32 画布。</param>
        /// <returns>64 维特征。</returns>
        private static float[] ComputeColorFeature(Bitmap canvas)
        {
            var pixels = ReadPixels(canvas);
            var histogram = new float[64];
            var total = CanvasSize * CanvasSize;

            for (var i = 0; i < total; i++)
            {
                var idx = i * 3;
                var r = pixels[idx + 2] / 64;
                var g = pixels[idx + 1] / 64;
                var b = pixels[idx] / 64;
                histogram[r * 16 + g * 4 + b] += 1f;
            }

            for (var i = 0; i < 64; i++)
            {
                histogram[i] = MathF.Sqrt(histogram[i] / total);
            }

            Normalize(histogram);
            return histogram;
        }

        /// <summary>
        /// 向量 L2 归一化。
        /// 功能描述：原地把向量缩放为单位长度；零向量保持不变。
        /// </summary>
        /// <param name="vector">待归一化向量。</param>
        private static void Normalize(float[] vector)
        {
            double sum = 0;
            for (var i = 0; i < vector.Length; i++)
            {
                sum += (double)vector[i] * vector[i];
            }

            var norm = Math.Sqrt(sum);
            if (norm < 1e-12)
            {
                return;
            }

            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] = (float)(vector[i] / norm);
            }
        }
    }
}
