using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskDock.Services
{
    /// <summary>
    /// 图标提取：用 Shell 的 IShellItemImageFactory 拿 256px 大图标（.lnk 会自动解析到目标），
    /// 首次提取后落盘成 PNG，并在内存里缓存 BitmapSource。
    /// 之后所有的重排、缩放都只是复用已冻结的位图 —— 几乎零开销。
    /// </summary>
    internal static class IconService
    {
        private const int MaxSize = 256;

        /// <summary>圆角烘焙的产物换了就要换版本号，否则会去读旧的无圆角缓存。</summary>
        private const string CacheVersion = "v2|";

        /// <summary>图标圆角比例，和画法里的 22% 保持一致。</summary>
        private const double CornerRatio = 0.22;

        private static readonly Dictionary<string, ImageSource> Memory =
            new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 每个图标最多留几档尺寸的位图。
        ///
        /// 取图尺寸是「显示像素」而不是固定档位，所以拖动图标大小滑块时，
        /// 每变 4px 就是一个新 key。不设上限的话，一张 40 图标的收纳区
        /// 拖一遍滑块（36→128）就会在进程里留下几十张位图、几十 MB，而且永不释放。
        /// 留最近 2 档足够：正常情况所有图标同尺寸只占 1 档；
        /// 两个收纳区图标大小不同也只占 2 档。
        /// </summary>
        private const int MaxSizesPerPath = 2;

        /// <summary>pathKey → 该图标缓存过的 key，按「最近用过」排序。</summary>
        private static readonly Dictionary<string, List<string>> SizesByPath =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        private static readonly object Gate = new object();

        /// <summary>
        /// 取图尺寸 = 「这一屏要显示多少设备像素」，不做档位归整。
        ///
        /// 两条经验都是实测换来的：
        /// 1) 一律按 256 取时，一个 44px 的图标躺着 0.5MB，几十个图标就是十几 MB；
        /// 2) 光按档位（48/64/96/256）归整还不够 —— 归整后仍有缩放差，
        ///    软件渲染下 WPF 会为每个 Image 元素留一份重采样后的中间位图，
        ///    40 个图标实测多占 10MB 以上。尺寸做 1:1，这一层就完全不存在了。
        /// </summary>
        public static int BucketFor(int pixelSize)
        {
            if (pixelSize <= 0) return 64;
            if (pixelSize < 16) return 16;
            if (pixelSize > MaxSize) return MaxSize;
            return pixelSize;
        }

        /// <param name="pixelSize">实际要显示的设备像素边长（DIP × DPI 缩放）。</param>
        public static ImageSource Get(string path, int pixelSize)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            int bucket = BucketFor(pixelSize);
            string pathKey = MemoryKey(path);
            string key = CacheVersion + pathKey + "|" + bucket;

            lock (Gate)
            {
                if (Memory.TryGetValue(key, out var cached))
                {
                    RememberSize(pathKey, key);
                    return cached;
                }

                ImageSource img = LoadFromCacheFile(key) ?? ExtractAndCache(path, key, bucket);
                Memory[key] = img;
                RememberSize(pathKey, key);
                return img;
            }
        }

        /// <summary>
        /// 同一个图标只保留最近两档尺寸的位图，多出来的从字典里摘掉。
        /// 位图都是冻结的 BitmapSource，摘掉引用后交给 GC 回收，不需要手动释放。
        /// </summary>
        private static void RememberSize(string pathKey, string key)
        {
            if (!SizesByPath.TryGetValue(pathKey, out var sizes))
            {
                sizes = new List<string>(MaxSizesPerPath + 1);
                SizesByPath[pathKey] = sizes;
            }

            sizes.Remove(key);      // 挪到末尾 = 标记为最近用过
            sizes.Add(key);

            while (sizes.Count > MaxSizesPerPath)
            {
                Memory.Remove(sizes[0]);
                sizes.RemoveAt(0);
            }
        }

        public static void ClearMemory()
        {
            lock (Gate)
            {
                Memory.Clear();
                SizesByPath.Clear();
            }
        }

        /// <summary>
        /// 清理图标缓存目录里的陈旧文件。
        ///
        /// 缓存文件名 = 路径 + 文件时间戳 + 取图尺寸的哈希，所以尺寸一变就是新文件。
        /// 反复调图标大小会积累几千个 PNG。这里只在文件数明显超标时，
        /// 按「最久没写过」删掉最老的一批，只动 %LOCALAPPDATA%\ZhuoNa\icons 下
        /// 自己生成的 .png，别的地方一概不碰。删错了代价只是下次重新取一次图。
        /// </summary>
        public static void PruneDisk(int maxFiles = 400)
        {
            try
            {
                var dir = new DirectoryInfo(AppPaths.IconDir);
                var files = dir.GetFiles("*.png");
                if (files.Length <= maxFiles * 3 / 2) return;

                var stale = new List<FileInfo>(files);
                stale.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

                int remove = files.Length - maxFiles;
                for (int i = 0; i < remove; i++)
                {
                    try { stale[i].Delete(); } catch { }
                }
                Diag.Log("icon cache pruned: -" + remove + " (kept " + maxFiles + ")");
            }
            catch { }
        }

        private static string MemoryKey(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                long ticks = 0;
                if (File.Exists(full)) ticks = File.GetLastWriteTimeUtc(full).Ticks;
                return full.ToLowerInvariant() + "|" + ticks;
            }
            catch
            {
                return path.ToLowerInvariant() + "|0";
            }
        }

        private static string HashOf(string text)
        {
            using var md5 = MD5.Create();
            byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(text));
            var sb = new StringBuilder();
            for (int i = 0; i < 10; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        private static ImageSource LoadFromCacheFile(string key)
        {
            try
            {
                string file = Path.Combine(AppPaths.IconDir, HashOf(key) + ".png");
                if (!File.Exists(file)) return null;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource = new Uri(file);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private static ImageSource ExtractAndCache(string path, string key, int size)
        {
            IntPtr hbm = IntPtr.Zero;
            string cacheFile = Path.Combine(AppPaths.IconDir, HashOf(key) + ".png");
            try
            {
                if (!TryGetShellBitmap(path, size, out hbm) || hbm == IntPtr.Zero) return null;

                var src = Imaging.CreateBitmapSourceFromHBitmap(
                    hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();

                // shell 常常不管你要多大都甩 256px 的图过来（系统图标缓存本来就只有几档），
                // 这里一律结算到请求尺寸：TransformedBitmap 是懒求值的，直接交给 WPF 会连
                // 源位图一起拖在内存里，所以外面套一层 CachedBitmap 立刻生成像素。
                var result = RoundCorners(ToTargetSize(src, size));

                try
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(result));
                    using var fs = File.Create(cacheFile);
                    encoder.Save(fs);
                }
                catch
                {
                    // 缓存写失败不影响显示
                }

                return result;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hbm != IntPtr.Zero) DeleteObject(hbm);
            }
        }

        /// <summary>大于目标尺寸 1.5 倍才缩，避免把清晰的小图再糊一遍。</summary>
        private static BitmapSource ToTargetSize(BitmapSource src, int size)
        {
            int w = src.PixelWidth, h = src.PixelHeight;
            if (w <= 0 || h <= 0) return src;
            if (Math.Max(w, h) <= size * 3 / 2) return src;

            double k = Math.Min((double)size / w, (double)size / h);
            var scaled = new TransformedBitmap(src, new ScaleTransform(k, k));
            var baked = new CachedBitmap(scaled, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            baked.Freeze();
            return baked;
        }

        /// <summary>
        /// 把 22% 圆角烘焙进 alpha 通道。
        ///
        /// 桌面上就只剩一张「本来就带圆角的图」，Image 不用再挂 Clip —— 每个几何裁剪
        /// 在软件渲染下都会单独留一份遮罩表面，40 个图标实测多占 4MB 以上。
        /// 边缘留 1px 过渡带做抗锯齿，看起来和原来的几何裁剪一样。
        /// </summary>
        private static BitmapSource RoundCorners(BitmapSource src)
        {
            int w = src.PixelWidth, h = src.PixelHeight;
            if (w < 8 || h < 8) return src;

            try
            {
                BitmapSource flat = src.Format == PixelFormats.Bgra32
                    ? src
                    : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);

                int stride = w * 4;
                byte[] px = new byte[stride * h];
                flat.CopyPixels(px, stride, 0);

                double r = Math.Min(w, h) * CornerRatio;

                for (int y = 0; y < h; y++)
                {
                    double cy = y + 0.5;
                    double dy = 0;
                    if (cy < r) dy = r - cy;
                    else if (cy > h - r) dy = cy - (h - r);
                    if (dy == 0) continue;           // 这一行完全不在圆角区

                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        double cx = x + 0.5;
                        double dx = 0;
                        if (cx < r) dx = r - cx;
                        else if (cx > w - r) dx = cx - (w - r);
                        if (dx == 0) continue;

                        double cover = r - Math.Sqrt(dx * dx + dy * dy) + 0.5;
                        if (cover >= 1) continue;
                        if (cover < 0) cover = 0;

                        int i = row + x * 4 + 3;
                        px[i] = (byte)(px[i] * cover);
                    }
                }

                var wb = new WriteableBitmap(w, h, src.DpiX, src.DpiY, PixelFormats.Bgra32, null);
                wb.WritePixels(new Int32Rect(0, 0, w, h), px, stride, 0);
                wb.Freeze();
                return wb;
            }
            catch
            {
                return src;
            }
        }

        private static bool TryGetShellBitmap(string path, int size, out IntPtr hbm)
        {
            hbm = IntPtr.Zero;
            try
            {
                Guid iid = typeof(IShellItemImageFactory).GUID;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out object item);
                if (item is not IShellItemImageFactory factory) return false;

                int hr = factory.GetImage(new SIZE { cx = size, cy = size },
                    SIIGBF.ICONONLY | SIIGBF.BIGGERSIZEOK, out hbm);
                return hr == 0 && hbm != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        // ---------------- interop ----------------

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(
            string pszPath, IntPtr pbc, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppv);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [Flags]
        private enum SIIGBF
        {
            RESIZETOFIT = 0x00,
            BIGGERSIZEOK = 0x01,
            MEMORYONLY = 0x02,
            ICONONLY = 0x04,
            THUMBNAILONLY = 0x08,
            INCACHEONLY = 0x10
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx, cy; }

        [ComImport]
        [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
        }
    }
}
