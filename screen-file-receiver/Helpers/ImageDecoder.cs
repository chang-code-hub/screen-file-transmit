using OpenCvSharp;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using Witteborn.ReedSolomon;
using ZXing;
using ZXing.Common;
using ZXing.Datamatrix;
using Point = OpenCvSharp.Point;
using Rect = OpenCvSharp.Rect;
using Size = OpenCvSharp.Size;

namespace screen_file_transmit
{
    public static class ImageDecoder
    {
        private static readonly string rcString = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        private static readonly Encoding Iso88591 = Encoding.GetEncoding("ISO-8859-1");

        // ===== 自适应放大尝试排序 =====
        // 每个「放大变体」用固定名字标识（持久化时存名字而非下标，避免顺序变化导致错配）。
        // 尝试顺序按历史成功率动态排序：成功率高的排前面，退出时保存到配置，下次启动继承。
        public sealed class UpscaleVariant
        {
            public string Name { get; }
            public InterpolationFlags Interp { get; }
            public double Scale { get; }

            public UpscaleVariant(string name, InterpolationFlags interp, double scale)
            {
                Name = name;
                Interp = interp;
                Scale = scale;
            }
        }

        // 所有放大变体（含默认顺序）。顺序在运行期会被成功频率重排。
        // 默认顺序按「更可能命中」优先：先不放大或轻放大（保持原始模块尺寸、不引入插值模糊），
        // 再逐级放大；每档内优先 nearest（不引入插值假边），其次 cubic，最后 lanczos。
        private static readonly List<UpscaleVariant> AllVariants = new List<UpscaleVariant>
        {
            new UpscaleVariant("cubic_1x",     InterpolationFlags.Cubic,    1),
            new UpscaleVariant("nearest_2x",   InterpolationFlags.Nearest,  2),
            new UpscaleVariant("cubic_2x",     InterpolationFlags.Cubic,    2),
            new UpscaleVariant("lanczos4_2x",  InterpolationFlags.Lanczos4, 2),
            new UpscaleVariant("nearest_3x",   InterpolationFlags.Nearest,  3),
            new UpscaleVariant("cubic_3x",     InterpolationFlags.Cubic,    3),
        };

        private const int StrategiesPerVariant = 8;

        /// <summary>
        /// 解码并行度：CPU 核心数 - 2，至少 1。
        /// 每个二维码独立解码，可安全并行；留 2 个核心给 UI 与系统。
        /// </summary>
        public static readonly int DecodeParallelism = Math.Max(1, Environment.ProcessorCount - 2);

        // 成功/尝试计数（按「固定 attempt 编号」），线程安全：截图工具与转换流程可能并发解码。
        // attempt 编号 = 变体初始索引 × StrategiesPerVariant + 策略号，共 24 个，固定不变。
        private static readonly object StatLock = new object();
        private static readonly Dictionary<int, long> SuccessCount = new Dictionary<int, long>();
        private static readonly Dictionary<int, long> AttemptCount = new Dictionary<int, long>();

        // 当前尝试顺序（算法名 = 变体名），按各变体下 4 个策略的汇总成功率降序。
        private static List<string> _variantOrder = AllVariants.Select(v => v.Name).ToList();

        /// <summary>当前放大变体的尝试顺序（算法名列表）。</summary>
        public static IReadOnlyList<string> VariantOrder
        {
            get { lock (StatLock) return _variantOrder.ToList(); }
        }

        /// <summary>
        /// 临时屏蔽所有「放大」（Resize）步骤：轮廓检测与单码解码都跳过放大，
        /// 只保留灰度+4 种预处理策略。仅由截图工具在特定重试场景切换，
        /// 非线程安全，切换前后须确保没有其他解码流程在跑。
        /// </summary>
        public static volatile bool DisableUpscale = false;

        /// <summary>
        /// 由「初始变体索引 + 策略号」算固定 attempt 编号。
        /// 用 AllVariants 的初始定义位置，不受运行期排序变化影响。
        /// </summary>
        private static int AttemptNo(UpscaleVariant variant, int strategy)
        {
            int idx = AllVariants.IndexOf(variant);
            return idx * StrategiesPerVariant + strategy;
        }

        /// <summary>
        /// 记录某个具体 attempt 的解码结果，用于统计成功频率。
        /// </summary>
        private static void RecordAttempt(int attemptNo, bool success)
        {
            lock (StatLock)
            {
                if (!AttemptCount.ContainsKey(attemptNo)) AttemptCount[attemptNo] = 0;
                if (!SuccessCount.ContainsKey(attemptNo)) SuccessCount[attemptNo] = 0;
                AttemptCount[attemptNo]++;
                if (success) SuccessCount[attemptNo]++;
            }
        }

        /// <summary>
        /// 汇总某变体下 4 个策略 attempt 的成功/尝试总数。
        /// </summary>
        private static void GetVariantTotals(UpscaleVariant variant, out long suc, out long att)
        {
            suc = 0;
            att = 0;
            for (int st = 0; st < StrategiesPerVariant; st++)
            {
                int no = AttemptNo(variant, st);
                if (AttemptCount.TryGetValue(no, out var a)) att += a;
                if (SuccessCount.TryGetValue(no, out var s)) suc += s;
            }
        }

        /// <summary>
        /// 按成功率重新排序变体(算法名)尝试顺序。
        /// 变体排序分 = 该变体下 4 个策略 attempt 的汇总成功率（Σsuc/Σatt）；
        /// 样本不足（Σatt < 2）的排后，避免噪声误导；同分保持默认相对顺序。
        /// </summary>
        private static void ReorderBySuccessRate()
        {
            lock (StatLock)
            {
                _variantOrder = AllVariants
                    .OrderByDescending(v =>
                    {
                        GetVariantTotals(v, out long suc, out long att);
                        if (att < 2) return -1.0; // 样本不足，排后
                        return (double)suc / att;
                    })
                    .ThenBy(v => AllVariants.IndexOf(v)) // 成功率相同时保持默认相对顺序
                    .Select(v => v.Name)
                    .ToList();
            }
        }

        /// <summary>
        /// 导出为配置：Order = 算法名逗号串；stat_attempt_{N} = 每个 attempt 的 suc/att。
        /// </summary>
        public static Dictionary<string, string> ExportStats()
        {
            ReorderBySuccessRate();
            lock (StatLock)
            {
                var d = new Dictionary<string, string>();
                d["Order"] = string.Join(",", _variantOrder);
                int total = AllVariants.Count * StrategiesPerVariant;
                for (int no = 0; no < total; no++)
                {
                    long a = AttemptCount.TryGetValue(no, out var ac) ? ac : 0;
                    long suc = SuccessCount.TryGetValue(no, out var sc) ? sc : 0;
                    d["stat_attempt_" + no] = suc + "/" + a;
                }
                return d;
            }
        }

        /// <summary>
        /// 从配置导入。order 为算法名逗号串；stats 含 stat_attempt_{N}=suc/att 条目。
        /// 兼容旧格式（stat_变体名）时忽略，不参与 attempt 计数。
        /// </summary>
        public static void ImportStats(string order, IEnumerable<KeyValuePair<string, string>> stats)
        {
            lock (StatLock)
            {
                if (!string.IsNullOrWhiteSpace(order))
                {
                    var names = order.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim()).ToList();
                    // 只保留真实存在的算法名，并补上缺失的（放后面）
                    var valid = names.Where(n => AllVariants.Any(v => v.Name == n)).ToList();
                    foreach (var v in AllVariants)
                        if (!valid.Contains(v.Name)) valid.Add(v.Name);
                    if (valid.Count > 0) _variantOrder = valid;
                }

                if (stats != null)
                {
                    foreach (var kv in stats)
                    {
                        // 期望键名 stat_attempt_{N}
                        if (!kv.Key.StartsWith("stat_attempt_")) continue;
                        if (!int.TryParse(kv.Key.Substring("stat_attempt_".Length), out int no)) continue;
                        if (no < 0 || no >= AllVariants.Count * StrategiesPerVariant) continue;

                        var parts = (kv.Value ?? "").Split('/');
                        if (parts.Length == 2 &&
                            long.TryParse(parts[0], out long suc) &&
                            long.TryParse(parts[1], out long att))
                        {
                            SuccessCount[no] = suc;
                            AttemptCount[no] = att;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 从图片读取文件
        /// </summary>
        /// <param name="fileName">图片文件路径</param>
        /// <param name="fileStream">输出流</param>
        /// <param name="outputFileName">解析出的原始文件名（如果存在）</param>
        /// <returns>是否成功</returns>
        public static bool ReadToFile(string fileName, Stream fileStream, bool debug,
            Action<int, int> progress = null)
        {
            // 统一用 Bitmap 加载（与截图工具、转换探针 ProbeUnderfull 同源），
            // 避免 Cv2.ImRead 与 System.Drawing 解码路径在个别图上产生像素差异导致解码结果不一致。
            ImageDecoder.DecodeResult decodeResult;
            using (var bmp = new Bitmap(fileName))
                decodeResult = DecodeImageWithMetadata(bmp, debug, progress);
            var meta = decodeResult.Metadata;
            var dataBlocks = decodeResult.DataBlocks;

            // 默认路径解码出问题（元数据不可读、没有解出任何 block、或未通过完整性校验）时，
            // 临时屏蔽放大算法，用降级路径对同一张图重试一次，覆盖「放大反而干扰识别」的情况。
            // 仅在打开文件这一条路径触发，截图工具的自动翻页降级由 ScreenshotToolWindow 自己管理，
            // 两者互不影响（各自用完即恢复 DisableUpscale=false）。
            if (meta?.Metadata == null || meta.Metadata.Length < 4
                || dataBlocks == null || dataBlocks.Count == 0
                || !VerifyDecodeResult(decodeResult, meta))
            {
                DisableUpscale = true;
                try
                {
                    ImageDecoder.DecodeResult retryResult;
                    using (var bmp = new Bitmap(fileName))
                        retryResult = DecodeImageWithMetadata(bmp, debug, progress);
                    var retryMeta = retryResult.Metadata;
                    var retryBlocks = retryResult.DataBlocks;

                    if (retryMeta?.Metadata != null && retryMeta.Metadata.Length >= 4
                        && retryBlocks != null && retryBlocks.Count > 0
                        && VerifyDecodeResult(retryResult, retryMeta))
                    {
                        decodeResult = retryResult;
                        meta = retryMeta;
                        dataBlocks = retryBlocks;
                    }
                }
                catch (Exception)
                {
                    // 降级重试本身异常：保留默认路径的结果/异常，走原来的报错逻辑
                }
                finally
                {
                    DisableUpscale = false;
                }
            }

            if (meta?.Metadata == null || meta.Metadata.Length < 4)
            {
                throw new Exception(string.Format(Properties.Resources.ResourceManager.GetString("Error_MetaNotFound"),
                    fileName));
            }

            if (dataBlocks == null || dataBlocks.Count == 0)
            {
                throw new Exception(string.Format(Properties.Resources.ResourceManager.GetString("Error_NoDataBlocks"),
                    fileName));
            }

            // 非末页但解码结果标记为「未满」：说明这一帧没有解出全部单元格
            // （可能是截图时机问题，也可能是个别 cell 解码失败），按错误处理，
            // 让上层把这一行状态标为错误，而不是当作正常满页继续转换。
            if (decodeResult != null && decodeResult.IsUnderfull)
            {
                throw new Exception(Properties.Resources.ResourceManager.GetString("Error_Underfull"));
            }

            // 用「单元格数」而不是 DecodedQrCodeCount 做完整性判断：
            // 彩色模式下 DecodedQrCodeCount 是单元格数×色层数，两者不是同一个量纲。
            // 注意末尾页可能不满一页——发送端在流读完后即停止填充单元格，
            // 所以不能用 MaxRows*MaxCols 当期望值；期望值应为实际存在的单元格数。
            // 这里只在完全没有解出单元格时才报错，真正的完整性由每 cell 的 CRC32 兜底。
            var distinctBlocks = dataBlocks
                .GroupBy(c => (c.row, c.col))
                .Select(g => g.First())
                .OrderBy(c => c.row).ThenBy(c => c.col)
                .ToList();

            if (distinctBlocks.Count == 0)
            {
                throw new Exception(string.Format(
                    Properties.Resources.ResourceManager.GetString("Error_BlockIncomplete"), 1, 0));
            }

            long offset = fileStream.Position;

            // 按网格顺序排列：cell (row,col) 的文件顺序就是 row*MaxCols+col
            var final = distinctBlocks;

            // 发送端按 cell 顺序流式填充文件，每个 cell 的封装为：
            //   坐标前缀(2) + 长度前缀(2, 大端, 该 cell 的 payloadLength) + payload + CRC32(4)
            // payload 是文件里属于该 cell 的那一段，末尾 cell 可能不满；
            // CRC32 只覆盖该 cell 自己的 payload。
            // 因此校验/剥离的单位是「每个 cell」，长度前缀只决定写多少字节，与二维码内部容量无关。
            // cell (row,col) 的顺序即文件顺序：row = col / MaxCols，col = col % MaxCols。
            fileStream.Position = offset;
            foreach (var block in final)
            {
                var bytes = block.data;
                if (bytes.Length < 2)
                {
                    fileStream.Write(bytes, 0, bytes.Length);
                    continue;
                }

                // 前 2 字节为长度前缀（大端序），表示本 cell 的 payload 长度（不含 CRC32）
                int payloadLength = (bytes[0] << 8) | bytes[1];
                int availableLength = bytes.Length - 2 - 4; // 减去 CRC32
                if (payloadLength < 0 || availableLength < 0)
                {
                    throw new Exception(string.Format(
                        Properties.Resources.ResourceManager.GetString("Error_Crc32Failed"), block.row, block.col));
                }
                if (payloadLength > availableLength)
                    payloadLength = availableLength;

                if (payloadLength == 0)
                    continue;

                var data = new byte[payloadLength];
                Array.Copy(bytes, 2, data, 0, payloadLength);
                var crcBytes = new byte[4];
                Array.Copy(bytes, 2 + payloadLength, crcBytes, 0, 4);
                var computedCrc = Crc32.ComputeHash(data);
                if (!crcBytes.SequenceEqual(computedCrc))
                {
                    throw new Exception(string.Format(
                        Properties.Resources.ResourceManager.GetString("Error_Crc32Failed"), block.row, block.col));
                }

                fileStream.Write(data, 0, data.Length);
            }

            return true;
        }

        private const double SideStripMinRatio = 1.0 / 10.0;
        private const double SideStripWideRatio = 1.0 / 6.0;

        /// <summary>
        /// 截取图像左侧或右侧 1/10 区域，水平拉宽 3 倍（供外部诊断工具 ProbeBarcodeSide 使用）。
        /// </summary>
        public static Mat StretchSideRegion(Mat image, bool takeLeft)
        {
            if (image == null || image.Empty())
                return null;

            int cropWidth = Math.Max(1, image.Width / 10);
            Rect cropRect = takeLeft
                ? new Rect(0, 0, cropWidth, image.Height)
                : new Rect(image.Width - cropWidth, 0, cropWidth, image.Height);

            using (Mat cropped = new Mat(image, cropRect))
            {
                Mat stretched = new Mat();
                Cv2.Resize(cropped, stretched, new Size(cropWidth * 3, image.Height), 0, 0, InterpolationFlags.Linear);
                return stretched;
            }
        }

        public static List<string> DetectBarcodes(string imageFile, bool isLeft = true, bool debug = false)
        {
            using (Mat rawImg = Cv2.ImRead(imageFile))
            {
                if (rawImg.Empty())
                {
                    if (debug) Console.WriteLine("  Failed to load image.");
                    return new List<string>();
                }

                return DetectBarcodes(rawImg, isLeft, debug);
            }
        }

        /// <summary>
        /// 条码检测结果：原图坐标系下的外接矩形 + 解码文本。
        /// </summary>
        public struct BarcodeHit
        {
            public Rect Rect;
            public string Text;
        }

        public static List<string> DetectBarcodes(Mat rawImg, bool isLeft = true, bool debug = false)
        {
            int minExpected = isLeft ? 1 : 2;
            var hits = DetectBarcodesCore(rawImg, isLeft, minExpected, requireDollarPrefix: isLeft, debug: debug);
            var results = new List<string>(hits.Count);
            foreach (var h in hits)
            {
                if (!string.IsNullOrEmpty(h.Text))
                {
                    results.Add(h.Text);
                    if (debug) Console.WriteLine($"    DECODED: {h.Text}");
                }
            }
            return results;
        }

        /// <summary>
        /// 检测一侧的竖排 Code128 条码，返回原文本和原图坐标系下的外接矩形。
        /// </summary>
        public static List<BarcodeHit> DetectBarcodesWithRects(Mat rawImg, bool isLeft = true, bool debug = false)
        {
            int minExpected = isLeft ? 1 : 2;
            return DetectBarcodesCore(rawImg, isLeft, minExpected, requireDollarPrefix: isLeft, debug: debug);
        }

        private static bool HasSatisfiedBarcodes(List<BarcodeHit> hits, bool requireDollarPrefix, int minExpectedCodes)
        {
            if (hits.Count < minExpectedCodes)
                return false;

            if (requireDollarPrefix)
                return hits.Any(h => !string.IsNullOrEmpty(h.Text) && h.Text.StartsWith("$"));

            return hits.Any(h => !string.IsNullOrEmpty(h.Text) && h.Text.StartsWith("#"))
                && hits.Count(h => !string.IsNullOrEmpty(h.Text)) >= 2;
        }

        private static List<BarcodeHit> DetectBarcodesCore(
            Mat rawImg,
            bool isLeft,
            int minExpectedCodes,
            bool requireDollarPrefix,
            bool debug)
        {
            var hits = new List<BarcodeHit>();
            if (rawImg == null || rawImg.Empty())
                return hits;

            // 先用默认 1/10 边带快速扫描，未找齐时自动扩展到 1/6 边带重试
            double[] ratios = { SideStripMinRatio, SideStripWideRatio };
            foreach (double ratio in ratios)
            {
                DetectBarcodesInStrip(rawImg, isLeft, ratio, minExpectedCodes, requireDollarPrefix, debug, hits);
                if (HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                    break;
            }

            return hits;
        }

        private static void DetectBarcodesInStrip(
            Mat rawImg,
            bool isLeft,
            double stripRatio,
            int minExpectedCodes,
            bool requireDollarPrefix,
            bool debug,
            List<BarcodeHit> hits)
        {
            int cropWidth = Math.Min(rawImg.Width, Math.Max(80, (int)Math.Ceiling(rawImg.Width * stripRatio)));
            int cropOffsetX = isLeft ? 0 : (rawImg.Width - cropWidth);
            var seenTexts = new HashSet<string>(hits.Where(h => !string.IsNullOrEmpty(h.Text)).Select(h => h.Text), StringComparer.Ordinal);

            using (Mat rotGray = ExtractSideGrayRotated(rawImg, cropOffsetX, cropWidth))
            {
                if (rotGray == null || rotGray.Empty())
                    return;

                byte[] grayBytes = MatToGrayBytes(rotGray);
                var fastReader = CreateCode128Reader(tryHarder: false);

                // Tier 1：直接在旋转灰度图上做 Gray8 DecodeMultiple（跳过 OpenCV 形态学和 GDI+ 转图开销）
                AddDecodedResults(
                    DecodeCode128Multi(grayBytes, rotGray.Width, rotGray.Height, fastReader),
                    rotGray, cropOffsetX, rawImg.Width, rawImg.Height, seenTexts, hits);

                if (HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                    return;

                // Tier 2：开启 TryHarder 覆盖更密集扫描线（防条码较窄时 15 行步长漏扫）
                var hardReader = CreateCode128Reader(tryHarder: true);
                AddDecodedResults(
                    DecodeCode128Multi(grayBytes, rotGray.Width, rotGray.Height, hardReader),
                    rotGray, cropOffsetX, rawImg.Width, rawImg.Height, seenTexts, hits);

                if (HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                    return;

                // Tier 2.5：先二值化再解码。横向水印线/表格线会拉低 ZXing 全局直方图的黑白点估计，
                // 导致扫描线误判；Otsu / Adaptive 把黑条(0~40)与白空(>150)干净切开后即可直接命中。
                using (Mat bin = new Mat())
                {
                    Cv2.Threshold(rotGray, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    byte[] binBytes = MatToGrayBytes(bin);
                    AddDecodedResults(
                        DecodeCode128Multi(binBytes, bin.Width, bin.Height, hardReader),
                        rotGray, cropOffsetX, rawImg.Width, rawImg.Height, seenTexts, hits);
                }

                if (HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                    return;

                using (Mat adap = new Mat())
                {
                    Cv2.AdaptiveThreshold(rotGray, adap, 255, AdaptiveThresholdTypes.GaussianC,
                        ThresholdTypes.Binary, 31, 10);
                    byte[] adapBytes = MatToGrayBytes(adap);
                    AddDecodedResults(
                        DecodeCode128Multi(adapBytes, adap.Width, adap.Height, hardReader),
                        rotGray, cropOffsetX, rawImg.Width, rawImg.Height, seenTexts, hits);
                }

                if (HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                    return;

                // Tier 3：基于方向梯度定位条码候选带，做行投影降噪、2x 横向放大、二值化与微倾角重试
                var bands = LocateBarcodeBands(rotGray, debug);
                foreach (var band in bands)
                {
                    var text = DecodeBandWithEnhancements(rotGray, band, hardReader);
                    if (!string.IsNullOrEmpty(text) && seenTexts.Add(text))
                    {
                        hits.Add(new BarcodeHit
                        {
                            Rect = MapRotatedRectToOriginal(band, cropOffsetX, rotGray.Height, rawImg.Width, rawImg.Height),
                            Text = text
                        });
                        if (HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                            return;
                    }
                }

                // Tier 4：整条边带横向 2x 放大或轻微倾斜矫正（兜底低分辨率/轻微歪斜截图）
                foreach (double angle in new[] { 0.0, -2.0, 2.0, -4.0, 4.0 })
                {
                    using (Mat candidate = PrepareScaledOrRotatedStrip(rotGray, angle))
                    {
                        byte[] scaledBytes = MatToGrayBytes(candidate);
                        var results = DecodeCode128Multi(scaledBytes, candidate.Width, candidate.Height, hardReader);
                        if (results == null) results = new Result[0];

                        // 再试一次 Otsu 二值化（水印线/低对比度场景）
                        if (!HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                        {
                            using (Mat candBin = new Mat())
                            {
                                Cv2.Threshold(candidate, candBin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                                byte[] candBinBytes = MatToGrayBytes(candBin);
                                var binResults = DecodeCode128Multi(candBinBytes, candBin.Width, candBin.Height, hardReader);
                                if (binResults != null && binResults.Length > 0)
                                    results = results.Concat(binResults).ToArray();
                            }
                        }

                        foreach (var r in results)
                        {
                            if (string.IsNullOrEmpty(r?.Text) || !seenTexts.Add(r.Text))
                                continue;

                            var approxRect = EstimateRotatedRectFromResult(r, candidate.Width, candidate.Height);
                            int yPad = Math.Abs(angle) > 0.01 ? Math.Max(16, (int)Math.Ceiling(rotGray.Width * 0.05)) : 0;
                            int unscaledY = Math.Max(0, approxRect.Y - yPad);
                            var unscaledRect = new Rect(
                                Math.Max(0, approxRect.X / 2),
                                unscaledY,
                                Math.Max(1, Math.Min(rotGray.Width - approxRect.X / 2, approxRect.Width / 2)),
                                Math.Max(1, Math.Min(rotGray.Height - unscaledY, approxRect.Height)));

                            hits.Add(new BarcodeHit
                            {
                                Rect = MapRotatedRectToOriginal(unscaledRect, cropOffsetX, rotGray.Height, rawImg.Width, rawImg.Height),
                                Text = r.Text
                            });
                        }

                        if (HasSatisfiedBarcodes(hits, requireDollarPrefix, minExpectedCodes))
                            return;
                    }
                }
            }
        }

        private static Mat ExtractSideGrayRotated(Mat rawImg, int cropOffsetX, int cropWidth)
        {
            var cropRect = new Rect(cropOffsetX, 0, cropWidth, rawImg.Height);
            using (Mat cropped = new Mat(rawImg, cropRect))
            using (Mat gray = new Mat())
            {
                if (cropped.Channels() == 1)
                {
                    Mat rot = new Mat();
                    Cv2.Rotate(cropped, rot, RotateFlags.Rotate90Counterclockwise);
                    return rot;
                }

                var code = cropped.Channels() == 4
                    ? ColorConversionCodes.BGRA2GRAY
                    : ColorConversionCodes.BGR2GRAY;
                Cv2.CvtColor(cropped, gray, code);

                Mat rotated = new Mat();
                Cv2.Rotate(gray, rotated, RotateFlags.Rotate90Counterclockwise);
                return rotated;
            }
        }

        private static byte[] MatToGrayBytes(Mat gray)
        {
            int width = gray.Width;
            int height = gray.Height;
            byte[] buffer = new byte[width * height];

            if (gray.IsContinuous())
            {
                System.Runtime.InteropServices.Marshal.Copy(gray.Data, buffer, 0, buffer.Length);
                return buffer;
            }

            long step = gray.Step();
            for (int y = 0; y < height; y++)
            {
                IntPtr rowPtr = IntPtr.Add(gray.Data, (int)(y * step));
                System.Runtime.InteropServices.Marshal.Copy(rowPtr, buffer, y * width, width);
            }
            return buffer;
        }

        private static BarcodeReader CreateCode128Reader(bool tryHarder)
        {
            var reader = new BarcodeReader();
            reader.Options.TryHarder = tryHarder;
            reader.Options.PossibleFormats = new[] { BarcodeFormat.CODE_128 };
            return reader;
        }

        private static Result[] DecodeCode128Multi(byte[] grayBytes, int width, int height, BarcodeReader reader)
        {
            if (grayBytes == null || width <= 0 || height <= 0)
                return null;

            var luminance = new RGBLuminanceSource(grayBytes, width, height, RGBLuminanceSource.BitmapFormat.Gray8);
            return reader.DecodeMultiple(luminance);
        }

        private static void AddDecodedResults(
            Result[] results,
            Mat rotGray,
            int cropOffsetX,
            int origW,
            int origH,
            HashSet<string> seenTexts,
            List<BarcodeHit> hits)
        {
            if (results == null || results.Length == 0)
                return;

            foreach (var r in results)
            {
                if (string.IsNullOrEmpty(r?.Text) || !seenTexts.Add(r.Text))
                    continue;

                Rect rotRect = EstimateRotatedRectFromResult(r, rotGray.Width, rotGray.Height, rotGray);
                hits.Add(new BarcodeHit
                {
                    Rect = MapRotatedRectToOriginal(rotRect, cropOffsetX, rotGray.Height, origW, origH),
                    Text = r.Text
                });
            }
        }

        private static Rect EstimateRotatedRectFromResult(Result result, int rotW, int rotH, Mat rotGray = null)
        {
            if (result.ResultPoints == null || result.ResultPoints.Length == 0)
                return new Rect(0, 0, rotW, rotH);

            float minX = float.MaxValue, maxX = float.MinValue;
            float sumY = 0;
            int count = 0;
            foreach (var pt in result.ResultPoints)
            {
                if (pt == null) continue;
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                sumY += pt.Y;
                count++;
            }

            if (count == 0)
                return new Rect(0, 0, rotW, rotH);

            int x1 = Math.Max(0, (int)Math.Floor(minX));
            int x2 = Math.Min(rotW - 1, (int)Math.Ceiling(maxX));
            int yCenter = Math.Max(0, Math.Min(rotH - 1, (int)Math.Round(sumY / count)));
            int yTop = Math.Max(0, yCenter - 12);
            int yBottom = Math.Min(rotH - 1, yCenter + 12);

            if (rotGray != null && !rotGray.Empty() && x2 > x1)
            {
                // 沿 ResultPoints 扫到的基线上下探测黑条边界，精确定位条码宽度
                int samples = 7;
                int stepX = Math.Max(1, (x2 - x1) / (samples + 1));
                yTop = FindBarEdgeY(rotGray, x1, x2, stepX, yCenter, -1);
                yBottom = FindBarEdgeY(rotGray, x1, x2, stepX, yCenter, 1);
            }

            return new Rect(x1, yTop, Math.Max(1, x2 - x1 + 1), Math.Max(1, yBottom - yTop + 1));
        }

        private static int FindBarEdgeY(Mat rotGray, int x1, int x2, int stepX, int yStart, int dir)
        {
            int limit = dir < 0 ? 0 : rotGray.Height - 1;
            int lastDarkY = yStart;
            int whiteRun = 0;

            for (int y = yStart; dir < 0 ? y >= limit : y <= limit; y += dir)
            {
                bool hasInk = false;
                for (int x = x1 + stepX; x < x2; x += stepX)
                {
                    if (rotGray.At<byte>(y, x) < 180)
                    {
                        hasInk = true;
                        break;
                    }
                }

                if (hasInk)
                {
                    lastDarkY = y;
                    whiteRun = 0;
                }
                else
                {
                    whiteRun++;
                    if (whiteRun >= 3)
                        break;
                }
            }

            return lastDarkY;
        }

        private static string DecodeBandWithEnhancements(Mat rotGray, Rect band, BarcodeReader hardReader)
        {
            int padX = Math.Max(24, band.Width / 10);
            int padY = 6;
            int px = Math.Max(0, band.X - padX);
            int py = Math.Max(0, band.Y - padY);
            int pw = Math.Min(rotGray.Width - px, band.Width + 2 * padX);
            int ph = Math.Min(rotGray.Height - py, band.Height + 2 * padY);
            if (pw <= 10 || ph <= 3)
                return null;

            string dr;
            using (Mat roi = new Mat(rotGray, new Rect(px, py, pw, ph)))
            {
                // A: 裁剪后的紧致 ROI 直接 TryHarder（扫描线更密集）
                dr = DecodeSingle(roi, hardReader);
                if (dr != null) return dr;

                // B: 沿条码高度方向逐列取中值投影，彻底消除横向水印线、划痕与随机噪点
                int coreY = Math.Min(roi.Height - 1, Math.Max(0, (roi.Height - band.Height) / 2 + 1));
                int coreH = Math.Max(1, Math.Min(roi.Height - coreY, band.Height - 2));
                dr = DecodeByRowMedian(roi, coreY, coreH, hardReader);
                if (dr != null) return dr;

                // C: 原 ROI 2x 横向放大 + Otsu 二值化
                using (Mat upRoi = new Mat())
                using (Mat binRoi = new Mat())
                {
                    Cv2.Resize(roi, upRoi, new Size(roi.Width * 2, Math.Max(roi.Height, 32)), 0, 0, InterpolationFlags.Cubic);
                    dr = DecodeSingle(upRoi, hardReader);
                    if (dr != null) return dr;

                    Cv2.Threshold(upRoi, binRoi, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    dr = DecodeSingle(binRoi, hardReader);
                    if (dr != null) return dr;
                }
            }

            // D: 对定位出的条码带做微倾角矫正 + 紧致行中值投影（应对拍照/截图轻微歪斜）
            // 旋转时按条码宽度预留足够上下白边，避免两端被裁切
            int deskewPadY = Math.Max(6, (int)Math.Ceiling(band.Width * 0.06));
            int dpx = Math.Max(0, band.X - padX);
            int dpy = Math.Max(0, band.Y - deskewPadY);
            int dpw = Math.Min(rotGray.Width - dpx, band.Width + 2 * padX);
            int dph = Math.Min(rotGray.Height - dpy, band.Height + 2 * deskewPadY);
            if (dpw > 10 && dph > 3)
            {
                using (Mat deskewRoi = new Mat(rotGray, new Rect(dpx, dpy, dpw, dph)))
                {
                    foreach (double angle in new[] { 2.0, -2.0, 4.0, -4.0 })
                    {
                        using (Mat deskewed = RotateMat(deskewRoi, angle))
                        {
                            dr = DecodeSingle(deskewed, hardReader);
                            if (dr != null) return dr;

                            FindTightRows(deskewed, out int tightY, out int tightH);
                            dr = DecodeByRowMedian(deskewed, tightY, tightH, hardReader);
                            if (dr != null) return dr;
                        }
                    }
                }
            }

            return null;
        }

        private static void FindTightRows(Mat img, out int startY, out int height)
        {
            startY = 0;
            height = img.Height;
            if (img == null || img.Empty() || img.Height <= 4)
                return;

            using (Mat gx = new Mat())
            {
                Cv2.Sobel(img, gx, MatType.CV_16S, 1, 0, ksize: 1);
                Cv2.ConvertScaleAbs(gx, gx);
                byte[] buf = MatToGrayBytes(gx);
                int w = gx.Width;
                int h = gx.Height;
                double[] rowE = new double[h];
                double maxE = 0;
                for (int y = 0; y < h; y++)
                {
                    long sum = 0;
                    int off = y * w;
                    for (int x = 0; x < w; x++) sum += buf[off + x];
                    rowE[y] = sum / (double)w;
                    if (rowE[y] > maxE) maxE = rowE[y];
                }

                if (maxE < 10.0)
                    return;

                double thr = Math.Max(10.0, maxE * 0.45);
                int bestStart = 0, bestLen = 0;
                int curStart = -1;
                for (int y = 0; y < h; y++)
                {
                    if (rowE[y] >= thr)
                    {
                        if (curStart < 0) curStart = y;
                    }
                    else if (curStart >= 0)
                    {
                        int len = y - curStart;
                        if (len > bestLen) { bestLen = len; bestStart = curStart; }
                        curStart = -1;
                    }
                }
                if (curStart >= 0)
                {
                    int len = h - curStart;
                    if (len > bestLen) { bestLen = len; bestStart = curStart; }
                }

                if (bestLen >= 6)
                {
                    startY = bestStart;
                    height = bestLen;
                }
            }
        }

        private static string DecodeByRowMedian(Mat roi, int startY, int coreH, BarcodeReader hardReader)
        {
            if (roi == null || roi.Empty() || roi.Width <= 4 || roi.Height <= 2)
                return null;

            startY = Math.Max(0, Math.Min(roi.Height - 1, startY));
            coreH = Math.Max(1, Math.Min(roi.Height - startY, coreH));

            int w = roi.Width;
            byte[] src = MatToGrayBytes(roi);
            byte[] row = new byte[w];
            int[] hist = new int[256];
            int half = coreH / 2;

            for (int x = 0; x < w; x++)
            {
                Array.Clear(hist, 0, 256);
                for (int y = startY; y < startY + coreH; y++)
                    hist[src[y * w + x]]++;

                int acc = 0;
                byte med = 0;
                for (int v = 0; v < 256; v++)
                {
                    acc += hist[v];
                    if (acc > half)
                    {
                        med = (byte)v;
                        break;
                    }
                }
                row[x] = med;
            }

            using (Mat rowMat = new Mat(1, w, MatType.CV_8UC1))
            using (Mat tiled = new Mat())
            {
                System.Runtime.InteropServices.Marshal.Copy(row, 0, rowMat.Data, w);
                Cv2.Repeat(rowMat, 24, 1, tiled);

                var dr = DecodeSingle(tiled, hardReader);
                if (dr != null) return dr;

                using (Mat up = new Mat())
                using (Mat bin = new Mat())
                {
                    Cv2.Resize(tiled, up, new Size(tiled.Width * 2, tiled.Height), 0, 0, InterpolationFlags.Cubic);
                    dr = DecodeSingle(up, hardReader);
                    if (dr != null) return dr;

                    Cv2.Threshold(up, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    dr = DecodeSingle(bin, hardReader);
                    if (dr != null) return dr;
                }
            }

            return null;
        }

        private static Mat RotateMat(Mat src, double angleDegrees)
        {
            Mat dst = new Mat();
            var center = new Point2f(src.Width / 2f, src.Height / 2f);
            using (Mat m = Cv2.GetRotationMatrix2D(center, angleDegrees, 1.0))
            {
                Cv2.WarpAffine(src, dst, m, src.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(255));
            }
            return dst;
        }

        private static string DecodeSingle(Mat gray, BarcodeReader reader)
        {
            byte[] bytes = MatToGrayBytes(gray);
            var luminance = new RGBLuminanceSource(bytes, gray.Width, gray.Height, RGBLuminanceSource.BitmapFormat.Gray8);
            var result = reader.Decode(luminance);
            return result?.Text;
        }

        private static Mat PrepareScaledOrRotatedStrip(Mat rotGray, double angleDegrees)
        {
            Mat working = new Mat();
            if (Math.Abs(angleDegrees) > 0.01)
            {
                // 旋转前在上下补白边，避免倾角下条码两端被裁切（倾角越大摆动越大）
                int pad = Math.Max(16, (int)Math.Ceiling(rotGray.Width * 0.05));
                using (Mat padded = new Mat(rotGray.Rows + 2 * pad, rotGray.Cols, rotGray.Type(), Scalar.All(255)))
                {
                    using (var roi = new Mat(padded, new Rect(0, pad, rotGray.Cols, rotGray.Rows)))
                        rotGray.CopyTo(roi);

                    var center = new Point2f(padded.Width / 2f, padded.Height / 2f);
                    using (Mat m = Cv2.GetRotationMatrix2D(center, angleDegrees, 1.0))
                    {
                        Cv2.WarpAffine(padded, working, m, padded.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(255));
                    }
                }
            }
            else
            {
                rotGray.CopyTo(working);
            }

            Mat scaled = new Mat();
            Cv2.Resize(working, scaled, new Size(working.Width * 2, working.Height), 0, 0, InterpolationFlags.Cubic);
            working.Dispose();
            return scaled;
        }

        /// <summary>
        /// 把旋转后的边带坐标矩形映射回原图坐标系。
        /// Rotate90Counterclockwise 逆映射：origX = cropOffsetX + (rotH - 1 - y2..y1), origY = x1..x2。
        /// </summary>
        private static Rect MapRotatedRectToOriginal(Rect r, int cropOffsetX, int rotH, int origW, int origH)
        {
            int x1 = r.X;
            int y1 = r.Y;
            int x2 = r.Right - 1;
            int y2 = r.Bottom - 1;

            int ix = cropOffsetX + (rotH - 1 - y2);
            int iy = x1;
            int iw = y2 - y1 + 1;
            int ih = x2 - x1 + 1;

            ix = Math.Max(0, Math.Min(origW - 1, ix));
            iy = Math.Max(0, Math.Min(origH - 1, iy));
            iw = Math.Max(1, Math.Min(origW - ix, iw));
            ih = Math.Max(1, Math.Min(origH - iy, ih));

            return new Rect(ix, iy, iw, ih);
        }

        /// <summary>
        /// 图像解码结果
        /// </summary>
        public class DecodeResult
        {
            public List<(int row, int col, byte[] data)> DataBlocks { get; set; } =
                new List<(int row, int col, byte[] data)>();

            public MetadataResult Metadata { get; set; }
            public int DecodedQrCodeCount { get; set; }

            /// <summary>
            /// 尝试解码的 DataMatrix 二维码总数（黑白=单元格数；彩色=单元格数×通道数），
            /// 用于与元数据的 TotalQrCodeCount 比对以判断解码完整性。
            /// </summary>
            public int DecodedQrCodeAttempts { get; set; }

            /// <summary>
            /// 解码出的各 block 长度前缀之和（本页实际承载的文件字节数）。
            /// </summary>
            public long DecodedPayloadBytes { get; set; }

            /// <summary>
            /// 单个 cell 的满载容量（取各 block payloadLength 的最大值）。
            /// </summary>
            public int SingleCellCapacity { get; set; }

            /// <summary>
            /// 是否「非末页不满载」：非末页时解码字节数小于满页容量。
            /// 末页天然不满属正常，不算。仅用于标记，不影响解码成败。
            /// </summary>
            public bool IsUnderfull { get; set; }
        }

        /// <summary>
        /// 元数据读取结果
        /// </summary>
        public class MetadataResult
        {
            public byte[] Metadata { get; set; }
            public string FileName { get; set; }
            public string FileId { get; set; }

            // 解析后的元数据含义
            public int MaxRows { get; set; }

            public int MaxCols { get; set; }
            public bool Colorful { get; set; }
            public bool HasPassword { get; set; }
            public bool HasErrorCorrection { get; set; }
            public int ErrorCorrectionPercent { get; set; }
            public int ColorDepth { get; set; }
            public int CurrentPage { get; set; }
            public int TotalPages { get; set; }
            public int TotalQrCodeCount { get; set; }
        }

        /// <summary>
        /// 从图片解码所有数据块（包含元数据）
        /// </summary>
        public static DecodeResult DecodeImageWithMetadata(string imageFile, bool debug,
            Action<int, int> progress = null)
        {
            using (Mat image = Cv2.ImRead(imageFile))
            {
                if (image.Empty())
                {
                    throw new Exception(string.Format(
                        Properties.Resources.ResourceManager.GetString("Error_LoadImageFailed"), imageFile));
                }

                return DecodeImageWithMetadata(image, debug, progress);
            }
        }

        /// <summary>
        /// 从 Bitmap 解码所有数据块（包含元数据）
        /// </summary>
        public static DecodeResult DecodeImageWithMetadata(Bitmap bitmap, bool debug,
            Action<int, int> progress = null)
        {
            using (Mat image = OpenCvSharp.Extensions.BitmapConverter.ToMat(bitmap))
            {
                return DecodeImageWithMetadata(image, debug, progress);
            }
        }

        private static DecodeResult DecodeImageWithMetadata(Mat image, bool debug,
            Action<int, int> progress = null)
        {
            var result = new DecodeResult();

            result.Metadata = ReadMetadata(image, debug);

            var dataMatrixContours = FindDataMatrixContours(image);

            // 进度汇报用「元数据声明的二维码总数」做分母，而不是轮廓候选数——
            // 否则补救阶段（RetryDecodeWithFailedRects / TryDecodeCellAtGrid）不在 DecodeInParallel 内，
            // 分母会与真实数量脱节，界面上显示的"已解析 x/总数"会错。
            var meta = result.Metadata;
            int expectedQrCount = (meta != null && meta.TotalQrCodeCount > 0)
                ? meta.TotalQrCodeCount
                : dataMatrixContours.Count * (meta?.Colorful == true ? 3 : 1);
            int reportedDone = 0;
            Action<int, int> wrappedProgress = (done, total) =>
            {
                // done 是「本轮并行已处理数」，加上之前补救已解出的数量才是真实进度
                Interlocked.Exchange(ref reportedDone, done);
                progress?.Invoke(reportedDone, expectedQrCount);
            };

            bool isColorful = result.Metadata?.Colorful ?? false;
            if (isColorful)
            {
                result.DataBlocks = DecodeColorfulMode(image, dataMatrixContours, result.Metadata, debug,
                    out int decodedCount, out int attempts, wrappedProgress);
                // decodedCount 为「轮廓阶段」成功解出的层数，不含补救。
                // 补救结果若被并入 results，会与 DecodeColorfulMode 的 decodedCount 脱节，
                // 这里改为：DecodedQrCodeAttempts 保持「尝试总数」（= 轮廓数 × 3 层），
                // DecodedQrCodeCount 用「最终解出的层数」= 最终结果数 × 3（彩色模式下每 cell 3 层）。
                result.DecodedQrCodeAttempts = attempts;
                result.DecodedQrCodeCount = result.DataBlocks.Count * 3;
            }
            else
            {
                result.DataBlocks = DecodeGrayscaleMode(image, dataMatrixContours, result.Metadata, debug,
                    out int attempts, wrappedProgress);
                result.DecodedQrCodeAttempts = attempts;
                result.DecodedQrCodeCount = result.DataBlocks.Count;
            }

            // 解码+补救全部完成后，汇报最终真实进度（覆盖中途可能不准的值）
            progress?.Invoke(result.DecodedQrCodeCount, expectedQrCount);

            if (result.Metadata?.HasErrorCorrection == true && result.DataBlocks != null && result.DataBlocks.Count > 0)
            {
                result.DataBlocks = DecodeWithReedSolomon(result.DataBlocks, result.Metadata);
            }

            ComputeDecodeLength(result);

            return result;
        }

        /// <summary>
        /// 计算解码后 length 自洽信息并标记「非末页不满载」。
        ///
        /// 公式：
        ///   L    = Σ payloadLength_i            各 block 长度前缀之和（本页承载的文件字节数）
        ///   cap  = max(payloadLength_i)         单 cell 满载容量（非末页逐 cell 填满）
        ///   Cmax = MaxRows × MaxCols × cap      本页满载容量
        ///   非末页 (CurrentPage &lt; TotalPages) 且 L &lt; Cmax → IsUnderfull
        ///   末页天然不满属正常，不标记。
        ///
        /// 仅用于标记，不影响解码成败/翻页门禁。
        /// </summary>
        private static void ComputeDecodeLength(DecodeResult result)
        {
            if (result == null || result.DataBlocks == null) return;

            long total = 0;
            int cap = 0;
            foreach (var block in result.DataBlocks)
            {
                var bytes = block.data;
                if (bytes == null || bytes.Length < 6) continue;
                int payloadLength = (bytes[0] << 8) | bytes[1];
                if (payloadLength <= 0 || payloadLength + 4 > bytes.Length - 2) continue;
                total += payloadLength;
                if (payloadLength > cap) cap = payloadLength;
            }

            result.DecodedPayloadBytes = total;
            result.SingleCellCapacity = cap;

            var meta = result.Metadata;
            bool isLastPage = IsLastPage(meta);

            if (!isLastPage && cap > 0 && meta?.MaxRows > 0 && meta.MaxCols > 0)
            {
                long cmax = (long)meta.MaxRows * meta.MaxCols * cap;
                result.IsUnderfull = total < cmax;
            }
            else
            {
                result.IsUnderfull = false;
            }
        }

        /// <summary>
        /// 判断本页是否末页。
        /// 优先用元数据的 totalQrCodeCount（字节7-8 = 发送端实际生成的 cell 数 ×层数）：
        /// 末页发送端流读完即停，cell 数会小于满页 cell 数，是数据层面的事实。
        /// 满页 cell 数 = MaxRows×MaxCols（黑白）或 ×colorDepth×3（彩色，totalQrCodeCount 已含）。
        /// 退回页码声明 CurrentPage &gt;= TotalPages 作兜底。
        /// </summary>
        private static bool IsLastPage(MetadataResult meta)
        {
            if (meta == null) return false;

            // 数据事实优先：totalQrCodeCount 小于满页应有数 → 末页不满
            if (meta.TotalQrCodeCount > 0 && meta.MaxRows > 0 && meta.MaxCols > 0)
            {
                // totalQrCodeCount = count × (colorful?3:1)，count 为实际 cell 数
                int cellsPerLayer = meta.MaxRows * meta.MaxCols;
                int layers = meta.Colorful ? 3 : 1;
                int fullCount = cellsPerLayer * layers;
                if (meta.TotalQrCodeCount < fullCount) return true;
            }

            // 兜底：页码声明
            return meta.TotalPages > 0 && meta.CurrentPage >= meta.TotalPages;
        }

        /// <summary>
        /// 校验单页解码结果是否完整可靠（块数、坐标、CRC32）。
        /// 用于自动翻页：元数据可读不代表数据区解码无误，必须通过本校验才允许翻页。
        /// </summary>
        /// <param name="result">整页解码结果</param>
        /// <param name="qrCodeRatio">DataMatrix 二维码解码成功率阈值（0-1），元数据未给出总数时按块数估算</param>
        /// <returns>true 表示本页数据可安全保存</returns>
        public static bool VerifyDecodeResult(DecodeResult result, double qrCodeRatio = 0.95)
        {
            return VerifyDecodeResult(result, null, qrCodeRatio);
        }

        /// <summary>
        /// 校验单页解码结果是否完整可靠（块数、坐标、CRC32）。
        /// </summary>
        /// <param name="result">整页解码结果</param>
        /// <param name="meta">元数据（为空时使用 result.Metadata）</param>
        /// <param name="qrCodeRatio">DataMatrix 二维码解码成功率阈值（0-1）</param>
        public static bool VerifyDecodeResult(DecodeResult result, MetadataResult meta, double qrCodeRatio = 0.95)
        {
            if (result == null) return false;

            meta = meta ?? result.Metadata;
            var blocks = result.DataBlocks;
            if (blocks == null || blocks.Count == 0) return false;

            if (meta != null && meta.MaxRows > 0 && meta.MaxCols > 0)
            {
                int gridCells = meta.MaxRows * meta.MaxCols;
                // 防「超出网格」的幻影块
                if (blocks.Count > gridCells) return false;

                // 末页发送端只画部分 cell（流读完即停），块数 < 网格总数属正常；
                // 非末页要求单元格齐全，否则长度链条断裂、重组会错位。
                if (!IsLastPage(meta) && blocks.Count < gridCells) return false;
            }

            if (meta != null && meta.TotalQrCodeCount > 0)
            {
                // 元数据记录的是本页应解出的 DataMatrix 二维码总数。
                // DecodedQrCodeCount 仅统计「合并前」成功解出的层数（彩色模式下同一单元格的
                // 多层会合并成一块，但每层各自计数），因此这里以实际尝试解码的二维码数为基准
                // 判断解码成功率，避免把已合并完整的单元格误判为失败。
                int attempts = result.DecodedQrCodeAttempts > 0
                    ? result.DecodedQrCodeAttempts
                    : result.DecodedQrCodeCount;
                if (attempts < meta.TotalQrCodeCount * qrCodeRatio) return false;
            }

            // 严格校验：实际成功解出的 DataMatrix 数量必须等于元数据声明的数量，
            // 少一个都算解码失败（而不是「未满」）——防止个别 cell 解不出导致
            // 字节数被低估、误判为未满而跳过降级/重试路径。
            // TotalQrCodeCount = cell数 × (彩色?3:1)，DecodedQrCodeCount 是合并前的层数，
            // 两者量纲一致，直接比对。
            if (meta != null && meta.TotalQrCodeCount > 0 && result.DecodedQrCodeCount > 0)
            {
                if (result.DecodedQrCodeCount < meta.TotalQrCodeCount) return false;
            }

            var seen = new HashSet<(int row, int col)>();
            foreach (var block in blocks)
            {
                if (!seen.Add((block.row, block.col))) return false; // 坐标重复
                if (block.data == null || block.data.Length < 6) return false;

                // 前 2 字节为长度前缀（大端序），其后为 payload + CRC32(4)
                int payloadLength = (block.data[0] << 8) | block.data[1];
                if (payloadLength <= 0 || payloadLength + 4 > block.data.Length - 2) return false;

                var data = new byte[payloadLength];
                Array.Copy(block.data, 2, data, 0, payloadLength);
                var crcBytes = new byte[4];
                Array.Copy(block.data, 2 + payloadLength, crcBytes, 0, 4);
                if (!crcBytes.SequenceEqual(Crc32.ComputeHash(data))) return false;
            }

            return true;
        }

        private static (int dataShards, int parityShards) GetRsShardCounts(int errorCorrectionPercent)
        {
            switch (errorCorrectionPercent)
            {
                case 5: return (19, 1);
                case 10: return (9, 1);
                case 15: return (17, 3);
                case 20: return (4, 1);
                case 25: return (3, 1);
                case 30: return (7, 3);
                case 35: return (13, 7);
                case 40: return (3, 2);
                case 45: return (11, 9);
                case 50: return (1, 1);
                default: return (0, 0);
            }
        }

        /// <summary>
        /// 对每个 DataMatrix 数据块进行 Reed-Solomon 解码
        /// </summary>
        private static List<(int row, int col, byte[] data)> DecodeWithReedSolomon(
            List<(int row, int col, byte[] data)> dataBlocks, MetadataResult meta)
        {
            var (dataShards, parityShards) = GetRsShardCounts(meta.ErrorCorrectionPercent);
            int totalShards = dataShards + parityShards;
            if (dataShards <= 0 || parityShards <= 0) return dataBlocks;

            var result = new List<(int row, int col, byte[] data)>();
            foreach (var block in dataBlocks)
            {
                if (block.data.Length < 2)
                {
                    result.Add(block);
                    continue;
                }

                // 分离长度前缀和 RS 编码数据
                byte[] lenPrefix = new byte[2];
                Array.Copy(block.data, 0, lenPrefix, 0, 2);
                int rsDataLength = block.data.Length - 2;

                if (rsDataLength % totalShards != 0)
                {
                    result.Add(block);
                    continue;
                }

                int shardSize = rsDataLength / totalShards;
                byte[][] shards = new byte[totalShards][];
                bool[] present = new bool[totalShards];
                for (int i = 0; i < totalShards; i++)
                {
                    shards[i] = new byte[shardSize];
                    Array.Copy(block.data, 2 + i * shardSize, shards[i], 0, shardSize);
                    present[i] = true;
                }

                try
                {
                    var rs = new ReedSolomon(dataShards, parityShards);
                    rs.DecodeMissing(shards, present, 0, shardSize);
                    using (var ms = new MemoryStream())
                    {
                        ms.Write(lenPrefix, 0, 2); // 重新附加长度前缀
                        for (int i = 0; i < dataShards; i++)
                        {
                            ms.Write(shards[i], 0, shardSize);
                        }

                        result.Add((block.row, block.col, ms.ToArray()));
                    }
                }
                catch
                {
                    result.Add(block);
                }
            }

            return result;
        }

        ///// <summary>
        ///// 从图片解码所有数据块（向后兼容的简化版本）
        ///// </summary>
        //public static List<(int row, int col, byte[] data)> DecodeImage(string imageFile)
        //{
        //    var result = DecodeImageWithMetadata(imageFile);
        //    return result.DataBlocks;
        //}

        /// <summary>
        /// 查找所有 DataMatrix 二维码轮廓
        /// </summary>
        /// <summary>
        /// 估算图像中 DataMatrix 的模块边长（像素）。
        /// </summary>
        private static double EstimateModuleSize(Mat gray)
        {
            int w = gray.Width, h = gray.Height;
            if (w < 16 || h < 16) return 4;

            var counts = new Dictionary<int, int>();
            int stepY = Math.Max(1, h / 40);

            for (int y = stepY; y < h - stepY; y += stepY)
            {
                int run = 1;
                bool prev = gray.At<byte>(y, 0) < 128;
                for (int x = 1; x < w; x++)
                {
                    bool cur = gray.At<byte>(y, x) < 128;
                    if (cur == prev) run++;
                    else
                    {
                        if (run >= 1 && run <= 24) counts[run] = counts.TryGetValue(run, out var c) ? c + 1 : 1;
                        run = 1;
                        prev = cur;
                    }
                }
            }

            if (counts.Count == 0) return 4;

            int best = 4, bestCount = -1;
            foreach (var kv in counts)
                if (kv.Value > bestCount) { bestCount = kv.Value; best = kv.Key; }
            return Math.Max(1, best);
        }

        /// <summary>
        /// 定位 DataMatrix 单元格边界。
        ///
        /// 核心思路：DataMatrix 有清晰的黑色 L 形实线边框，直接取外轮廓即可，
        /// 不需要闭运算（闭运算反而会把相邻 DataMatrix 合并）。
        ///
        /// 相比旧实现的改进：
        /// 1. 用 Otsu 自适应阈值，适应低对比度/偏色图像；
        /// 2. 用模块尺寸估算最小面积，代替硬编码 100/15 像素；
        /// 3. 用聚类估计预期的单元格尺寸，过滤异常大/小的轮廓；
        /// 4. 多阈值取并集，宁可多检也不漏检。
        /// </summary>
        /// <summary>
        /// 计算图中 DataMatrix 网格整体覆盖的矩形（从左上角 cell 到右下角 cell）。
        /// 用于确定网格内默认点击位置等相对定位。
        /// </summary>
        /// <param name="bitmap">截图位图</param>
        /// <returns>网格覆盖矩形；未检测到时返回 null</returns>
        public static Rect? GetDataMatrixGridRect(Bitmap bitmap)
        {
            using (var mat = OpenCvSharp.Extensions.BitmapConverter.ToMat(bitmap))
            {
                return GetDataMatrixGridRect(mat);
            }
        }

        /// <summary>
        /// 计算图中 DataMatrix 网格整体覆盖的矩形。
        /// </summary>
        public static Rect? GetDataMatrixGridRect(Mat image)
        {
            var contours = FindDataMatrixContours(image);
            if (contours == null || contours.Count == 0) return null;

            int left = contours.Min(r => r.X);
            int top = contours.Min(r => r.Y);
            int right = contours.Max(r => r.Right);
            int bottom = contours.Max(r => r.Bottom);

            return new Rect(left, top, right - left, bottom - top);
        }

        /// <summary>
        /// 用左右两侧 Code128 条码框定内容区域，计算默认点击位置的百分比。
        /// 算法：检测左右条码 → 取条码 x 坐标确定左右边界 →
        /// 用行扫描（黑白跳变 > 200）确定内容 y 范围（跳过顶部工具栏）→
        /// 框定矩形内取 99%/10% 处的点 → 换算成相对整图的百分比。
        /// </summary>
        /// <param name="image">截图（截图像素坐标，即选区坐标）</param>
        /// <param name="percentX">输出：横向百分比（0-100）</param>
        /// <param name="percentY">输出：纵向百分比（0-100）</param>
        /// <returns>是否成功计算出百分比</returns>
        public static bool TryDetectClickPercent(Mat image, out double percentX, out double percentY)
        {
            percentX = 99;
            percentY = 10;

            if (image == null || image.Empty()) return false;

            var leftBars = DetectBarcodesWithRects(image, isLeft: true);
            var rightBars = DetectBarcodesWithRects(image, isLeft: false);

            if (leftBars.Count == 0 && rightBars.Count == 0) return false;

            // 用条码的 x 坐标确定左右边界（取所有条码的并集 x 范围）
            int leftX = leftBars.Count > 0 ? leftBars.Min(b => b.Rect.X) : 0;
            int rightX = rightBars.Count > 0 ? rightBars.Max(b => b.Rect.Right) : image.Width;

            // 用内容区域（DataMatrix 网格）的完整高度作为 y 范围
            var contentRect = FindContentYRange(image, leftX, rightX);

            var box = new Rect(leftX, contentRect.Y, rightX - leftX, contentRect.Height);
            if (box.Width <= 0 || box.Height <= 0) return false;

            // 矩形内 99%/10% 处的点，换算成相对整图的百分比
            double gx = box.X + box.Width * 0.99;
            double gy = box.Y + box.Height * 0.10;

            percentX = Math.Min(100, Math.Max(0, gx * 100.0 / image.Width));
            percentY = Math.Min(100, Math.Max(0, gy * 100.0 / image.Height));
            return true;
        }

        /// <summary>
        /// 找内容区域（DataMatrix 网格）的 y 范围。
        /// 在条码 x 范围之间扫描每行的黑白跳变次数，跳变多的行属于网格内容。
        /// 阈值取 200 以跳过顶部工具栏按钮（约 60~120 跳变）。
        /// </summary>
        private static Rect FindContentYRange(Mat image, int leftX, int rightX)
        {
            using (Mat gray = new Mat())
            {
                Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);

                int x0 = Math.Max(0, leftX);
                int x1 = Math.Min(image.Width - 1, rightX);
                if (x1 <= x0) return new Rect(0, 0, image.Width, image.Height);

                int top = -1, bottom = -1;
                for (int y = 0; y < gray.Height; y++)
                {
                    int transitions = 0;
                    byte prev = gray.At<byte>(y, x0);
                    for (int x = x0 + 1; x <= x1; x++)
                    {
                        byte cur = gray.At<byte>(y, x);
                        if ((prev < 128) != (cur < 128)) transitions++;
                        prev = cur;
                    }

                    if (transitions > 200)
                    {
                        if (top < 0) top = y;
                        bottom = y;
                    }
                }

                if (top < 0) return new Rect(0, 0, image.Width, image.Height);
                return new Rect(0, top, image.Width, bottom - top + 1);
            }
        }

        /// <summary>
        /// 按「第 row 行第 col 列」的网格位置，在整图上估算该 cell 的包围盒并解码。
        /// 用于轮廓检测漏检时的补救——不依赖轮廓检测，只按网格几何推算位置。
        /// 内部会走完整的 24 种（放大变体×预处理策略）组合，按历史成功率排序。
        /// </summary>
        /// <param name="layer">彩色模式下的色层（0=R,1=G,2=B），黑白模式传 -1</param>
        private static (int row, int col, byte[] data)? TryDecodeCellAtGrid(Mat image, int row, int col,
            MetadataResult meta, bool debug, int layer = -1)
        {
            if (meta == null || meta.MaxRows <= 0 || meta.MaxCols <= 0) return null;

            // 网格单元格等距分布：用宽高除以行列数估算每个 cell 的步长和尺寸
            int cellW = image.Width / meta.MaxCols;
            int cellH = image.Height / meta.MaxRows;
            if (cellW <= 0 || cellH <= 0) return null;

            // 留一点 padding，覆盖数据矩阵内部模块的边界抖动
            int pad = Math.Max(2, Math.Min(cellW, cellH) / 8);
            int x = col * cellW - pad;
            int y = row * cellH - pad;
            int w = cellW + 2 * pad;
            int h = cellH + 2 * pad;

            // 裁剪到图像范围内
            x = Math.Max(0, x);
            y = Math.Max(0, y);
            w = Math.Min(image.Width - x, w);
            h = Math.Min(image.Height - y, h);
            if (w <= 0 || h <= 0) return null;

            using (Mat roi = new Mat(image, new Rect(x, y, w, h)))
            {
                if (layer >= 0)
                {
                    // 彩色模式：先分离出对应色层再解码
                    Mat[] channels = new Mat[3];
                    Cv2.Split(roi, out channels);
                    try
                    {
                        // OpenCV 分割顺序 BGR → RGB，与 DecodeColorfulMode 一致
                        var channel = channels[2 - layer];
                        using (Mat bgr = new Mat())
                        {
                            Cv2.CvtColor(channel, bgr, ColorConversionCodes.GRAY2BGR);
                            return DecodeDataMatrixAt(bgr, new Rect(0, 0, bgr.Width, bgr.Height), debug);
                        }
                    }
                    finally
                    {
                        foreach (var ch in channels) ch.Dispose();
                    }
                }

                return DecodeDataMatrixAt(roi, new Rect(0, 0, roi.Width, roi.Height), debug);
            }
        }

        private static List<Rect> FindDataMatrixContours(Mat image)
        {
            Mat work = image;
            Mat noUpscale = null;
            if (DisableUpscale)
            {
                // 不放大：直接在原图上做轮廓检测，跳过 EstimateModuleSize 的放大假设
                noUpscale = new Mat();
                if (image.Channels() == 4)
                    Cv2.CvtColor(image, noUpscale, ColorConversionCodes.BGRA2GRAY);
                else if (image.Channels() == 3)
                    Cv2.CvtColor(image, noUpscale, ColorConversionCodes.BGR2GRAY);
                else
                    image.CopyTo(noUpscale);
                work = noUpscale;
            }

            using (Mat gray = work == image ? new Mat() : noUpscale)
            {
                if (work == image)
                    Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);

                double module = EstimateModuleSize(gray);
                double minCell = module * 10;

                var candidates = new List<Rect>();

                // 多阈值策略
                foreach (var threshVal in new int[] { -1, 127, 180, 90, 150, 110 })
                {
                    using (Mat thresh = new Mat())
                    {
                        if (threshVal < 0)
                            Cv2.Threshold(gray, thresh, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
                        else
                            Cv2.Threshold(gray, thresh, threshVal, 255, ThresholdTypes.BinaryInv);

                        Cv2.FindContours(thresh, out Point[][] contours, out HierarchyIndex[] _,
                            RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                        foreach (var c in contours)
                        {
                            Rect r = Cv2.BoundingRect(c);
                            if (r.Width < minCell || r.Height < minCell) continue;

                            double ratio = r.Width / (double)r.Height;
                            if (ratio < 0.5 || ratio > 2.0) continue;

                            candidates.Add(r);
                        }
                    }
                }

                if (candidates.Count == 0) return new List<Rect>();

                // 剔除覆盖大半张图的巨型轮廓（如边框线连成的整图外框）：
                // 它与所有单元格空间重叠，会在 MergeNearbyRects 中把整个网格吞成一个矩形。
                // 若候选中只剩巨型轮廓（单码特写图），则保留它兑底。
                long imgArea = (long)image.Width * image.Height;
                var normalSized = candidates.Where(r => (long)r.Width * r.Height <= imgArea / 2).ToList();
                if (normalSized.Count > 0) candidates = normalSized;

                // 合并近邻矩形（gap 必须远小于 DataMatrix 之间的间隔，否则会把相邻单元格粘住）
                candidates = MergeNearbyRects(candidates, (int)module);

                // 估计预期的单元格尺寸（取中位数面积），过滤过大/过小
                var areas = candidates.Select(r => r.Width * (double)r.Height).OrderBy(a => a).ToList();
                double medianArea = areas[areas.Count / 2];

                return candidates
                    .Where(r =>
                    {
                        double area = r.Width * (double)r.Height;
                        return area > medianArea * 0.4 && area < medianArea * 2.5;
                    })
                    .OrderBy(r => r.Y).ThenBy(r => r.X)
                    .ToList();
            }
        }

        /// <summary>
        /// 合并空间上重叠或贴近的矩形，避免一个 DataMatrix 被拆成多个框。
        /// </summary>
        private static List<Rect> MergeNearbyRects(List<Rect> rects, int gap)
        {
            if (rects.Count <= 1) return rects;

            var list = rects.ToList();
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < list.Count && !changed; i++)
                {
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        var a = list[i];
                        var b = list[j];
                        bool overlap = a.Left - gap < b.Right && b.Left - gap < a.Right &&
                                       a.Top - gap < b.Bottom && b.Top - gap < a.Bottom;
                        if (!overlap) continue;

                        int x1 = Math.Min(a.Left, b.Left);
                        int y1 = Math.Min(a.Top, b.Top);
                        int x2 = Math.Max(a.Right, b.Right);
                        int y2 = Math.Max(a.Bottom, b.Bottom);
                        list[i] = new Rect(x1, y1, x2 - x1, y2 - y1);
                        list.RemoveAt(j);
                        changed = true;
                        break;
                    }
                }
            }

            return list;
        }

        /// <summary>
        /// 黑白模式解码。meta 传入后按网格预期数做缺失补救：
        /// 优先用「解码失败的轮廓矩形」重试（坐标精确），
        /// 再退回按网格几何推算包围盒。
        /// </summary>
        private static List<(int row, int col, byte[] data)> DecodeGrayscaleMode(Mat image, List<Rect> contours,
            MetadataResult meta, bool debug, out int qrCodeAttempts, Action<int, int> progress = null)
        {
            // 每个轮廓对应一个 DataMatrix 二维码
            qrCodeAttempts = contours.Count;

            // 并行解码：各二维码彼此独立，只读同一个 image，安全
            var decoded = DecodeInParallel(contours.Count,
                i => DecodeDataMatrixAt(image, contours[i], debug), progress);

            var results = new List<(int row, int col, byte[] data)>();
            var rowCols = new HashSet<(int, int)>();
            var failedRects = new List<Rect>();

            for (int i = 0; i < decoded.Length; i++)
            {
                if (decoded[i] == null)
                {
                    failedRects.Add(contours[i]);
                    continue;
                }
                var item = decoded[i].Value;
                if (!rowCols.Add((item.row, item.col))) continue;
                results.Add(item);
            }

            // 轮廓检测可能漏检/解码失败，按网格预期数做缺失补救：
            // 1. 先用解码失败的轮廓矩形重试（坐标来自轮廓检测，准确）
            // 2. 再退回网格几何推算（轮廓可能根本没检测到）
            if (meta != null && meta.TotalQrCodeCount > 0 && meta.MaxRows > 0 && meta.MaxCols > 0)
            {
                int gridExpectation = meta.Colorful ? meta.TotalQrCodeCount / 3 : meta.TotalQrCodeCount;
                if (gridExpectation > 0 && results.Count < gridExpectation)
                {
                    // 1. 失败矩形重试
                    foreach (var rect in failedRects)
                    {
                        if (results.Count >= gridExpectation) break;

                        var cell = RetryDecodeWithFailedRects(image, new List<Rect> { rect }, debug);
                        if (cell != null && rowCols.Add((cell.Value.row, cell.Value.col)))
                            results.Add(cell.Value);
                    }

                    // 2. 网格几何推算兜底（轮廓检测完全没找到时）
                    for (int row = 0; row < meta.MaxRows && results.Count < gridExpectation; row++)
                    {
                        for (int col = 0; col < meta.MaxCols && results.Count < gridExpectation; col++)
                        {
                            if (rowCols.Contains((row, col))) continue;

                            var cell = TryDecodeCellAtGrid(image, row, col, meta, debug);
                            if (cell != null && rowCols.Add((cell.Value.row, cell.Value.col)))
                                results.Add(cell.Value);
                        }
                    }
                }
            }

            return results.OrderBy(x => x.row).ThenBy(x => x.col).ToList();
        }

        /// <summary>
        /// 彩色模式解码 - 分离 R/G/B 通道分别解码。meta 传入后按网格预期数做缺失补救。
        /// </summary>
        private static List<(int row, int col, byte[] data)> DecodeColorfulMode(Mat image, List<Rect> contours,
            MetadataResult meta, bool debug, out int decodedQrCodeCount, out int qrCodeAttempts,
            Action<int, int> progress = null)
        {
            Mat[] channels = new Mat[3];
            Cv2.Split(image, out channels);

            // OpenCV 分割顺序为 BGR，需重排为 RGB 以匹配发送端 (red, green, blue)
            var rgbChannels = new[] { channels[2], channels[1], channels[0] };
            decodedQrCodeCount = 0;
            // 每个轮廓 × 3 个颜色通道 = 3 个 DataMatrix 二维码
            qrCodeAttempts = contours.Count * 3;

            try
            {
                // 并行解码：各轮廓独立，channel 只读，DataMatrixReader 每次调用新建，安全
                var perContour = DecodeInParallel(contours.Count, i =>
                {
                    var rect = contours[i];
                    var blockResults = new List<(int layer, int row, int col, byte[] data)>();
                    for (int layer = 0; layer < 3; layer++)
                    {
                        var decoded = DecodeDataMatrixFromChannel(rgbChannels[layer], rect, layer, debug);
                        if (decoded != null)
                        {
                            blockResults.Add((layer, decoded.Value.row, decoded.Value.col, decoded.Value.data));
                        }
                    }

                    return blockResults.Count > 0 ? blockResults : null;
                }, progress);

                var results = new List<(int row, int col, byte[] data)>();
                var failedRects = new List<Rect>();
                for (int i = 0; i < perContour.Length; i++)
                {
                    var blockResults = perContour[i];
                    if (blockResults == null)
                    {
                        failedRects.Add(contours[i]);
                        continue;
                    }
                    decodedQrCodeCount += blockResults.Count;
                    results.Add(MergeLayerData(blockResults));
                }

                // 轮廓漏检补救：优先用「解码失败的轮廓矩形」重试（坐标精确），
                // 再退回按网格几何推算包围盒（轮廓完全没检测到时）。每 cell 3 层都解出才算成功。
                if (meta != null && meta.TotalQrCodeCount > 0 && meta.MaxRows > 0 && meta.MaxCols > 0)
                {
                    int gridExpectation = meta.Colorful ? meta.TotalQrCodeCount / 3 : meta.TotalQrCodeCount;
                    if (gridExpectation > 0 && results.Count < gridExpectation)
                    {
                        var found = new HashSet<(int row, int col)>(results.Select(r => (r.row, r.col)));

                        // 1. 失败矩形重试（坐标来自轮廓检测，准确）
                        foreach (var rect in failedRects)
                        {
                            if (results.Count >= gridExpectation) break;

                            var blockResults = new List<(int layer, int row, int col, byte[] data)>();
                            for (int layer = 0; layer < 3; layer++)
                            {
                                var decoded = DecodeDataMatrixFromChannel(rgbChannels[layer], rect, layer, debug);
                                if (decoded != null)
                                    blockResults.Add((layer, decoded.Value.row, decoded.Value.col, decoded.Value.data));
                            }

                            if (blockResults.Count == 3)
                            {
                                var merged = MergeLayerData(blockResults);
                                if (found.Add((merged.row, merged.col)))
                                {
                                    results.Add(merged);
                                    decodedQrCodeCount += blockResults.Count;
                                }
                            }
                        }

                        // 2. 网格几何推算兜底
                        for (int row = 0; row < meta.MaxRows && results.Count < gridExpectation; row++)
                        {
                            for (int col = 0; col < meta.MaxCols && results.Count < gridExpectation; col++)
                            {
                                if (found.Contains((row, col))) continue;

                                var blockResults = new List<(int layer, int row, int col, byte[] data)>();
                                for (int layer = 0; layer < 3; layer++)
                                {
                                    var decoded = TryDecodeCellAtGrid(image, row, col, meta, debug, layer);
                                    if (decoded != null)
                                        blockResults.Add((layer, decoded.Value.row, decoded.Value.col, decoded.Value.data));
                                }

                                if (blockResults.Count == 3)
                                {
                                    results.Add(MergeLayerData(blockResults));
                                    found.Add((row, col));
                                    decodedQrCodeCount += blockResults.Count;
                                }
                            }
                        }
                    }
                }

                return results;
            }
            finally
            {
                foreach (var ch in channels) ch.Dispose();
            }
        }

        /// <summary>
        /// 用「CPU 核心数 - 2」个线程并行解码一组独立的二维码，
        /// 结果按原始顺序返回；每完成一个回调一次 progress(已完成数, 总数)。
        /// </summary>
        private static T[] DecodeInParallel<T>(int count, Func<int, T> work, Action<int, int> progress)
        {
            var results = new T[count];
            if (count == 0) return results;

            int done = 0;
            int dop = Math.Min(DecodeParallelism, count);

#if SINGLE_THREAD 
            dop = 1;
#endif

            // 数量太少没必要起线程池
            if (dop <= 1)
            {
                for (int i = 0; i < count; i++)
                {
                    results[i] = work(i);
                    int d = Interlocked.Increment(ref done);
                    progress?.Invoke(d, count);
                }

                return results;
            }

            int next = -1;
            var workers = new Task[dop];
            for (int w = 0; w < dop; w++)
            {
                workers[w] = Task.Run(() =>
                {
                    while (true)
                    {
                        int i = Interlocked.Increment(ref next);
                        if (i >= count) break;

                        results[i] = work(i);
                        int d = Interlocked.Increment(ref done);
                        progress?.Invoke(d, count);
                    }
                });
            }

            Task.WaitAll(workers);
            return results;
        }

        /// <summary>
        /// 从单通道解码 DataMatrix
        /// </summary>
        private static (int row, int col, byte[] data)? DecodeDataMatrixFromChannel(
            Mat channel, Rect rect, int layer, bool debug = false)
        {
            int padding = 5;
            int x = Math.Max(0, rect.X - padding);
            int y = Math.Max(0, rect.Y - padding);
            int w = Math.Min(channel.Width - x, rect.Width + 2 * padding);
            int h = Math.Min(channel.Height - y, rect.Height + 2 * padding);

            using (Mat roi = new Mat(channel, new Rect(x, y, w, h)))
            {
                using (Mat binary = new Mat())
                {
                    int threshold = 127;
                    Cv2.Threshold(roi, binary, threshold, 255, ThresholdTypes.Binary);

                    using (Mat bgr = new Mat())
                    {
                        Cv2.CvtColor(binary, bgr, ColorConversionCodes.GRAY2BGR);
                        string decoded = TryDecodeDataMatrix(bgr);

                        if (!string.IsNullOrEmpty(decoded) && decoded.Length >= 2)
                        {
                            int row = rcString.IndexOf(decoded[0]);
                            int col = rcString.IndexOf(decoded[1]);

                            if (row >= 0 && col >= 0)
                            {
                                string payload = decoded.Substring(2);
                                byte[] bytes = Iso88591.GetBytes(payload);
                                return (row, col, bytes);
                            }
                        }
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 在指定位置解码 DataMatrix（用于黑白模式）
        /// </summary>
        /// <summary>
        /// 解码 DataMatrix 的 (row,col) 坐标前缀并返回完整块数据。
        /// </summary>
        private static (int row, int col, byte[] data)? ParseRowCol(string decoded)
        {
            if (string.IsNullOrEmpty(decoded) || decoded.Length < 2) return null;

            int row = rcString.IndexOf(decoded[0]);
            int col = rcString.IndexOf(decoded[1]);
            if (row < 0 || col < 0) return null;

            string payload = decoded.Substring(2);
            byte[] bytes = Iso88591.GetBytes(payload);
            return (row, col, bytes);
        }

        private static (int row, int col, byte[] data)? DecodeDataMatrixAt(Mat image, Rect rect, bool debug)
        {
            int padding = 5;
            int x = Math.Max(0, rect.X - padding);
            int y = Math.Max(0, rect.Y - padding);
            int w = Math.Min(image.Width - x, rect.Width + 2 * padding);
            int h = Math.Min(image.Height - y, rect.Height + 2 * padding);

            using (Mat roi = new Mat(image, new Rect(x, y, w, h)))
            {
                return ParseRowCol(TryDecodeDataMatrix(roi, debug));
            }
        }

        /// <summary>
        /// 解码失败的轮廓矩形重试：用默认 24 种组合都失败的候选矩形坐标，
        /// 在所有变体重排完成后按「历史成功率优先级」再试一轮。
        /// 这比网格几何硬算位置准确——矩形来自轮廓检测，坐标本身就是真实 DataMatrix 的包围盒。
        /// </summary>
        private static (int row, int col, byte[] data)? RetryDecodeWithFailedRects(
            Mat image, List<Rect> failedRects, bool debug)
        {
            foreach (var rect in failedRects)
            {
                var decoded = DecodeDataMatrixAt(image, rect, debug);
                if (decoded != null) return decoded;
            }
            return null;
        }

        /// <summary>
        /// 合并多层数据
        /// </summary>
        private static (int row, int col, byte[] data) MergeLayerData(
            List<(int layer, int row, int col, byte[] data)> layerResults)
        {
            var sorted = layerResults.OrderBy(l => l.layer).ToList();
            var first = sorted[0];

            using (var ms = new MemoryStream())
            {
                // 从第一层提取长度前缀
                if (first.data.Length >= 2)
                {
                    ms.Write(first.data, 0, 2);
                }

                // 每层只拼接数据部分（去掉长度前缀）
                foreach (var layer in sorted)
                {
                    if (layer.data.Length > 2)
                    {
                        ms.Write(layer.data, 2, layer.data.Length - 2);
                    }
                    else if (layer.data.Length > 0)
                    {
                        ms.Write(layer.data, 0, layer.data.Length);
                    }
                }

                return (first.row, first.col, ms.ToArray());
            }
        }

        /// <summary>
        /// 尝试解码 DataMatrix
        /// </summary>
        /// <summary>
        /// 尝试解码 DataMatrix。按「历史成功率」动态排序的放大变体依次尝试，
        /// 每个变体再配 4 种预处理策略。成功即返回并记录该变体的成功统计。
        /// </summary>
        /// <param name="image">待解码图</param>
        /// <param name="debug">调试开关</param>
        /// <param name="allowedVariants">
        /// 允许尝试的放大变体名白名单（null = 全部）。传入后只尝试列表内的变体，
        /// 其余变体跳过不计数、不记录统计。
        /// </param>
        public static string TryDecodeDataMatrix(Mat image, bool debug = false,
            IEnumerable<string> allowedVariants = null)
        {

            // 取当前排序（成功率高的在前），未统计到的保持默认顺序
            List<string> order = VariantOrder.ToList();
            var variantByName = AllVariants.ToDictionary(v => v.Name);

            // 变体白名单（null = 不过滤）
            HashSet<string> allowedSet = null;
            if (allowedVariants != null)
            {
                allowedSet = new HashSet<string>(allowedVariants);
                // 只保留排序里真实存在的名字，避免白名单含无效名导致空遍历
                order = order.Where(n => allowedSet.Contains(n)).ToList();
            }
             

            foreach (var vName in order)
            {
                var variant = variantByName[vName];

                // 放大+灰度是 4 个策略共用的前置步骤，每个变体只算一次，避免重复 Resize。
                using (Mat gray = ScaleAndGrayscale(image, variant))
                {
                    for (int strategy = 0; strategy < StrategiesPerVariant; strategy++)
                    {
                        // 固定 attempt 编号（按初始变体定义），与运行期排序无关
                        int attemptNo = AttemptNo(variant, strategy);

                        using (Mat processed = ApplyStrategy(gray, strategy))
                        {
                            // processed 已是单通道 CV_8UC1 灰度图，直接拷贝像素数据构造
                            // LuminanceSource，跳过 Mat -> System.Drawing.Bitmap -> LuminanceSource
                            // 的两次跨边界拷贝（BitmapLuminanceSource 需要 Bitmap，这里用
                            // RGBLuminanceSource 的 is8Bit 重载直接吃 byte[]）。
                            byte[] luminance = new byte[processed.Width * processed.Height];
                            System.Runtime.InteropServices.Marshal.Copy(processed.Data, luminance, 0, luminance.Length);
                            var source = new RGBLuminanceSource(luminance, processed.Width, processed.Height, RGBLuminanceSource.BitmapFormat.Gray8);
                            var binarizer = new HybridBinarizer(source);
                            var binaryBitmap = new BinaryBitmap(binarizer);
                            var hints = new Dictionary<DecodeHintType, object>
                            {
                                { DecodeHintType.CHARACTER_SET, "ISO-8859-1" },
                                { DecodeHintType.TRY_HARDER, true }
                            };
                            // ZXing 的 DataMatrixReader 内部状态可变，非线程安全：
                            // 截图工具与转换流程并发调用时共享实例会导致偶发解不出，故每次调用新建。
                            var dmReader = new DataMatrixReader();
                            var result = dmReader.decode(binaryBitmap, hints);

                            if (result != null && !String.IsNullOrEmpty(result.Text) && result.BarcodeFormat == BarcodeFormat.DATA_MATRIX)
                            {

                                // 记录命中的这个具体 attempt 成功
                                RecordAttempt(attemptNo, true);
                                ReorderBySuccessRate();
                                return result.Text;
                            }
                            else
                            {
#if DEBUG
                                if (debug)
                                {
                                    Cv2.ImShow($"{vName} - {strategy}", processed); 
                                }
#endif
                            }
                        }

                        // 该 attempt 未命中，记一次失败
                        RecordAttempt(attemptNo, false);
                    }
                }
            }

#if DEBUG
            if (debug)
            {
                image.SaveImage(Directory.GetCurrentDirectory() + "/dm.png");
                Cv2.ImShow("DM", image); 
                Cv2.WaitKey();
            }
#endif
            // 最后尝试: 模块网格重采样（应对 ZXing.Net 对细模块采样不准）
            string resampled = TryGridResampleDecode(image);
            if (!string.IsNullOrEmpty(resampled)) return resampled;
            return null;
        }

        /// <summary>
        /// 模块网格重采样解码：找符号 bbox → 估模块数 N → 按模块中心采样 → 渲染干净图 → ZXing 解码。
        /// 应对 ZXing.Net 0.16.9 对细模块（~3px/module）采样不准导致的解码失败。
        /// </summary>
        private static string TryGridResampleDecode(Mat image)
        {
            try
            {
                using (Mat gray = new Mat())
                {
                    if (image.Channels() == 3) Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
                    else if (image.Channels() == 4) Cv2.CvtColor(image, gray, ColorConversionCodes.BGRA2GRAY);
                    else image.CopyTo(gray);

                    int w = gray.Width, h = gray.Height;
                    int[] rowCnt = new int[h];
                    int[] colCnt = new int[w];
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                            if (gray.At<byte>(y, x) < 128) { rowCnt[y]++; colCnt[x]++; }

                    LongestRun(rowCnt, (int)(0.2 * w), out int r0, out int r1);
                    LongestRun(colCnt, (int)(0.2 * h), out int c0, out int c1);
                    if (r1 < r0 || c1 < c0) return null;

                    int bw = c1 - c0 + 1, bh = r1 - r0 + 1;
                    int[] table = { 10,12,14,16,18,20,22,24,26,32,36,40,44,48,52,56,60,64,68,72,76,80,84,88,92,96,100,104,108,112,116,120,124,128,132,136,140,144 };
                    foreach (int n in table)
                    {
                        if (bw / n < 2 || bh / n < 2) continue;
                        bool[,] grid = new bool[n, n];
                        for (int r = 0; r < n; r++)
                        {
                            int sy = r0 + (int)Math.Round((r + 0.5) * bh / n);
                            for (int c = 0; c < n; c++)
                            {
                                int sx = c0 + (int)Math.Round((c + 0.5) * bw / n);
                                grid[r, c] = gray.At<byte>(sy, sx) < 128;
                            }
                        }
                        if (!CheckBorder(grid, n)) continue;
                        string result = RenderAndDecode(grid, n);
                        if (!string.IsNullOrEmpty(result)) return result;
                    }
                }
            }
            catch { }
            return null;
        }

        private static void LongestRun(int[] counts, int threshold, out int start, out int end)
        {
            start = 0; end = -1;
            int bestLen = 0, curStart = -1;
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] > threshold)
                {
                    if (curStart < 0) curStart = i;
                }
                else
                {
                    if (curStart >= 0)
                    {
                        int len = i - curStart;
                        if (len > bestLen) { bestLen = len; start = curStart; end = i - 1; }
                        curStart = -1;
                    }
                }
            }
            if (curStart >= 0)
            {
                int len = counts.Length - curStart;
                if (len > bestLen) { bestLen = len; start = curStart; end = counts.Length - 1; }
            }
        }

        private static bool CheckBorder(bool[,] grid, int n)
        {
            int leftDark = 0;
            for (int r = 0; r < n; r++) if (grid[r, 0]) leftDark++;
            if (leftDark < 0.9 * n) return false;
            int bottomDark = 0;
            for (int c = 0; c < n; c++) if (grid[n - 1, c]) bottomDark++;
            if (bottomDark < 0.9 * n) return false;
            int topTrans = 0;
            for (int c = 1; c < n; c++) if (grid[0, c] != grid[0, c - 1]) topTrans++;
            if (topTrans < 0.7 * n) return false;
            int rightTrans = 0;
            for (int r = 1; r < n; r++) if (grid[r, n - 1] != grid[r - 1, n - 1]) rightTrans++;
            if (rightTrans < 0.7 * n) return false;
            return true;
        }

        private static string RenderAndDecode(bool[,] grid, int n)
        {
            const int scale = 8, quiet = 4;
            int size = (n + 2 * quiet) * scale;
            byte[] lum = new byte[size * size];
            for (int i = 0; i < lum.Length; i++) lum[i] = 255;
            for (int r = 0; r < n; r++)
                for (int c = 0; c < n; c++)
                    if (grid[r, c])
                    {
                        int y0 = (quiet + r) * scale, x0 = (quiet + c) * scale;
                        for (int dy = 0; dy < scale; dy++)
                            for (int dx = 0; dx < scale; dx++)
                                lum[(y0 + dy) * size + (x0 + dx)] = 0;
                    }
            var source = new RGBLuminanceSource(lum, size, size, RGBLuminanceSource.BitmapFormat.Gray8);
            var binary = new BinaryBitmap(new HybridBinarizer(source));
            var hints = new Dictionary<DecodeHintType, object>
            {
                { DecodeHintType.CHARACTER_SET, "ISO-8859-1" },
                { DecodeHintType.TRY_HARDER, true }
            };
            try
            {
                var reader = new DataMatrixReader();
                var result = reader.decode(binary, hints);
                return result?.Text;
            }
            catch { return null; }
        }

        public static void SaveBinaryBitmapAsImage(BinaryBitmap binaryBitmap, string filePath)
        {
            try
            {
                if (binaryBitmap == null)
                {
                    Console.WriteLine("SaveBinaryBitmapAsImage: binaryBitmap is null");
                    return;
                }

                // 获取内部的二值化位图 - 这里可能抛出异常
                var bitMatrix = binaryBitmap.BlackMatrix;

                if (bitMatrix == null)
                {
                    Console.WriteLine("SaveBinaryBitmapAsImage: BlackMatrix is null");
                    return;
                }

                int width = bitMatrix.Width;
                int height = bitMatrix.Height;

                if (width <= 0 || height <= 0)
                {
                    Console.WriteLine($"SaveBinaryBitmapAsImage: Invalid dimensions {width}x{height}");
                    return;
                }

                using (var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format1bppIndexed))
                {
                    // 设置调色板
                    var palette = bitmap.Palette;
                    palette.Entries[0] = Color.Black;
                    palette.Entries[1] = Color.White;
                    bitmap.Palette = palette;

                    // 写入像素数据 - 注意 Format1bppIndexed 需要特殊处理
                    // 方案A：使用 LockBits 高效写入
                    var data = bitmap.LockBits(
                        new Rectangle(0, 0, width, height),
                        System.Drawing.Imaging.ImageLockMode.WriteOnly,
                        System.Drawing.Imaging.PixelFormat.Format1bppIndexed);

                    try
                    {
                        byte[] bytes = new byte[data.Stride * height];
                        for (int y = 0; y < height; y++)
                        {
                            for (int x = 0; x < width; x++)
                            {
                                if (bitMatrix[x, y]) // true = 黑
                                {
                                    // 设置对应位为 0（黑色）
                                }
                                else
                                {
                                    // 设置对应位为 1（白色）
                                    int byteIndex = y * data.Stride + (x >> 3);
                                    int bitIndex = 7 - (x & 7);
                                    bytes[byteIndex] |= (byte)(1 << bitIndex);
                                }
                            }
                        }

                        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
                    }
                    finally
                    {
                        bitmap.UnlockBits(data);
                    }

                    bitmap.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
                    Console.WriteLine($"Saved binary bitmap to {filePath}, size={width}x{height}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SaveBinaryBitmapAsImage failed: {ex.Message}");
                // 不重新抛出异常，避免影响主流程
            }
        }

        /// <summary>
        /// 解码预处理：放大 + 转灰度（同一变体下 4 个策略共用，每个变体只算一次）。
        /// </summary>
        private static Mat ScaleAndGrayscale(Mat image, UpscaleVariant variant)
        {
            // === 1. 放大 ===
            // DisableUpscale=true 时跳过放大，只保留灰度+预处理策略，
            // 用于「多次识别失败后临时换算法」的降级路径。
            Mat scaled = new Mat();
            if (!DisableUpscale)
                Cv2.Resize(image, scaled, new Size(), variant.Scale, variant.Scale, variant.Interp);
            else
                image.CopyTo(scaled);

            // === 2. 灰度 ===
            // BGRA(4通道) 也要转灰度，否则后续 OTSU/自适应阈值会抛 "src_type is CV_8UC4"
            Mat gray = new Mat();
            if (scaled.Channels() == 4)
                Cv2.CvtColor(scaled, gray, ColorConversionCodes.BGRA2GRAY);
            else if (scaled.Channels() == 3)
                Cv2.CvtColor(scaled, gray, ColorConversionCodes.BGR2GRAY);
            else
                gray = scaled.Clone();

            return gray;
        }

        /// <summary>
        /// 对已放大的灰度图做指定策略的预处理（4 种策略各算各的，共享同一个 gray 输入）。
        /// </summary>
        /// <summary>
        /// 解码预处理策略（每种放大变体下各试一次，共 StrategiesPerVariant 种）。
        /// 默认按「成本低 + 更可能命中」排序：先试无需额外处理的组合（ZXing 自己的
        /// HybridBinarizer 通常已够用），其次才用各种二值化/锐化/增强做补救。
        /// 顺序：0 直接灰度 → 1 OTSU → 2 自适应阈值 → 3 中值去噪 → 4 形态学闭运算
        ///        → 5 高反差锐化 → 6 CLAHE 增强 → 7 普通卷积锐化
        /// </summary>
        private static Mat ApplyStrategy(Mat gray, int strategy)
        {
            Mat result = new Mat();
            switch (strategy)
            {
                case 0:
                    // 直接灰度，不做二值化
                    result = gray.Clone();
                    break;

                case 1:
                    // OTSU 自适应二值化
                    Cv2.Threshold(gray, result, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    break;

                case 2:
                    // 自适应阈值（应对光照不均）
                    Cv2.AdaptiveThreshold(gray, result, 255,
                        AdaptiveThresholdTypes.GaussianC,
                        ThresholdTypes.Binary,
                        11, 2);
                    break;

                case 3:
                    // 中值滤波去噪后 OTSU（针对高斯噪点/扫描杂点干扰模块边缘）
                    using (var denoised = new Mat())
                    {
                        Cv2.MedianBlur(gray, denoised, 3);
                        Cv2.Threshold(denoised, result, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    }
                    break;

                case 4:
                    // 形态学闭运算填实模块内部小空洞（针对模块边缘断裂/内部杂点）
                    using (var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2, 2)))
                    using (var closed = new Mat())
                    {
                        Cv2.MorphologyEx(gray, closed, MorphTypes.Close, kernel);
                        Cv2.Threshold(closed, result, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    }
                    break;

                case 5:
                    // 高反差保留锐化（补强弱边缘，比普通卷积锐化更保守，不易放大噪声）
                    using (var blurred = new Mat())
                    using (var highPass = new Mat())
                    {
                        Cv2.GaussianBlur(gray, blurred, new Size(3, 3), 0);
                        // highPass = gray + (gray - blurred)，即叠加高频细节
                        Cv2.Subtract(gray, blurred, highPass);
                        Cv2.Add(gray, highPass, result);
                    }
                    break;

                case 6:
                    // CLAHE 对比度增强后 OTSU（针对整体偏灰/对比度不足，ZXing 难以定位模块边界）
                    using (var clahe = Cv2.CreateCLAHE(2.0, new Size(8, 8)))
                    {
                        var enhanced = new Mat();
                        clahe.Apply(gray, enhanced);
                        Cv2.Threshold(enhanced, result, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                        enhanced.Dispose();
                    }
                    break;

                case 7:
                    // 锐化（补模块边缘）
                    using (Mat kernelSharpen = Mat.FromArray(new float[,]
                           {
                               { -1, -1, -1 },
                               { -1, 9, -1 },
                               { -1, -1, -1 }
                           }))
                    {
                        Cv2.Filter2D(gray, result, -1, kernelSharpen);
                    }
                    break;

                default:
                    result = gray.Clone();
                    break;
            }
            return result;
        }
        //private static Mat PreprocessForDecode(Mat image, int attempt)
        //{
        //    if (attempt == 0)
        //    {
        //        return image.Clone();
        //    }

        //    Mat result = new Mat();

        //    if (attempt <= 2)
        //    {
        //        return image.Clone();
        //        //Cv2.Resize(image, result, new Size(), 1 + attempt, 1 + attempt, InterpolationFlags.Linear);
        //    }

        //    Mat resize = new Mat();
        //    Cv2.Resize(image, resize, new Size(), 3, 3, InterpolationFlags.Linear);

        //    if (attempt == 3)
        //    {
        //        using (Mat gray = new Mat())
        //        {
        //            if (resize.Channels() == 3)
        //                Cv2.CvtColor(resize, gray, ColorConversionCodes.BGR2GRAY);
        //            else
        //                resize.CopyTo(gray);

        //            Cv2.AdaptiveThreshold(gray, result, 256, AdaptiveThresholdTypes.GaussianC,
        //                ThresholdTypes.Binary, 11, 2);
        //        }
        //    }
        //    else if (attempt == 4)
        //    {
        //        Mat kernel = Mat.FromArray(new float[,] {
        //            { 0, -1, 0 },
        //            { -1, 5, -1 },
        //            { 0, -1, 0 }
        //        });
        //        Cv2.Filter2D(resize, result, -1, kernel);
        //    }
        //    else if (attempt == 5)
        //    {
        //        Mat kernel = Mat.FromArray(new float[,]
        //        {
        //            { -1, -1, -1 },
        //            { -1, 9, -1 },
        //            { -1, -1, -1 }
        //        });
        //        Cv2.Filter2D(resize, result, -1, kernel);
        //    }
        //    else if (attempt == 6)
        //    {
        //        Mat kernel = Mat.FromArray(new float[,]{
        //            { -1, -1, -1 },
        //            { -1, 10, -1 },
        //            { -1, -1, -1 }
        //        });
        //        Cv2.Filter2D(resize, result, -1, kernel);
        //    }
        //    else
        //    {
        //        return image.Clone();
        //    }

        //    return result; 
        //}

        private static bool IsBase64String(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length % 4 != 0)
                return false;
            return s.All(c =>
                (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/' ||
                c == '=');
        }

        private static string ParseTimestamp(string base64Timestamp)
        {
            try
            {
                var bytes = Convert.FromBase64String(base64Timestamp);
                long unixSeconds;
                if (bytes.Length == 8)
                {
                    unixSeconds = BitConverter.ToInt64(bytes, 0);
                }
                else
                {
                    // 尝试直接解析为数字（兼容旧格式）
                    unixSeconds = long.Parse(Encoding.UTF8.GetString(bytes));
                }

                var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
                return dt.ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch
            {
                return base64Timestamp;
            }
        }

        /// <summary>
        /// 使用 DetectBarcodes 读取图像左右两侧条码，返回文件名文本、元数据、文件名、时间戳
        /// </summary>
        public static MetadataResult ReadMetadata(string imageFile, bool debug = false)
        {
            using (Mat rawImg = Cv2.ImRead(imageFile))
            {
                if (rawImg.Empty())
                    return new MetadataResult();
                return ReadMetadata(rawImg, debug);
            }
        }

        public static MetadataResult ReadMetadata(Bitmap bitmap, bool debug = false)
        {
            using (Mat mat = OpenCvSharp.Extensions.BitmapConverter.ToMat(bitmap))
            {
                return ReadMetadata(mat, debug);
            }
        }

        public static MetadataResult ReadMetadata(Mat image, bool debug = false)
        {
            var result = new MetadataResult();
            if (image == null || image.Empty())
                throw new Exception("Cannot find page meta data");

            // 左右两侧条码彼此独立，并行识别降低等待耗时
            List<string> leftCodes = null;
            List<string> rightCodes = null;
            System.Threading.Tasks.Parallel.Invoke(
                () => leftCodes = DetectBarcodes(image, isLeft: true, debug),
                () => rightCodes = DetectBarcodes(image, isLeft: false, debug));

            // 左侧：元数据条码（$ 开头，Base64 编码）
            if (leftCodes != null)
            {
                foreach (var code in leftCodes)
                {
                    if (code.StartsWith("$"))
                    {
                        try
                        {
                            var base64Part = code.TrimStart('$').TrimStart('-');
                            result.Metadata = Convert.FromBase64String(base64Part);

                            if (result.Metadata != null && result.Metadata.Length >= 6)
                            {
                                result.MaxRows = (result.Metadata[0] >> 4) & 0x0F;
                                result.MaxCols = result.Metadata[0] & 0x0F;
                                result.Colorful = (result.Metadata[1] & 0x80) != 0;
                                result.HasPassword = (result.Metadata[1] & 0x40) != 0;
                                result.HasErrorCorrection = (result.Metadata[1] & 0x20) != 0;
                                result.ColorDepth = result.Metadata[1] & 0x1F;
                                result.CurrentPage = (result.Metadata[2] << 8) | result.Metadata[3];
                                result.TotalPages = (result.Metadata[4] << 8) | result.Metadata[5];
                                if (result.Metadata.Length >= 7)
                                {
                                    result.ErrorCorrectionPercent = result.Metadata[6];
                                }

                                if (result.Metadata.Length >= 9)
                                {
                                    result.TotalQrCodeCount = (result.Metadata[7] << 8) | result.Metadata[8];
                                }
                                break;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }

            if (result.Metadata == null)
            {
                throw new Exception("Cannot find page meta data");
            }

            // 右侧：文件名条码、文件ID条码（#fileId#page 格式）
            var distinctRight = rightCodes?
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (distinctRight != null && distinctRight.Count >= 2)
            {
                var ordered = distinctRight.OrderByDescending(c => c.Length).ToList();
                var candidateFileId = ordered.FirstOrDefault(c => c.StartsWith("#"));
                if (candidateFileId != null)
                {
                    // 解析 #fileId#page 格式
                    var parts = candidateFileId.Split('#');
                    if (parts.Length >= 3 && !string.IsNullOrEmpty(parts[1]))
                    {
                        result.FileId = parts[1];
                        if (int.TryParse(parts[2], out int pageFromBarcode))
                        {
                            if (pageFromBarcode != result.CurrentPage)
                            {
                                throw new Exception(string.Format(
                                    "Page mismatch: barcode page {0} != metadata page {1}", pageFromBarcode,
                                    result.CurrentPage));
                            }
                        }
                    }
                    else
                    {
                        result.FileId = candidateFileId.TrimStart('#');
                    }

                    result.FileName = ordered.FirstOrDefault(c => !string.Equals(c, candidateFileId, StringComparison.Ordinal));
                }
                else
                {
                    result.FileId = ordered[0].TrimStart('#');
                    result.FileName = ordered[1];
                }
            }
            else
            {
                throw new Exception("Cannot find file meta data");
            }

            return result;
        }

        private static List<Rect> MergeHorizontallyAlignedRects(List<Rect> rects, int xGapThreshold)
        {
            if (rects.Count == 0) return rects;

            var sorted = rects.OrderBy(r => r.Y).ThenBy(r => r.X).ToList();
            var merged = new List<Rect>();
            var used = new bool[sorted.Count];

            for (int i = 0; i < sorted.Count; i++)
            {
                if (used[i]) continue;
                var current = sorted[i];
                used[i] = true;

                bool changed = true;
                while (changed)
                {
                    changed = false;
                    for (int j = 0; j < sorted.Count; j++)
                    {
                        if (used[j]) continue;
                        var next = sorted[j];

                        int yOverlap = Math.Min(current.Bottom, next.Bottom) - Math.Max(current.Y, next.Y);
                        int minHeight = Math.Min(current.Height, next.Height);
                        double centerDiff = Math.Abs((current.Y + current.Height * 0.5) - (next.Y + next.Height * 0.5));
                        int xGap = Math.Max(next.X - current.Right, current.X - next.Right);

                        if (yOverlap >= minHeight * 0.4 && centerDiff <= minHeight * 0.45 && xGap <= xGapThreshold)
                        {
                            int newX = Math.Min(current.X, next.X);
                            int newY = Math.Min(current.Y, next.Y);
                            int newRight = Math.Max(current.Right, next.Right);
                            int newBottom = Math.Max(current.Bottom, next.Bottom);
                            current = new Rect(newX, newY, newRight - newX, newBottom - newY);
                            used[j] = true;
                            changed = true;
                        }
                    }
                }

                merged.Add(current);
            }

            return merged;
        }

        private static List<Rect> LocateBarcodeBands(Mat rotGray, bool debug)
        {
            var result = new List<Rect>();
            if (rotGray == null || rotGray.Empty())
                return result;

            using (Mat gradX = new Mat())
            using (Mat gradY = new Mat())
            using (Mat energy = new Mat())
            using (Mat binary = new Mat())
            using (Mat closed = new Mat())
            using (Mat cleaned = new Mat())
            {
                // 使用 ksize=1 保住 1px 窄条码竖线，并用 |dI/dx| - |dI/dy| 抑制横边框与二维网格干扰
                Cv2.Sobel(rotGray, gradX, MatType.CV_16S, 1, 0, ksize: 1);
                Cv2.ConvertScaleAbs(gradX, gradX);

                Cv2.Sobel(rotGray, gradY, MatType.CV_16S, 0, 1, ksize: 1);
                Cv2.ConvertScaleAbs(gradY, gradY);

                Cv2.Subtract(gradX, gradY, energy);
                Cv2.Threshold(energy, binary, 35, 255, ThresholdTypes.Binary);

                int closeW = Math.Max(21, Math.Min(45, rotGray.Width / 35));
                using (Mat kernelClose = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(closeW, 1)))
                using (Mat kernelOpen = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 3)))
                {
                    Cv2.MorphologyEx(binary, closed, MorphTypes.Close, kernelClose);
                    Cv2.MorphologyEx(closed, cleaned, MorphTypes.Open, kernelOpen);
                }

                Cv2.FindContours(cleaned, out Point[][] contours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                var rawRects = new List<Rect>();
                foreach (var c in contours)
                {
                    Rect r = Cv2.BoundingRect(c);
                    double ratio = r.Height / (double)Math.Max(1, r.Width);
                    double area = r.Width * r.Height;

                    if (debug && area > 100)
                    {
                        Console.WriteLine($"      rect [{r.X},{r.Y}] {r.Width}x{r.Height} ratio={ratio:F2} area={area}");
                    }

                    // 过滤贯穿整条边带的细横线（如水印/表格线），避免与条码带错误合并
                    if (r.Width >= rotGray.Width * 0.92 && r.Height <= 12)
                        continue;

                    if (ratio < 0.6 && r.Width >= 40 && r.Height >= 6 && area > 300)
                    {
                        rawRects.Add(r);
                    }
                }

                int xGap = Math.Max(20, rotGray.Width / 25);
                var merged = MergeHorizontallyAlignedRects(rawRects, xGapThreshold: xGap);

                // 对高度偏大的候选带按行梯度能量切分，避免水印横线或倾斜导致多个条码合并成一个大框
                byte[] gradXBytes = MatToGrayBytes(gradX);
                int gw = gradX.Width;
                var splitBands = new List<Rect>();
                foreach (var band in merged)
                {
                    if (band.Height > 42)
                    {
                        var subBands = SplitBandByRowEnergy(band, gradXBytes, gw);
                        if (subBands.Count >= 2)
                        {
                            splitBands.AddRange(subBands);
                            continue;
                        }
                    }
                    splitBands.Add(band);
                }

                // 优先按面积降序，确保真实条码带先被尝试
                result.AddRange(splitBands.OrderByDescending(r => r.Width * r.Height));
            }

            return result;
        }

        private static List<Rect> SplitBandByRowEnergy(Rect band, byte[] gradXBytes, int imgWidth)
        {
            var subBands = new List<Rect>();
            int h = band.Height;
            if (h < 20 || band.Width <= 0)
                return subBands;

            double[] rawE = new double[h];
            double maxE = 0;
            for (int dy = 0; dy < h; dy++)
            {
                int rowOff = (band.Y + dy) * imgWidth + band.X;
                long sum = 0;
                for (int dx = 0; dx < band.Width; dx++)
                    sum += gradXBytes[rowOff + dx];
                rawE[dy] = sum / (double)band.Width;
            }

            // 5 行滑动平均，抑制 1-2px 横向水印线尖峰，同时保留条码主体平台
            double[] smooth = new double[h];
            for (int dy = 0; dy < h; dy++)
            {
                int y0 = Math.Max(0, dy - 2);
                int y1 = Math.Min(h - 1, dy + 2);
                double sum = 0;
                for (int k = y0; k <= y1; k++) sum += rawE[k];
                smooth[dy] = sum / (y1 - y0 + 1);
                if (smooth[dy] > maxE) maxE = smooth[dy];
            }

            if (maxE < 12.0)
                return subBands;

            double thr = Math.Max(12.0, maxE * 0.35);
            int segStart = -1;
            for (int dy = 0; dy < h; dy++)
            {
                if (smooth[dy] >= thr)
                {
                    if (segStart < 0) segStart = dy;
                }
                else if (segStart >= 0)
                {
                    AddTrimmedSubBand(subBands, band, segStart, dy - 1);
                    segStart = -1;
                }
            }
            if (segStart >= 0)
                AddTrimmedSubBand(subBands, band, segStart, h - 1);

            return subBands;
        }

        private static void AddTrimmedSubBand(List<Rect> list, Rect band, int relStart, int relEnd)
        {
            // 5 行平滑会向两侧各扩宽 2px，向内收紧 2px 恢复真实边界
            int s = relStart + 2;
            int e = relEnd - 2;
            if (e - s + 1 >= 10)
            {
                list.Add(new Rect(band.X, band.Y + s, band.Width, e - s + 1));
            }
        }

        /// <summary>
        /// 更高效的实现方式（适用于单通道二值图像）
        /// </summary>
        public static Mat RemoveBlackBorderFast(Mat binaryMat, byte threshold = 0, byte set = 255)
        {
            if (binaryMat.Empty() || binaryMat.Channels() != 1)
                return binaryMat.Clone();

            Mat result = binaryMat.Clone();
            int height = result.Rows;
            int width = result.Cols;

            bool[,] visited = new bool[height, width];
            var queue = new Queue<Point>();

            // 将所有边框上的黑色像素加入队列
            for (int x = 0; x < width; x++)
            {
                if (result.At<byte>(0, x) <= threshold && !visited[0, x])
                {
                    queue.Enqueue(new Point(x, 0));
                    visited[0, x] = true;
                }

                if (result.At<byte>(height - 1, x) <= threshold && !visited[height - 1, x])
                {
                    queue.Enqueue(new Point(x, height - 1));
                    visited[height - 1, x] = true;
                }
            }

            for (int y = 0; y < height; y++)
            {
                if (result.At<byte>(y, 0) <= threshold && !visited[y, 0])
                {
                    queue.Enqueue(new Point(0, y));
                    visited[y, 0] = true;
                }

                if (result.At<byte>(y, width - 1) <= threshold && !visited[y, width - 1])
                {
                    queue.Enqueue(new Point(width - 1, y));
                    visited[y, width - 1] = true;
                }
            }

            // 8方向邻域（包括对角线）
            Point[] directions = new Point[]
            {
                new Point(-1, -1), new Point(0, -1), new Point(1, -1),
                new Point(-1, 0), new Point(1, 0),
                new Point(-1, 1), new Point(0, 1), new Point(1, 1)
            };

            int fillCount = 0;
            while (queue.Count > 0)
            {
                Point current = queue.Dequeue();
                result.Set<byte>(current.Y, current.X, set);
                fillCount++;

                foreach (var dir in directions)
                {
                    int nx = current.X + dir.X;
                    int ny = current.Y + dir.Y;

                    if (nx >= 0 && nx < width && ny >= 0 && ny < height)
                    {
                        if (result.At<byte>(ny, nx) <= threshold && !visited[ny, nx])
                        {
                            visited[ny, nx] = true;
                            queue.Enqueue(new Point(nx, ny));
                        }
                    }
                }
            }

            return result;
        }

        public static List<Rect> DetectBarcodesInRoi(Mat roi, string label, Rect roiOffset, bool debug)
        {
            if (roi == null || roi.Empty())
                return new List<Rect>();

            if (roi.Channels() == 1)
                return LocateBarcodeBands(roi, debug);

            using (Mat gray = new Mat())
            {
                var code = roi.Channels() == 4
                    ? ColorConversionCodes.BGRA2GRAY
                    : ColorConversionCodes.BGR2GRAY;
                Cv2.CvtColor(roi, gray, code);
                var found = LocateBarcodeBands(gray, debug);
                if (debug)
                    Console.WriteLine($"    {label} located bands: {found.Count}");
                return found;
            }
        }
    }
}