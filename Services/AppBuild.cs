using System;
using System.IO;
using System.Reflection;

namespace DeskDock.Services
{
    /// <summary>
    /// 「这一次安装的是哪一版」的指纹。
    ///
    /// 首次提醒（生成恢复文件）要按「更新 / 重装之后」再问一次，而不是按天数重问。
    /// 判断依据不能只是版本号：用户可能拿同一个 1.1.0 的 exe 重新覆盖安装一次，
    /// 版本号一样，但对他来说这就是「重装了，该再提醒我一遍」。
    /// 所以把三样合起来当指纹：版本号 + exe 大小 + exe 写入时间。
    /// 更新会改全部三样，重装至少会改写入时间，而同一份 exe 反复启动三者不变。
    ///
    /// 只用来做「问过没有」的记忆，不参与任何功能判断 —— 取不到就退化成一个空串，
    /// 最坏结果只是多弹一次提醒，不会有别的副作用。
    /// </summary>
    internal static class AppBuild
    {
        private static string _id;
        private static string _version;

        /// <summary>指纹。同一次安装内稳定，换 exe 就变。</summary>
        public static string Id
        {
            get
            {
                if (_id == null) _id = Compute();
                return _id;
            }
        }

        /// <summary>给人看的版本号，如 1.1.0。取不到时返回空串。</summary>
        public static string Version
        {
            get
            {
                if (_version == null)
                {
                    try
                    {
                        var v = Assembly.GetExecutingAssembly().GetName().Version;
                        _version = v == null ? "" : v.ToString(3);
                    }
                    catch { _version = ""; }
                }
                return _version;
            }
        }

        /// <summary>
        /// 版权行，如「© 2026 Ray.Yin」。取自 exe 里的 AssemblyCopyright ——
        /// 也就是 csproj 的 &lt;Copyright&gt;，不在界面上再手打一份：
        /// 两处各写一遍，改一处忘一处，用户在「属性 → 详细信息」里看到的
        /// 和关于页里写的不一样，是最容易露怯的那种不一致。
        /// </summary>
        public static string Copyright
        {
            get
            {
                try
                {
                    var attr = (AssemblyCopyrightAttribute)Attribute.GetCustomAttribute(
                        Assembly.GetExecutingAssembly(), typeof(AssemblyCopyrightAttribute));
                    return attr == null ? "" : attr.Copyright;
                }
                catch { return ""; }
            }
        }

        /// <summary>
        /// 当前 ZhuoNa.exe 的完整路径。开机自启项、恢复脚本里的路径都对它，
        /// 两处必须用同一个来源 —— 否则脚本刚生成就被判成「指错了」。
        /// </summary>
        public static string ExePath
        {
            get
            {
                string p = Environment.ProcessPath;

                // 单文件发布时 ProcessPath 就是 ZhuoNa.exe，正常走这条。
                // 但用 `dotnet xxx.dll` 跑时它是 dotnet.exe，拿它去执行
                // --restore-all 会变成「dotnet 不认识这个参数」，得退回程序集目录。
                // 三代名字都认：改名之前生成的自启项、恢复脚本、旧 exe 里还写着
                // PaneDesk / DeskDock，那些一样是我们，不能把自己判成「别人」。
                string name = string.IsNullOrEmpty(p) ? null : Path.GetFileNameWithoutExtension(p);
                foreach (string known in ExeNames)
                {
                    if (string.Equals(name, known, StringComparison.OrdinalIgnoreCase))
                        return p;
                }

                foreach (string candidate in ExeFiles)
                {
                    string local = Path.Combine(AppContext.BaseDirectory, candidate);
                    if (File.Exists(local)) return local;
                }

                string fallback = Path.Combine(AppContext.BaseDirectory, "ZhuoNa.exe");
                return string.IsNullOrEmpty(p) ? fallback : p;
            }
        }

        /// <summary>历史各代的程序名（新在前）。改名史：DeskDock → PaneDesk → ZhuoNa。</summary>
        private static readonly string[] ExeNames = { "ZhuoNa", "PaneDesk", "DeskDock" };

        private static readonly string[] ExeFiles = { "ZhuoNa.exe", "PaneDesk.exe", "DeskDock.exe" };

        private static string Compute()
        {
            try
            {
                string exe = ExePath;
                var fi = new FileInfo(exe);
                long size = fi.Exists ? fi.Length : 0;
                long ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
                return Version + "|" + size.ToString("x") + "|" + ticks.ToString("x");
            }
            catch
            {
                // 取不到文件信息（被安全软件锁住之类）就退回版本号 —— 仍然能用，
                // 只是同版本内重装不会再问一次。
                return Version;
            }
        }
    }
}
