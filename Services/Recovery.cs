using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DeskDock.Services
{
    /// <summary>
    /// 崩溃兜底。只做一件事：把「收纳区」目录里的文件搬回桌面。
    ///
    /// 这条路径刻意**不读 docks.json、不建窗口、不抢单实例**。因为它的存在意义
    /// 就是「程序自己已经不正常了」——配置读不出来、界面画不出来、甚至双击 exe
    /// 只弹一句「已经在运行」。这时候唯一还靠得住的东西是磁盘上的文件本身。
    ///
    /// 两个入口共用这一份逻辑：
    ///   · ZhuoNa.exe --restore-all    程序还能跑，但界面 / 配置坏掉了
    ///   · 把收纳区的东西放回桌面.cmd   程序根本起不来，用户在资源管理器里双击脚本
    ///
    /// 铁律照旧：只搬不删。搬不动的留在原处，并把名字报给调用方，
    /// 让用户知道「没搬走的还在，不是丢了」。
    /// </summary>
    internal static class Recovery
    {
        /// <summary>脚本文件名。用中文动词短语，用户在资源管理器里一眼能认出来。</summary>
        public const string CmdFileName = "把收纳区的东西放回桌面.cmd";

        /// <summary>仓库里那份人话说明，不该被搬回桌面。</summary>
        private const string NoteName = "说明.txt";

        static Recovery()
        {
            // .NET Core 默认只带 UTF-8 / UTF-16，936（GBK）要显式注册。
            // 批处理文件必须用 GBK 写：cmd.exe 按控制台代码页逐行读脚本，
            // 存成 UTF-8 的话中文会变成乱码（而且第一行 chcp 本身也可能是乱码）。
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        }

        private static Encoding BatchEncoding
        {
            get
            {
                try { return Encoding.GetEncoding(936); }
                catch { return Encoding.UTF8; }   // 极端情况下宁可乱码，也不能抛
            }
        }

        /// <summary>把当前仓库里的东西全部搬回桌面。返回搬成功的个数。</summary>
        public static int RestoreAll(out List<string> stuck)
        {
            return RestoreAll(AppPaths.StoreDir, DockStore.DesktopDir(), out stuck);
        }

        /// <summary>
        /// 从指定仓库根目录往指定桌面目录搬。参数化是为了能拿临时目录跑测试 ——
        /// 真拿用户自己的收纳区试，测一次就得手动把东西摆回去。
        /// </summary>
        public static int RestoreAll(string storeRoot, string desktopDir, out List<string> stuck)
        {
            stuck = new List<string>();
            if (string.IsNullOrWhiteSpace(storeRoot) || !Directory.Exists(storeRoot)) return 0;
            if (string.IsNullOrWhiteSpace(desktopDir)) return 0;

            int done = 0;

            foreach (string dir in DockFolders(storeRoot))
            {
                string[] files;
                try { files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories); }
                catch { continue; }

                foreach (string file in files)
                {
                    if (string.Equals(Path.GetFileName(file), NoteName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // 落点统一用桌面根目录：脚本不读配置，也就没有「原处」这个概念。
                    // 撞名规则、跨卷退化、资源管理器刷新都和程序内那条路走同一个方法。
                    if (DockStore.RestoreTo(file, desktopDir) != null) done++;
                    else stuck.Add(Path.GetFileName(file));
                }
            }

            Diag.Log("restore-all: " + done + " moved, " + stuck.Count + " stuck");
            return done;
        }

        private static IEnumerable<string> DockFolders(string storeRoot)
        {
            try { return Directory.GetDirectories(storeRoot); }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>
        /// 在用户选定的文件夹里写一份「一键找回」脚本，返回脚本路径。
        ///
        /// 为什么脚本里必须是 exe 的**绝对路径**：用户可能把它放在桌面、放在
        /// 自己的备份盘、放在任何地方，`%~dp0ZhuoNa.exe` 只有在和 exe 同目录时
        /// 才成立。代价是 exe 换位置后脚本会失效 —— 所以脚本里带了「找不到
        /// ZhuoNa.exe」的兜底提示，设置里也写明「换了地方重新生成一次」。
        /// </summary>
        public static string WriteCmd(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return null;
            Directory.CreateDirectory(dir);

            string path = Path.Combine(dir, CmdFileName);

            // 同名文件不是我们写的 → 让开，别覆盖用户自己的东西。
            if (File.Exists(path) && !IsOurScript(path))
                path = UniquePath(dir, CmdFileName);

            byte[] bytes = BatchEncoding.GetBytes(Script());
            File.WriteAllBytes(path, bytes);
            Diag.Log("recovery cmd -> " + path);
            return path;
        }

        /// <summary>
        /// 上次生成的那份脚本还在不在，在就返回它的路径。
        ///
        /// 「已生成」必须按磁盘上的文件算，不能只看偏好里记的目录 ——
        /// 用户可能把脚本挪走、删掉，或者连整个文件夹一起换了位置。
        /// 拿一个不存在的路径去告诉用户「你已经弄好了」，比不提示更糟。
        /// </summary>
        public static string AliveCmdPath()
        {
            string dir = Prefs.RecoveryCmdDir;
            if (string.IsNullOrWhiteSpace(dir)) return null;

            string path = Path.Combine(dir, CmdFileName);
            return File.Exists(path) ? path : null;
        }

        /// <summary>
        /// 脚本还在、但里面记的 exe 路径已经不对了（程序被挪走 / 换了个副本）。
        ///
        /// 这是最容易被忽略的一种失效：文件安安静静躺在那儿，看起来一切正常，
        /// 等到程序真崩了、用户双击它，才发现它只会说一句「找不到 ZhuoNa.exe」。
        /// 所以设置里那张卡会因此重新亮起来。
        ///
        /// 老版本生成的脚本里没有标记行，判断不了 —— 返回 false，不去猜。
        /// </summary>
        public static bool CmdIsStale()
        {
            string path = AliveCmdPath();
            if (path == null) return false;

            try
            {
                string text = BatchEncoding.GetString(File.ReadAllBytes(path));
                const string tag = "DESKDOCK-EXE=";

                int at = text.IndexOf(tag, StringComparison.Ordinal);
                if (at < 0) return false;

                int start = at + tag.Length;
                int end = text.IndexOfAny(new[] { '\r', '\n' }, start);
                string saved = (end < 0 ? text.Substring(start) : text.Substring(start, end - start)).Trim();

                return !string.Equals(saved, TagSafe(AppBuild.ExePath), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 写进 rem 行的路径要先「消毒」：cmd 对 rem 行里的 &amp; | &lt; &gt; ^ 仍然会
        /// 当分隔符处理，一条注释能把后半截路径当命令跑出去。路径里有这些字符时
        /// 换成下划线 —— 比对时两边都消毒，所以「换没换地方」照样判断得出来。
        /// </summary>
        private static string TagSafe(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";

            var sb = new StringBuilder(path.Length);
            foreach (char c in path)
                sb.Append("&|<>^%\"".IndexOf(c) >= 0 ? '_' : c);
            return sb.ToString();
        }

        private static bool IsOurScript(string path)        {
            try
            {
                string text = BatchEncoding.GetString(File.ReadAllBytes(path));
                return text.IndexOf("--restore-all", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static string UniquePath(string dir, string fileName)
        {
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            for (int i = 2; i < 100; i++)
            {
                string candidate = Path.Combine(dir, stem + " (" + i + ")" + ext);
                if (!File.Exists(candidate)) return candidate;
            }
            return Path.Combine(dir, stem + " " + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
        }

        private static string ExePath() => AppBuild.ExePath;

        /// <summary>脚本正文。只用 ASCII 标点，避开 cmd 会吃掉或转义的字符。</summary>
        private static string Script()
        {
            string exe = ExePath();

            var sb = new StringBuilder();
            sb.Append("@echo off\r\n");
            // 给程序自己看的记号：里面记着生成这份脚本时 exe 在哪。
            // 程序挪了位置，设置里就能靠它发现「这份脚本已经指不到我了」，
            // 而不是等出事那天用户双击它才发现。cmd 会忽略这行。
            sb.Append("rem DESKDOCK-EXE=").Append(TagSafe(exe)).Append("\r\n");
            sb.Append("title 把收纳区的东西放回桌面\r\n");
            sb.Append("setlocal\r\n");
            sb.Append("echo.\r\n");
            sb.Append("echo   ZhuoNa - 把收纳区的东西放回桌面\r\n");
            sb.Append("echo   ----------------------------------------\r\n");
            sb.Append("echo   这个脚本会把收纳区里的东西全部搬回桌面。\r\n");
            sb.Append("echo   不会删除任何文件；遇到重名会自动加 (2)。\r\n");
            sb.Append("echo.\r\n");
            sb.Append("echo   建议先完全退出 ZhuoNa（右下角托盘图标 - 退出），\r\n");
            sb.Append("echo   搬完再重新打开它。\r\n");
            sb.Append("echo.\r\n");
            sb.Append("\r\n");
            sb.Append("if not exist \"").Append(exe).Append("\" goto noexe\r\n");
            sb.Append("\r\n");
            sb.Append("pause\r\n");
            sb.Append("\"").Append(exe).Append("\" --restore-all\r\n");
            sb.Append("echo.\r\n");
            sb.Append("pause\r\n");
            sb.Append("exit /b 0\r\n");
            sb.Append("\r\n");
            sb.Append(":noexe\r\n");
            sb.Append("echo   找不到 ZhuoNa.exe：\r\n");
            sb.Append("echo     ").Append(exe).Append("\r\n");
            sb.Append("echo.\r\n");
            sb.Append("echo   程序被移动或删除过？那就手动把下面这个文件夹里的东西\r\n");
            sb.Append("echo   剪切到桌面，效果完全一样：\r\n");
            sb.Append("echo     ").Append(AppPaths.StoreDir).Append("\r\n");
            sb.Append("echo.\r\n");
            sb.Append("pause\r\n");
            sb.Append("exit /b 1\r\n");

            return sb.ToString();
        }
    }
}
