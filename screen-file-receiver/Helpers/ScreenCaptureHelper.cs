using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace screen_file_transmit
{
    internal static class ScreenCaptureHelper
    {
        public static System.Windows.Media.Matrix GetDpiScale(System.Windows.Media.Visual visual)
        {
            //var source = PresentationSource.FromVisual(visual);
            //if (source?.CompositionTarget != null)
            //    return source.CompositionTarget.TransformToDevice;
            //return System.Windows.Media.Matrix.Identity;


            if (visual == null)
                return System.Windows.Media.Matrix.Identity;

            var source = PresentationSource.FromVisual(visual);

            if (source?.CompositionTarget != null)
                return source.CompositionTarget.TransformToDevice;

            return System.Windows.Media.Matrix.Identity;
        }

        public static System.Windows.Point LogicalToPhysical(System.Windows.Media.Visual visual, System.Windows.Point logicalPoint)
        {
            var matrix = GetDpiScale(visual);
            return matrix.Transform(logicalPoint);
        }

        public static System.Windows.Point PhysicalToLogical(System.Windows.Media.Visual visual, System.Windows.Point physicalPoint)
        {
            var matrix = GetDpiScale(visual);

            if (!matrix.HasInverse)
                return physicalPoint;

            matrix.Invert();

            return matrix.Transform(physicalPoint);
        
        }
        public static Bitmap CaptureWindow(IntPtr hwnd)
        {
            NativeMethods.GetWindowRect(hwnd, out var rc);
            int width = rc.Right - rc.Left;
            int height = rc.Bottom - rc.Top;

            if (width <= 0 || height <= 0)
                return null;

            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var gfx = Graphics.FromImage(bmp))
            {
                IntPtr hdcDest = gfx.GetHdc();
                IntPtr hdcSrc = NativeMethods.GetWindowDC(hwnd);

                bool ok = NativeMethods.PrintWindow(hwnd, hdcDest, NativeMethods.PW_RENDERFULLCONTENT);
                if (!ok)
                {
                    NativeMethods.BitBlt(hdcDest, 0, 0, width, height, hdcSrc, 0, 0, NativeMethods.SRCCOPY);
                }

                NativeMethods.ReleaseDC(hwnd, hdcSrc);
                gfx.ReleaseHdc(hdcDest);
            }
            return bmp;
        }

        public static Bitmap CaptureRegion(Rectangle rect)
        {
            if (rect.Width <= 0 || rect.Height <= 0)
                return null;

            var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
            using (var gfx = Graphics.FromImage(bmp))
            {
                gfx.CopyFromScreen(rect.Location, System.Drawing.Point.Empty, rect.Size);
            }
            return bmp;
        }

        /// <summary>
        /// 裁掉截图四周的选区红框。
        /// 红框是 SelectionBorderWindow 叠在选区上的 BorderElement，
        /// 线宽 SelectionBorderWindow.BorderThicknessPx，贴着截图边缘。
        /// 裁完后画面比选区小一圈，但不包含红框。
        /// </summary>
        /// <param name="source">原截图（不释放，调用方继续持有并负责释放）</param>
        /// <param name="borderPx">四周要裁掉的像素数</param>
        /// <returns>裁边后的图；裁不动时返回原图本身</returns>
        public static Bitmap StripBorder(Bitmap source, int borderPx)
        {
            return StripBorder(source, borderPx, borderPx, borderPx, borderPx);
        }

        /// <summary>
        /// 裁掉截图四周的选区红框。
        /// 红框是 SelectionBorderWindow 叠在选区上的 BorderElement，
        /// 线宽 SelectionBorderWindow.BorderThicknessPx，贴着截图边缘。
        /// 裁完后画面比选区小一圈，但不包含红框。
        /// 四边可分别指定：抓手 / 绿点所在的那一边按实际残留多裁几像素。
        /// </summary>
        /// <param name="source">原截图（不释放，调用方继续持有并负责释放）</param>
        /// <param name="leftPx">左边裁掉的像素数</param>
        /// <param name="topPx">上边裁掉的像素数</param>
        /// <param name="rightPx">右边裁掉的像素数</param>
        /// <param name="bottomPx">下边裁掉的像素数</param>
        /// <returns>裁边后的图；裁不动时返回原图本身</returns>
        public static Bitmap StripBorder(Bitmap source, int leftPx, int topPx, int rightPx, int bottomPx)
        {
            if (source == null ||
                leftPx < 0 || topPx < 0 ||
                rightPx < 0 || bottomPx < 0)
                return source;

            if (leftPx == 0 && topPx == 0 &&
                rightPx == 0 && bottomPx == 0)
                return source;

            // 四周各裁掉后剩余不足则整图不动
            if (source.Width <= leftPx + rightPx || source.Height <= topPx + bottomPx)
                return source;

            var rect = new Rectangle(leftPx, topPx,
                source.Width - leftPx - rightPx, source.Height - topPx - bottomPx);
            Bitmap cropped;
            try
            {
                cropped = source.Clone(rect, source.PixelFormat);
            }
            catch
            {
                return source;
            }

            // 不在这里 Dispose：调用方可能还持有 source（例如 CaptureSelection 里
            // bmp 会被 _lastCapture 一起持有），释放了会变成二次释放。
            return cropped;
        }

        /// <summary>
        /// 等待 WPF 透明叠层窗口完成布局、RenderThread 提交、UpdateLayeredWindow 消息处理及 DWM 合成，
        /// 确保隐藏/显示改动真正反映到桌面缓冲后再执行 CopyFromScreen 截屏。
        /// </summary>
        public static void FlushOverlayComposition(Window overlayWindow)
        {
            if (overlayWindow != null)
            {
                overlayWindow.UpdateLayout();

                // WPF 的 AllowsTransparency 窗口由后台 RenderThread 渲染后，
                // 投递窗口消息回 UI 线程执行 UpdateLayeredWindow；
                // 不能在提交前阻塞 UI 线程，必须通过 DispatcherFrame 泵出消息循环。
                var frame = new System.Windows.Threading.DispatcherFrame();
                int renderCount = 0;
                EventHandler onRendering = null;
                var timer = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Background,
                    overlayWindow.Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(100)
                };

                void Finish()
                {
                    timer.Stop();
                    if (onRendering != null)
                    {
                        System.Windows.Media.CompositionTarget.Rendering -= onRendering;
                        onRendering = null;
                    }
                    frame.Continue = false;
                }

                onRendering = (s, e) =>
                {
                    renderCount++;
                    if (renderCount >= 2)
                    {
                        System.Windows.Media.CompositionTarget.Rendering -= onRendering;
                        onRendering = null;
                        timer.Stop();
                        timer.Interval = TimeSpan.FromMilliseconds(20);
                        timer.Start();
                    }
                };

                timer.Tick += (s, e) => Finish();
                System.Windows.Media.CompositionTarget.Rendering += onRendering;
                timer.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
            }

            try
            {
                NativeMethods.DwmFlush();
            }
            catch
            {
                // ignore
            }
        }

        /// <summary>
        /// 截图裁切参数：按当前 DPI 换算红框物理像素宽度（含 1px 抗锯齿冗余）。
        /// 手柄与状态绿点已在截图前隐藏并等待 DWM 合成，无需再额外多裁或涂白。
        /// </summary>
        public static void GetCropBorders(out int left, out int top, out int right, out int bottom)
        {
            GetCropBorders(1.0, out left, out top, out right, out bottom);
        }

        /// <summary>
        /// 截图裁切参数：按当前 DPI 换算红框物理像素宽度（含 1px 抗锯齿冗余）。
        /// </summary>
        public static void GetCropBorders(double dpiScale, out int left, out int top, out int right, out int bottom)
        {
            double scale = dpiScale > 0 ? dpiScale : 1.0;
            int border = Math.Max(SelectionBorderWindow.BorderThicknessPx, (int)Math.Ceiling(2.0 * scale) + 1);
            left = border;
            top = border;
            right = border;
            bottom = border;
        }

        /// <summary>
        /// 仅在截图右上角画一个白色正方形遮住残留的状态绿点（BlinkDot），
        /// 不再对四条边整条补白色。
        /// </summary>
        /// <param name="source">裁完红框后的截图（不释放，调用方继续持有并负责释放）</param>
        /// <param name="dpiScale">当前屏幕 DPI 缩放比例（默认 1.0）</param>
        /// <returns>遮罩后的图；无需遮罩或参数非法时返回原图本身</returns>
        public static Bitmap MaskSelectionOverlay(Bitmap source, double dpiScale = 1.0)
        {
            if (source == null)
                return null;

            double scale = dpiScale > 0 ? dpiScale : 1.0;
            int dotReachPx = (int)Math.Ceiling((SelectionBorderWindow.DotSizeDip + SelectionBorderWindow.DotMarginDip) * scale) + 2;
            GetCropBorders(out _, out int cropTop, out int cropRight, out _);
            int squareSize = dotReachPx - Math.Min(cropTop, cropRight);

            if (squareSize <= 0 || source.Width <= squareSize || source.Height <= squareSize)
                return source;

            Bitmap masked;
            try
            {
                masked = new Bitmap(source.Width, source.Height, source.PixelFormat);
            }
            catch
            {
                return source;
            }

            // 用 DrawImage 而不是 DrawImageUnscaled：后者对带索引位图等格式
            // 会直接抛异常，失败时退回原图，不能把异常抛给调用方。
            try
            {
                using (var gfx = Graphics.FromImage(masked))
                {
                    gfx.DrawImage(source,
                        new Rectangle(0, 0, source.Width, source.Height),
                        0, 0, source.Width, source.Height,
                        GraphicsUnit.Pixel);

                    // 右上角用白色正方形把状态绿点遮住
                    gfx.FillRectangle(Brushes.White, source.Width - squareSize, 0, squareSize, squareSize);
                }
            }
            catch
            {
                masked.Dispose();
                return source;
            }

            return masked;
        }

        public static BitmapSource ToBitmapSource(Bitmap bitmap)
        {
            if (bitmap == null)
                return null;

            var hBitmap = bitmap.GetHbitmap();
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    System.Windows.Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                NativeMethods.DeleteObject(hBitmap);
            }
        }

        public static void SavePng(BitmapSource source, string filePath)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write))
            {
                encoder.Save(fs);
            }
        }

        public static string GetUniqueFilePath(string basePath)
        {
            if (!File.Exists(basePath))
                return basePath;

            string directory = Path.GetDirectoryName(basePath);
            string fileNameWithoutExt = Path.GetFileNameWithoutExtension(basePath);
            string extension = Path.GetExtension(basePath);
            int index = 1;
            string newPath;
            do
            {
                newPath = Path.Combine(directory, $"{fileNameWithoutExt}({index}){extension}");
                index++;
            } while (File.Exists(newPath));
            return newPath;
        }

        public static string SanitizeFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return fileName;

            var invalidChars = Path.GetInvalidFileNameChars();
            foreach (char c in invalidChars)
            {
                fileName = fileName.Replace(c, '_');
            }
            return fileName.Trim();
        }
    }
}
