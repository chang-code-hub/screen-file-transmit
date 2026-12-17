using OpenCvSharp;
using screen_file_transmit;
using System;
using System.IO;
using ZXing;

namespace qr_codec_test
{
    /// <summary>
    /// 诊断左右两侧 Code128 条码的检测/解码情况（元数据条码位于左侧）。
    /// 输出：各候选 rect、直接解码结果、padding 后解码结果，并保存 ROI 裁图（原图 + 4x + 二值 4x）。
    /// </summary>
    internal class ProbeBarcodeSide
    {
        public static void Run(string path)
        {
            Console.WriteLine("[SIDE] " + Path.GetFileName(path));
            using (Mat raw = Cv2.ImRead(path, ImreadModes.Color))
            {
                Console.WriteLine("[SIDE] size=" + raw.Width + "x" + raw.Height);
                string outDir = Path.Combine(Path.GetDirectoryName(path), "_probe");
                Directory.CreateDirectory(outDir);
                string stem = Path.GetFileNameWithoutExtension(path);

                foreach (bool left in new[] { true, false })
                {
                    string side = left ? "LEFT" : "RIGHT";
                    using (Mat img = ImageDecoder.StretchSideRegion(raw, left))
                    using (Mat rotated = new Mat())
                    {
                        Cv2.Rotate(img, rotated, RotateFlags.Rotate90Counterclockwise);
                        Console.WriteLine($"[{side}] cropped/stretched={img.Width}x{img.Height} rotated={rotated.Width}x{rotated.Height}");

                        var offset = new OpenCvSharp.Rect(0, 0, rotated.Width, rotated.Height);
                        var found = ImageDecoder.DetectBarcodesInRoi(rotated, left ? "Left" : "Right", offset, false);
                        Console.WriteLine($"[{side}] detected rects={found.Count}");

                        int i = 0;
                        foreach (var r in found)
                        {
                            Console.WriteLine($"[{side}] rect[{i}] = ({r.X},{r.Y}) {r.Width}x{r.Height}");
                            using (Mat roi = new Mat(rotated, r))
                            {
                                // 保存裁图便于人工查看
                                Cv2.ImWrite(Path.Combine(outDir, $"{stem}_{side}_roi_{i}_{r.Width}x{r.Height}.png"), roi);
                                using (Mat big = new Mat())
                                {
                                    Cv2.Resize(roi, big, new Size(0, 0), 4, 4, InterpolationFlags.Nearest);
                                    Cv2.ImWrite(Path.Combine(outDir, $"{stem}_{side}_roi_{i}_4x.png"), big);
                                }
                                using (Mat bin = new Mat())
                                using (Mat big = new Mat())
                                {
                                    Cv2.CvtColor(roi, bin, ColorConversionCodes.BGR2GRAY);
                                    Cv2.Threshold(bin, bin, 128, 255, ThresholdTypes.Binary);
                                    Cv2.Resize(bin, big, new Size(0, 0), 4, 4, InterpolationFlags.Nearest);
                                    Cv2.ImWrite(Path.Combine(outDir, $"{stem}_{side}_roi_{i}_4x_bin.png"), big);
                                }

                                Console.WriteLine($"[{side}] rect[{i}] decode = " + DecodeText(roi));

                                // 同一 ROI 带 padding 再解一次，看扩大范围能否解出
                                int pad = 60;
                                int px = Math.Max(0, r.X - pad), py = Math.Max(0, r.Y - pad);
                                int pw = Math.Min(rotated.Width - px, r.Width + 2 * pad);
                                int ph = Math.Min(rotated.Height - py, r.Height + 2 * pad);
                                using (Mat padded = new Mat(rotated, new OpenCvSharp.Rect(px, py, pw, ph)))
                                {
                                    Console.WriteLine($"[{side}] rect[{i}] padded({pw}x{ph}) decode = " + DecodeText(padded));
                                }
                            }
                            i++;
                        }
                    }
                }
            }
        }

        private static string DecodeText(Mat mat)
        {
            var reader = new BarcodeReader();
            reader.Options.TryHarder = true;
            reader.Options.PossibleFormats = new[] { BarcodeFormat.CODE_128 };
            using (var bmp = OpenCvSharp.Extensions.BitmapConverter.ToBitmap(mat))
            {
                var dr = reader.Decode(bmp);
                return dr == null ? "NULL" : "\"" + dr.Text + "\"";
            }
        }
    }
}
