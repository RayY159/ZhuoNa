using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskDock.Services
{
    /// <summary>解散收纳区时，里面的快捷方式放回哪儿。</summary>
    public enum RestoreMode
    {
        /// <summary>每次解散都问一遍。</summary>
        Ask = 0,

        /// <summary>回到它原来所在的那个文件夹（桌面\工具\ 收进来的就回 桌面\工具\）。</summary>
        Origin = 1,

        /// <summary>不管原来在哪，一律摊到桌面根目录。</summary>
        Desktop = 2
    }

    /// <summary>
    /// 全局偏好。和 docks.json 分开存（那份是「每个收纳区的配置」，这里是「整个程序的习惯」），
    /// 免得为了一个下拉选项去改所有收纳区的 JSON 结构。
    /// 位置跟配置一样在 用户目录\ZhuoNa\prefs.json。
    /// </summary>
    internal static class Prefs
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private sealed class Data
        {
            public RestoreMode DisbandMode { get; set; } = RestoreMode.Ask;

            /// <summary>
            /// 上次把「一键找回」脚本生成到哪个文件夹。
            /// 下次再生成时从这儿起步，用户不用每次重新翻目录。
            /// </summary>
            public string RecoveryCmdDir { get; set; }

            /// <summary>
            /// 用户已经处理过（生成过 / 点过「这次不用」）的那一次安装的指纹。
            /// 见 AppBuild.Id：更新或重装 exe 之后指纹变，提醒会再出现一次；
            /// 同一份 exe 反复启动则一直安静。
            /// </summary>
            public string RecoveryHandledBuild { get; set; }

            /// <summary>
            /// 全局隐藏所有收纳区的名字。
            /// 存在这里而不是写到每个收纳区的 ShowTitle 上：那样一开一关就把用户
            /// 各自设过的「显示名称」覆盖掉了，关掉全局开关时也回不到原样。
            /// </summary>
            public bool HideAllTitles { get; set; }

            /// <summary>
            /// 全局图标间距（DIP）。0 = 跟随图标大小自动算（图标 × 0.32 / 0.26）。
            /// 一旦手工调过就固定下来，不再随图标缩放 —— 用户拧的是「间距」这个绝对值，
            /// 再让它在换图标大小时自己变，等于把刚调好的结果又改掉。
            /// </summary>
            public double GapX { get; set; }

            public double GapY { get; set; }
        }

        private static Data _data;

        /// <summary>解散时的默认做法。用户没选过就是「每次询问」。</summary>
        public static RestoreMode DisbandMode
        {
            get { Ensure(); return _data.DisbandMode; }
            set { Ensure(); _data.DisbandMode = value; }
        }

        /// <summary>「一键找回」脚本上次放在哪儿（可能已经不存在，用之前要检查）。</summary>
        public static string RecoveryCmdDir
        {
            get { Ensure(); return _data.RecoveryCmdDir; }
            set { Ensure(); _data.RecoveryCmdDir = value; }
        }

        /// <summary>
        /// 上一次已经交代过「恢复文件」这件事的安装指纹。
        /// 和当前 AppBuild.Id 不同 = 用户刚更新或重装过，值得再问一次。
        /// </summary>
        public static string RecoveryHandledBuild
        {
            get { Ensure(); return _data.RecoveryHandledBuild; }
            set { Ensure(); _data.RecoveryHandledBuild = value; }
        }

        /// <summary>全局隐藏所有收纳区的名字。单个收纳区的「显示名称」仍然各自保留。</summary>
        public static bool HideAllTitles
        {
            get { Ensure(); return _data.HideAllTitles; }
            set { Ensure(); _data.HideAllTitles = value; }
        }

        /// <summary>全局左右间距（DIP）。0 表示跟随图标大小自动算。</summary>
        public static double GapX
        {
            get { Ensure(); return _data.GapX; }
            set { Ensure(); _data.GapX = value; }
        }

        /// <summary>全局上下间距（DIP）。0 表示跟随图标大小自动算。</summary>
        public static double GapY
        {
            get { Ensure(); return _data.GapY; }
            set { Ensure(); _data.GapY = value; }
        }

        private static void Ensure()
        {
            if (_data != null) return;

            try
            {
                if (File.Exists(AppPaths.PrefsFile))
                    _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(AppPaths.PrefsFile), Options);
            }
            catch (Exception ex)
            {
                // 读坏了就当没设置过，绝不能因为一个偏好文件让程序起不来
                Diag.Log("prefs load failed: " + ex.Message);
            }

            if (_data == null) _data = new Data();
        }

        public static void Save()
        {
            Ensure();
            try
            {
                string file = AppPaths.PrefsFile;
                string tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_data, Options));
                File.Move(tmp, file, true);      // 同卷原子替换，不会写出半个文件
            }
            catch (Exception ex)
            {
                Diag.Log("prefs save failed: " + ex.Message);
            }
        }
    }
}
