using OpenCvSharp;
using screen_file_transmit;
using System;

namespace qr_codec_test
{
    /// <summary>
    /// 诊断：按已知 4x6 网格几何裁剪 24 个 cell，逐个调用 TryDecodeDataMatrix
    /// （内含 TryGridResampleDecode 重采样回退），统计成功/失败。
    /// 仅诊断用，不修改任何解码逻辑。
    /// </summary>
    internal class ProbeCellGrid
    {
        public static void Run(string path)
        {
            Console.WriteLine("[CELLGRID] " + System.IO.Path.GetFileName(path));
            using (Mat raw = Cv2.ImRead(path, ImreadModes.Color))
            {
                // 与 --qrd 输出一致的 4x6 网格（x: 6 列, y: 4 行, cell≈280px）
                int[] xs = { 68, 354, 639, 924, 1209, 1494 };
                int[] ys = { 24, 309, 595, 881 };
                int cw = 280, ch = 280;

                int ok = 0, fail = 0;
                for (int row = 0; row < ys.Length; row++)
                {
                    for (int col = 0; col < xs.Length; col++)
                    {
                        int pad = Math.Max(8, cw / 20);
                        int x = Math.Max(0, xs[col] - pad), y = Math.Max(0, ys[row] - pad);
                        int w = Math.Min(raw.Width - x, cw + 2 * pad), h = Math.Min(raw.Height - y, ch + 2 * pad);
                        string status;
                        using (Mat roi = new Mat(raw, new Rect(x, y, w, h)))
                        {
                            var txt = ImageDecoder.TryDecodeDataMatrix(roi, false);
                            if (txt == null) { status = "FAIL"; fail++; }
                            else
                            {
                                ok++;
                                string head = txt.Length > 24 ? txt.Substring(0, 24) : txt;
                                status = $"OK len={txt.Length} head=\"{head}\"";
                            }
                        }
                        Console.WriteLine($"[CELLGRID] ({row},{col}) rect=({xs[col]},{ys[row]},{cw}x{ch}) pad={pad} -> {status}");
                    }
                }
                Console.WriteLine($"[CELLGRID] summary ok={ok} fail={fail} total={ok + fail}");
            }
        }
    }
}
