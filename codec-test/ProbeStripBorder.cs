using OpenCvSharp;
using screen_file_transmit;
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace qr_codec_test
{
    /// <summary>
    /// 验证选区截图的红框裁边逻辑：
    /// 把 StripBorder(2) 应用到 samples 上，检查裁完四周是否还有红色残留。
    /// 用法：--stripborder <png> [更多png...]
    /// </summary>
    internal class ProbeStripBorder
    {
        public static void Run(string[] paths)
        {
            Console.WriteLine("=== StripBorder 探针 ===");
            Console.WriteLine("BorderThicknessPx = " + SelectionBorderWindow.BorderThicknessPx);
            foreach (string path in paths)
            {
                Console.WriteLine("\n[STRIP] " + Path.GetFileName(path));
                using (Bitmap raw = new Bitmap(path))
                {
                    Console.WriteLine("  原图  = " + raw.Width + "x" + raw.Height);
                    int before = CountBorderRed(raw);
                    Console.WriteLine("  裁前四周红色像素 = " + before);

                    using (Bitmap cropped = InvokeStripBorder(new Bitmap(raw)))
                    {
                        Console.WriteLine("  裁后  = " + cropped.Width + "x" + cropped.Height);
                        int after = CountBorderRed(cropped);
                        Console.WriteLine("  裁后四周红色像素 = " + after + (after == 0 ? "  (OK 无残留)" : "  (FAIL 仍有红框)"));

                        string outDir = Path.Combine(Path.GetDirectoryName(path), "_probe");
                        Directory.CreateDirectory(outDir);
                        string stem = Path.GetFileNameWithoutExtension(path);
                        string outPath = Path.Combine(outDir, stem + "_stripped.png");
                        cropped.Save(outPath, ImageFormat.Png);
                        Console.WriteLine("  已保存 = " + outPath);
                    }
                }
            }
        }

        /// <summary>
        /// ScreenCaptureHelper 是 internal，codec-test 无法直接引用，
        /// 反射调用其 StripBorder，保证测的是接收端真实在用的那段代码。
        /// </summary>
        private static Bitmap InvokeStripBorder(Bitmap source)
        {
            var method = typeof(ImageDecoder).Assembly
                .GetType("screen_file_transmit.ScreenCaptureHelper")
                .GetMethod("StripBorder", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            return (Bitmap)method.Invoke(null, new object[] { source, SelectionBorderWindow.BorderThicknessPx });
        }

        /// <summary>统计四周边缘 16px 带宽内的红色像素数。</summary>
        private static int CountBorderRed(Bitmap bmp)
        {
            const int band = 16;
            int count = 0;
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride;
                byte[] buf = new byte[stride * bmp.Height];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                for (int y = 0; y < bmp.Height; y++)
                {
                    bool inBandY = y < band || y >= bmp.Height - band;
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        if (!(inBandY || x < band || x >= bmp.Width - band)) continue;
                        int i = y * stride + x * 4;
                        int b = buf[i], g = buf[i + 1], r = buf[i + 2];
                        if (r > 140 && g < 110 && b < 110 && r - g > 60)
                            count++;
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return count;
        }
    }
}
