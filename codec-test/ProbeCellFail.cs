using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using ZXing;
using ZXing.Common;
using ZXing.Datamatrix;

namespace qr_codec_test
{
    /// <summary>
    /// 诊断单个 DataMatrix 单元格解码失败的原因：
    /// 打印 ASCII 结构图 + 每种预处理下 ZXing 抛出的异常类型。
    /// 用法: --cellfail <image> <x> <y> <w> <h>
    /// </summary>
    internal class ProbeCellFail
    {
        public static void Run(string path, int x, int y, int w, int h)
        {
            Console.WriteLine("[CELLFAIL] " + path);
            using (Mat raw = Cv2.ImRead(path, ImreadModes.Color))
            {
                if (raw.Empty()) { Console.WriteLine("[CELLFAIL] cannot load image"); return; }

                foreach (int pad in new[] { 0, 16, 48 })
                {
                    int cx = Math.Max(0, x - pad), cy = Math.Max(0, y - pad);
                    int cw = Math.Min(raw.Width - cx, w + 2 * pad);
                    int ch = Math.Min(raw.Height - cy, h + 2 * pad);
                    using (Mat roi = new Mat(raw, new OpenCvSharp.Rect(cx, cy, cw, ch)))
                    {
                        Console.WriteLine($"[CELLFAIL] === pad={pad} rect=({cx},{cy},{cw}x{ch}) ===");
                        if (pad == 0) PrintAscii(roi);

                        // 策略 0: 直接灰度
                        TryOne(roi, "raw-gray", false);
                        // 策略 1: OTSU
                        TryOne(roi, "otsu", true);
                    }
                }
            }
        }

        private static void TryOne(Mat roi, string label, bool otsu)
        {
            using (Mat gray = new Mat())
            {
                if (roi.Channels() == 3) Cv2.CvtColor(roi, gray, ColorConversionCodes.BGR2GRAY);
                else roi.CopyTo(gray);

                Mat baseMat = gray;
                if (otsu)
                {
                    baseMat = new Mat();
                    Cv2.Threshold(gray, baseMat, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                }

                // 额外模式: 精确暗区 bbox 裁剪（去掉静区/边距）
                Mat exactMat = null;
                try
                {
                    using (Mat bin = new Mat())
                    {
                        Cv2.Threshold(gray, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                        using (Mat pts = new Mat())
                        {
                            Cv2.FindNonZero(bin, pts);
                            var bbox = Cv2.BoundingRect(pts);
                            Console.WriteLine($"[CELLFAIL]   darkbbox=({bbox.X},{bbox.Y},{bbox.Width}x{bbox.Height})");
                            exactMat = new Mat(gray, bbox);
                        }
                    }
                }
                catch (Exception ex) { Console.WriteLine($"[CELLFAIL]   bbox fail: {ex.Message}"); }

                var modeList = new List<(string mode, Mat src)>
                {
                    ("normal", baseMat),
                    ("pure", baseMat),
                    ("x2nearest", baseMat),
                };
                if (exactMat != null)
                {
                    modeList.Add(("exact-normal", exactMat));
                    modeList.Add(("exact-pure", exactMat));
                    modeList.Add(("exact-x2", exactMat));
                }

                foreach (var (mode, srcMat) in modeList)
                {
                    Mat processed = srcMat;
                    bool ownProcessed = false;
                    if (mode == "x2nearest" || mode == "exact-x2")
                    {
                        processed = new Mat();
                        Cv2.Resize(srcMat, processed, new Size(), 2, 2, InterpolationFlags.Nearest);
                        ownProcessed = true;
                    }
                    try
                    {
                        byte[] lum = new byte[processed.Width * processed.Height];
                        Marshal.Copy(processed.Data, lum, 0, lum.Length);
                        var source = new RGBLuminanceSource(lum, processed.Width, processed.Height,
                            RGBLuminanceSource.BitmapFormat.Gray8);
                        var binary = new BinaryBitmap(new HybridBinarizer(source));
                        var hints = new Dictionary<DecodeHintType, object>
                        {
                            { DecodeHintType.CHARACTER_SET, "ISO-8859-1" },
                            { DecodeHintType.TRY_HARDER, true }
                        };
                        if (mode == "pure" || mode == "exact-pure") hints[DecodeHintType.PURE_BARCODE] = true;
                        var reader = new DataMatrixReader();
                        var result = reader.decode(binary, hints);
                        if (result == null)
                        {
                            Console.WriteLine($"[CELLFAIL]   {label}/{mode}: decode returned NULL");
                        }
                        else
                        {
                            string txt = result.Text;
                            Console.WriteLine($"[CELLFAIL]   {label}/{mode}: OK format={result.BarcodeFormat} " +
                                $"text={(txt == null ? "<null>" : txt.Length.ToString())} " +
                                $"raw={(result.RawBytes == null ? "<null>" : result.RawBytes.Length.ToString())}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[CELLFAIL]   {label}/{mode}: {ex.GetType().Name}: {ex.Message}");
                    }
                    finally
                    {
                        if (ownProcessed) processed.Dispose();
                    }
                }

                if (exactMat != null) exactMat.Dispose();
                if (!ReferenceEquals(baseMat, gray)) baseMat.Dispose();
            }
        }

        private static void PrintAscii(Mat roi)
        {
            const int cols = 64;
            int rows = Math.Max(1, cols * roi.Height / Math.Max(1, roi.Width) / 2);
            using (Mat gray = new Mat())
            {
                if (roi.Channels() == 3) Cv2.CvtColor(roi, gray, ColorConversionCodes.BGR2GRAY);
                else roi.CopyTo(gray);
                using (Mat small = new Mat())
                {
                    Cv2.Resize(gray, small, new Size(cols, rows), 0, 0, InterpolationFlags.Area);
                    var sb = new StringBuilder();
                    for (int r = 0; r < rows; r++)
                    {
                        for (int c = 0; c < cols; c++)
                        {
                            byte v = small.At<byte>(r, c);
                            sb.Append(v < 85 ? '#' : v < 170 ? '+' : '.');
                        }
                        sb.AppendLine();
                    }
                    Console.WriteLine(sb.ToString());
                }
            }
        }
    }
}
