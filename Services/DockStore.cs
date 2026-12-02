using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using DeskDock.Models;

namespace DeskDock.Services
{
    /// <summary>
    /// 收纳区的「实物仓」—— 把桌面上的东西真正搬进来。
    ///
    /// 语义定死成一句话：**拖进收纳区 = 从桌面移走，解散 = 放回桌面。**
    /// 之所以要真搬文件而不是记一条路径引用，是因为整理桌面这件事本身就要求
    /// 「桌面上不再有这个图标」。只记引用的话，用户一删桌面上的快捷方式，
    /// 收纳区里那条就变成死链 —— 那等于什么都没整理。
    ///
    /// 这里搬的是**原来那个文件本身**（.lnk / .url / 任意文件），
    /// 不复制、不新建、不改名（除非撞名），所以图标、双击行为、右键属性
    /// 和桌面上的那个完全一致。唯一的区别是它躺的文件夹换了地方。
    ///
    /// 三条边界，避免把不该动的东西搬走：
    ///   1) 只搬「真文件」。文件夹一律只引用 —— 桌面上的文件夹可能是几个 G 的工程目录；
    ///   2) 只搬「用户桌面」里的。程序目录里的 exe（记事本、计算器）绝不能搬；
    ///   3) 搬不动就算了。被占用 / 没权限时保留原来的引用，图标照样能用。
    ///
    /// 仓库位置：用户目录\ZhuoNa\收纳区\&lt;收纳区id&gt;\
    /// 不放 %APPDATA% 的原因见 AppPaths 里那段注释（会被清理软件当残留清掉）。
    /// 每个收纳区目录里放一份「说明.txt」，用户偶然点进来也知道这是什么、别删。
    /// </summary>
    internal static class DockStore
    {
        public static string RootDir => AppPaths.StoreDir;

        /// <summary>老版本的仓库位置。配置里可能还留着这里的路径，兼容一段时间。</summary>
        private static string LegacyRootDir => Path.Combine(AppPaths.LegacyDataDir, "store");

        private const string NoteName = "说明.txt";

        private const string NoteText =
            "【这不是临时文件，请不要用清理软件删除】\r\n" +
            "这个文件夹是 ZhuoNa 的「收纳区」实体仓库，名字前面的中文就是收纳区的名字。\r\n" +
            "\r\n" +
            "这个文件夹里放的是你拖进「收纳区」的东西，分两种：\r\n" +
            "\r\n" +
            "· 快捷方式 / 文件 —— 是从桌面「移」过来的（只改了位置，没复制也没删除），\r\n" +
            "  所以图标、双击行为、右键属性和原来一模一样。\r\n" +
            "· 指向文件夹的 .lnk —— 是 ZhuoNa 现造的快捷方式。原文件夹一直在原处，\r\n" +
            "  一个字节都没动过，这里只是多了一个入口。解散时它也会被放回桌面。\r\n" +
            "\r\n" +
            "ZhuoNa 不会删除你的任何文件，连它自己造的快捷方式也不删 ——\r\n" +
            "解散 = 把这里的东西全部搬回桌面，就这么一件事。\r\n" +
            "\r\n" +
            "拿回去的办法：\r\n" +
            "· 解散收纳区，文件会自动放回桌面（原来在哪个文件夹就回哪个文件夹）。\r\n" +
            "· 想现在就手动拿回去：把这里的东西剪切回桌面即可，效果一样。\r\n" +
            "· 请别整个删掉这个文件夹 —— 那等于把桌面上这些快捷方式真删了。\r\n" +
            "\r\n" +
            "这个说明文件只是提示，删掉它不影响使用。\r\n";

        /// <summary>某个收纳区的实物目录。第一次用到时才创建，顺带放一份说明。</summary>
        public static string DirFor(string dockId)
        {
            if (string.IsNullOrWhiteSpace(dockId)) return null;

            string dir = Path.Combine(RootDir, dockId);
            Directory.CreateDirectory(dir);
            EnsureNote(dir);
            return dir;
        }

        /// <summary>
        /// 新建收纳区时给它一个「看得懂」的目录名，例如 <c>网盘-3f8a1c</c>。
        ///
        /// 以前用的是 32 位十六进制 GUID，和临时文件夹长得一模一样：
        /// 用户点进 收纳区\ 一看全是 0872e7e8bb004c0fbd49fc8018869078 这种名字，
        /// 会怀疑是垃圾文件，清理软件也更容易把它归进「残留目录」。
        /// 改成「名字-6位随机」之后，一眼就知道是谁的、是不是自己的东西。
        ///
        /// 名字只是**创建那一刻的快照**：之后在设置里改名，目录名不跟着变。
        /// 刻意不跟着改 —— 移动一个装着用户快捷方式的目录，赶上资源管理器正打开着它，
        /// 失败一次就可能让配置和目录对不上，那是真的会丢数据的操作。
        ///
        /// 老数据不受影响：它们的 Id 还是原来的 GUID，目录名照旧，一个字节都不动。
        /// </summary>
        public static string NewId(string dockName)
        {
            string stem = SafeStem(dockName);

            for (int i = 0; i < 24; i++)
            {
                string id = stem + "-" + Token(6);
                try
                {
                    if (!Directory.Exists(Path.Combine(RootDir, id))) return id;
                }
                catch { return id; }
            }
            return stem + "-" + Token(10);
        }

        /// <summary>目录名的前半段：去掉文件名非法字符，压到 24 字以内。</summary>
        private static string SafeStem(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "收纳区";

            var invalid = Path.GetInvalidFileNameChars();
            var sb = new System.Text.StringBuilder(name.Length);

            foreach (char ch in name.Trim())
            {
                // 控制字符和路径分隔符在目录名里是非法的；一律换成下划线，
                // 这样「AI/Agent」不会变成一个多出来的层级。
                if (ch < ' ' || Array.IndexOf(invalid, ch) >= 0) sb.Append('_');
                else sb.Append(ch);
            }

            string s = sb.ToString().Trim().TrimEnd('.');
            if (s.Length == 0) return "收纳区";
            if (s.Length > 24) s = s.Substring(0, 24).Trim().TrimEnd('.');
            return s.Length == 0 ? "收纳区" : s;
        }

        private static string Token(int len) => Guid.NewGuid().ToString("N").Substring(0, len);

        public static string DesktopDir()
        {
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                return string.IsNullOrWhiteSpace(dir) ? null : dir.TrimEnd('\\');
            }
            catch { return null; }
        }

        /// <summary>
        /// 「所有用户」的公共桌面。桌面上看到的一半快捷方式其实住在这里
        /// （安装程序装的），搬它需要管理员权限 —— 搬得动就搬，搬不动按引用处理。
        /// </summary>
        private static string CommonDesktopDir()
        {
            try
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                return string.IsNullOrWhiteSpace(dir) ? null : dir.TrimEnd('\\');
            }
            catch { return null; }
        }

        /// <summary>这条路径是不是躺在收纳区仓库里（新旧两个位置都认）。</summary>
        public static bool IsInStore(string path)
        {
            return IsUnderRoot(path, RootDir) || IsUnderRoot(path, LegacyRootDir);
        }

        private static bool IsUnderRoot(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
            try
            {
                string full = Path.GetFullPath(path);
                string r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
                return full.StartsWith(r, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>这条路径是不是在桌面上（自己的桌面，或所有用户的公共桌面）。</summary>
        public static bool IsOnDesktop(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            return IsUnder(path, DesktopDir()) || IsUnder(path, CommonDesktopDir());
        }

        /// <summary>
        /// 这个目录算不算「桌面」本身（根目录，而不是桌面下面的子文件夹）。
        ///
        /// 必须同时认两个位置：用户桌面（%USERPROFILE%\Desktop）和公共桌面
        /// （%PUBLIC%\Desktop）。桌面上看到的图标有一半其实是安装程序塞进公共桌面的，
        /// 拖进来时 Origin 记的就是公共桌面 —— 只比对用户桌面的话，这些会被误判成
        /// 「来自桌面的子文件夹」，解散时平白多出一个二选一。
        /// </summary>
        public static bool IsDesktopRoot(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return false;
            return SameDir(dir, DesktopDir()) || SameDir(dir, CommonDesktopDir());
        }

        private static bool SameDir(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            try
            {
                return string.Equals(Path.GetFullPath(a).TrimEnd('\\'),
                    Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool IsUnder(string path, string dir)
        {
            if (dir == null) return false;
            try
            {
                return Path.GetFullPath(path)
                    .StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// 把一个路径「收进」收纳区。返回值是收纳区里该用的路径：
        ///   · 桌面上的真文件 → 搬进仓库，返回仓库路径（桌面上的那个就消失了）
        ///   · 其它一切（程序、文件夹、已在仓库里、搬不动） → 原样返回，只做引用
        /// </summary>
        public static string Import(string dockId, string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return path;
                if (!File.Exists(path)) return path;      // 文件夹 / 不存在：只引用
                if (IsInStore(path)) return path;
                if (!IsOnDesktop(path)) return path;      // 程序目录里的东西不能搬

                string dir = DirFor(dockId);
                if (dir == null) return path;

                string dest = UniquePath(dir, Path.GetFileName(path));
                MoveFile(path, dest);
                NotifyMoved(path, dest);
                Diag.Log("store import " + path + " -> " + dest);
                return dest;
            }
            catch (Exception ex)
            {
                Diag.Log("store import failed (" + ex.GetType().Name + ") " + path);
                return path;      // 搬不动就退回引用，绝不让图标消失
            }
        }

        /// <summary>
        /// 给一个**文件夹**在收纳区里建快捷方式，返回 .lnk 的路径（失败返回 null）。
        ///
        /// 文件夹永远不搬 —— 桌面上的文件夹可能是几十 G 的工程目录 / 素材库，
        /// 搬它既慢又危险（正在被别的程序使用时必然失败），而且用户根本不需要
        /// 「移动」这个语义：他只是想在收纳区里点一下就能进去。
        ///
        /// 所以在仓库里放一个 .lnk 指向它，原文件夹原地不动。
        /// 这个 .lnk 的生命周期归收纳区管：解散 / 移出时**搬回桌面**。
        /// 不删 —— 用户用顺手的东西，程序不该替他扔；多出来的一个快捷方式他自己删就行。
        /// </summary>
        public static string LinkFolder(string dockId, string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

                string store = DirFor(dockId);
                if (store == null) return null;

                string name = Path.GetFileName(dir.TrimEnd('\\'));
                if (string.IsNullOrWhiteSpace(name)) name = "文件夹";

                string lnk = UniquePath(store, name + ".lnk");
                if (!ShellLink.Create(lnk, dir)) return null;

                Diag.Log("folder link " + dir + " -> " + lnk);
                return lnk;
            }
            catch (Exception ex)
            {
                Diag.Log("folder link failed (" + ex.GetType().Name + ") " + dir);
                return null;
            }
        }

        /// <summary>
        /// 把仓库里的文件放回桌面。返回落点；不是仓库里的文件、或者搬不动时返回 null。
        ///
        /// <paramref name="mode"/> 决定落到哪儿：
        ///   · Origin  —— 原来在哪个文件夹就回哪个文件夹（那个文件夹没了才退到桌面根目录）
        ///   · Desktop —— 不管原来在哪，一律摊到桌面根目录
        /// </summary>
        public static string RestoreToDesktop(string path, string origin, RestoreMode mode)
        {
            if (!IsInStore(path) || !File.Exists(path)) return null;

            var targets = new List<string>(2);

            // 只有「放回原处」才优先用原目录。原目录可能已经不存在了，
            // 那种情况自然落到后面的桌面根目录上。
            //
            // 公共桌面（%PUBLIC%\Desktop）除外：往那里写要管理员权限，多半搬不动，
            // 而且它也不算「用户自己的文件夹」。这类回到用户桌面根目录就够了 ——
            // 图标一样出现在桌面上，用户看不出区别。
            if (mode != RestoreMode.Desktop &&
                !string.IsNullOrWhiteSpace(origin) && Directory.Exists(origin) &&
                !SameDir(origin, CommonDesktopDir()))
            {
                targets.Add(origin.TrimEnd('\\'));
            }

            string desk = DesktopDir();
            if (desk != null && !targets.Exists(t => string.Equals(t, desk, StringComparison.OrdinalIgnoreCase)))
                targets.Add(desk);

            foreach (string dir in targets)
            {
                string dest = RestoreTo(path, dir);
                if (dest != null) return dest;
            }

            return null;
        }

        /// <summary>
        /// 把一个文件搬到指定目录（撞名加 (2)），成功返回落点，失败返回 null、不抛。
        ///
        /// 单独拎出来是因为「一键找回」也走这里：`--restore-all` 和那份 .cmd
        /// 不读配置，但它们搬东西的规则必须和程序内一模一样 —— 撞名后缀、
        /// 跨卷退化、资源管理器刷新，任何一处不一致都会变成「两条路结果不同」的 bug。
        /// </summary>
        public static string RestoreTo(string path, string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !File.Exists(path)) return null;

            try
            {
                string dest = UniquePath(dir, Path.GetFileName(path));
                MoveFile(path, dest);
                NotifyMoved(path, dest);
                Diag.Log("store restore " + path + " -> " + dest);
                return dest;
            }
            catch (Exception ex)
            {
                Diag.Log("store restore failed (" + ex.GetType().Name + ") " + path + " -> " + dir);
                return null;
            }
        }

        /// <summary>
        /// 老配置里可能还写着旧位置 store\... 的路径。
        /// 文件已经搬到新根了，把前缀改过来。返回改了几条（调用方据此决定要不要落盘）。
        /// </summary>
        public static int NormalizePaths(IEnumerable<DockConfig> docks)
        {
            string newRoot = RootDir.TrimEnd('\\');

            // 所有「以前用过」的实物根：这一轮刚搬过的，加上远古版本的 store。
            // 不按当前目录名去猜 —— 只认真正搬过的那些，避免误改用户自己放在
            // 别处、路径里恰好同名的文件。
            var olds = new List<string>();
            foreach (string r in AppPaths.MigratedStoreRoots)
                if (!string.IsNullOrWhiteSpace(r)) olds.Add(r.TrimEnd('\\'));

            // 「整目录改名」的旧位置（<用户目录>\PaneDesk\收纳区、\DeskDock\收纳区）。可能等于当前根
            // （改名没成、还在用旧目录），那种情况必须跳过，否则会把路径改成空尾巴。
            foreach (string r in AppPaths.OldStoreRoots())
            {
                if (string.IsNullOrWhiteSpace(r)) continue;
                string t = r.TrimEnd('\\');
                if (string.Equals(t, newRoot, StringComparison.OrdinalIgnoreCase)) continue;
                if (!olds.Exists(o => string.Equals(o, t, StringComparison.OrdinalIgnoreCase)))
                    olds.Add(t);
            }

            string legacy = LegacyRootDir.TrimEnd('\\');
            if (!olds.Exists(o => string.Equals(o, legacy, StringComparison.OrdinalIgnoreCase)))
                olds.Add(legacy);

            int changed = 0;

            foreach (var cfg in docks)
            {
                foreach (var item in cfg.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.Path)) continue;

                    foreach (string oldRoot in olds)
                    {
                        if (oldRoot.Length == 0 || !IsUnderRoot(item.Path, oldRoot)) continue;

                        // 文件在迁移时已经搬到新根了，配置里的前缀得跟着改，
                        // 否则「图标打不开」「解散时找不到东西」都会从这里冒出来。
                        string rel = item.Path.Substring(oldRoot.Length).TrimStart('\\');
                        item.Path = Path.Combine(newRoot, rel);
                        changed++;
                        break;
                    }
                }
            }

            return changed;
        }

        /// <summary>收纳区没了之后，把空目录一起收掉（仓库根目录留着）。</summary>
        public static void DropDir(string dockId)
        {
            if (string.IsNullOrWhiteSpace(dockId)) return;
            try
            {
                string dir = Path.Combine(RootDir, dockId);
                if (!Directory.Exists(dir)) return;

                // 说明文件是我们自己放的，先拿掉 —— 否则「只删空目录」这条永远不成立。
                try { File.Delete(Path.Combine(dir, NoteName)); } catch { }

                // 只删空目录：万一里面还有东西（比如搬回桌面时被占用失败了），
                // 宁可留一个空壳目录，也不能把用户的文件连目录一起删掉。
                if (Directory.GetFileSystemEntries(dir).Length == 0)
                    Directory.Delete(dir);
            }
            catch { }
        }

        /// <summary>
        /// 给某个收纳区的目录补一份说明。老数据是「迁移」进来的，没走 Import，
        /// 所以启动时要单独补一遍 —— 不然用户点进目录只看到一堆 lnk，不知道是什么。
        /// </summary>
        public static void EnsureNoteFor(string dockId)
        {
            if (string.IsNullOrWhiteSpace(dockId)) return;
            try
            {
                string dir = Path.Combine(RootDir, dockId);
                if (Directory.Exists(dir)) EnsureNote(dir);
            }
            catch { }
        }

        /// <summary>
        /// 给收纳区目录放一份人话说明。
        /// 内容变了要跟着改写 —— 老版本写的是「解散时 lnk 会被删掉」，
        /// 这个行为已经改成「搬回桌面」，说明还留着旧话就会误导人。
        /// </summary>
        private static void EnsureNote(string dir)
        {
            try
            {
                string note = Path.Combine(dir, NoteName);
                if (File.Exists(note))
                {
                    string old = File.ReadAllText(note, System.Text.Encoding.UTF8);
                    if (string.Equals(old.Replace("\r\n", "\n"), NoteText.Replace("\r\n", "\n"),
                            StringComparison.Ordinal))
                        return;
                }
                File.WriteAllText(note, NoteText, System.Text.Encoding.UTF8);
            }
            catch { }
        }

        /// <summary>同目录下取一个不撞名的路径：xxx.lnk → xxx (2).lnk。</summary>
        private static string UniquePath(string dir, string fileName)
        {
            string candidate = Path.Combine(dir, fileName);
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;

            string stem = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            for (int i = 2; i < 1000; i++)
            {
                candidate = Path.Combine(dir, stem + " (" + i + ")" + ext);
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            }
            return Path.Combine(dir, stem + " " + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
        }

        /// <summary>同卷是原子改名；跨卷（桌面在 C:、配置在别的盘）退化成拷贝 + 删除。</summary>
        private static void MoveFile(string src, string dest)
        {
            try
            {
                File.Move(src, dest);
            }
            catch (IOException)
            {
                File.Copy(src, dest, false);
                File.Delete(src);
            }
        }

        /// <summary>
        /// 通知资源管理器：这个文件从 A 挪到了 B。
        /// 桌面图标是 shell 视图，不通知的话它会停留在旧位置，看着像「没搬走」。
        /// 用 FLUSHNOWAIT，避免 explorer 忙的时候把我们的 UI 线程卡住。
        /// </summary>
        private static void NotifyMoved(string from, string to)
        {
            try
            {
                uint flags = SHCNF_PATHW | SHCNF_FLUSHNOWAIT;
                SHChangeNotify(SHCNE_DELETE, flags, from, IntPtr.Zero);
                SHChangeNotify(SHCNE_CREATE, flags, to, IntPtr.Zero);

                string dir = Path.GetDirectoryName(from);
                if (!string.IsNullOrEmpty(dir)) SHChangeNotify(SHCNE_UPDATEDIR, flags, dir, IntPtr.Zero);

                dir = Path.GetDirectoryName(to);
                if (!string.IsNullOrEmpty(dir)) SHChangeNotify(SHCNE_UPDATEDIR, flags, dir, IntPtr.Zero);
            }
            catch { }
        }

        // ---------------- shell ----------------

        private const int SHCNE_CREATE = 0x00000002;
        private const int SHCNE_DELETE = 0x00000004;
        private const int SHCNE_UPDATEDIR = 0x00001000;

        /// <summary>SHCNF_PATHW = 5，SHCNF_FLUSHNOWAIT = 0x2000。</summary>
        private const uint SHCNF_PATHW = 0x0005;
        private const uint SHCNF_FLUSHNOWAIT = 0x2000;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);
    }
}
