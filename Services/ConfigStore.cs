using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using DeskDock.Models;

namespace DeskDock.Services
{
    internal static class ConfigStore
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static List<DockConfig> Load()
        {
            try
            {
                if (!File.Exists(AppPaths.ConfigFile)) return new List<DockConfig>();

                string json = File.ReadAllText(AppPaths.ConfigFile);
                var list = JsonSerializer.Deserialize<List<DockConfig>>(json, Options);
                if (list == null) return new List<DockConfig>();

                foreach (var d in list)
                {
                    if (d.Items == null) d.Items = new List<DockItemConfig>();
                    if (string.IsNullOrEmpty(d.Id)) d.Id = Guid.NewGuid().ToString("N");
                    d.Columns = Math.Max(1, Math.Min(18, d.Columns));
                    d.IconSize = Math.Max(36, Math.Min(128, d.IconSize));

                    // 一次性迁移：0.55 / 0.62 都是历史版本的出厂透明度，
                    // 没被手动改过的收纳区跟着新的默认值（15%）走。
                    if (d.Ver < DockDefaults.Ver)
                    {
                        if (Math.Abs(d.Opacity - 0.55) < 0.005 || Math.Abs(d.Opacity - 0.62) < 0.005)
                            d.Opacity = DockDefaults.Opacity;
                        d.Ver = DockDefaults.Ver;
                    }

                    // 下限定 0：0% 是「只剩图标」的合法值，别把它悄悄抬成 5%
                    d.Opacity = Math.Max(0.0, Math.Min(1.0, d.Opacity));
                }
                return list;
            }
            catch (Exception ex)
            {
                // 读失败绝不能静默当成「没有配置」——那样启动时会建一个默认收纳区，
                // 退出时再把它写回去，等于把用户原来配置的十几个收纳区全抹掉。
                // 所以先把坏文件改名留档，让人还有机会捞回来。
                Diag.Log("config load failed: " + ex.Message);
                try
                {
                    string bad = AppPaths.ConfigFile + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    File.Move(AppPaths.ConfigFile, bad, true);
                    Diag.Log("bad config kept as " + bad);
                }
                catch { }
                return new List<DockConfig>();
            }
        }

        public static void Save(List<DockConfig> docks)
        {
            try
            {
                string json = JsonSerializer.Serialize(docks, Options);
                string tmp = AppPaths.ConfigFile + ".tmp";
                File.WriteAllText(tmp, json);

                // 同卷改名是原子替换：不会出现「写了一半的配置文件」，
                // 也不会留下 .tmp 残骸（原来 Copy + Delete 两步，中途挂掉就留垃圾）
                File.Move(tmp, AppPaths.ConfigFile, true);
            }
            catch
            {
                // 配置写失败不打断使用
            }
        }
    }
}
