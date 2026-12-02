using System;
using System.Windows;
using Microsoft.Win32;

namespace DeskDock.Services
{
    /// <summary>
    /// 按系统「应用模式」选浅色或深色令牌字典。
    /// 两套字典键名完全一致，控件模板全部走 DynamicResource，所以换字典即换肤，
    /// 不需要重启、也不需要给每个控件写两套模板。
    /// </summary>
    internal static class ThemeService
    {
        public static bool IsDark { get; private set; }

        public static void Apply()
        {
            // ZHUONA_THEME=dark|light 可强制指定（旧的 PANEDESK_ / DESKDOCK_ 也认），用于截图核对两套令牌
            string forced = (Environment.GetEnvironmentVariable("ZHUONA_THEME")
                ?? Environment.GetEnvironmentVariable("PANEDESK_THEME")
                ?? Environment.GetEnvironmentVariable("DESKDOCK_THEME") ?? "").ToLowerInvariant();
            IsDark = forced == "dark" || (forced != "light" && !SystemPrefersLight());

            var merged = Application.Current.Resources.MergedDictionaries;

            // 先摘掉上一次插入的令牌字典（支持运行中切换）
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                string src = merged[i].Source?.OriginalString ?? "";
                if (src.IndexOf("Tokens.", StringComparison.OrdinalIgnoreCase) >= 0)
                    merged.RemoveAt(i);
            }

            try
            {
                var dict = new ResourceDictionary
                {
                    Source = new Uri(
                        "pack://application:,,,/ZhuoNa;component/Themes/Tokens." +
                        (IsDark ? "Dark" : "Light") + ".xaml", UriKind.Absolute)
                };
                merged.Insert(0, dict);
            }
            catch (Exception ex)
            {
                Diag.Log("theme " + ex.Message);
                merged.Insert(0, new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/ZhuoNa;component/Themes/Tokens.Light.xaml",
                        UriKind.Absolute)
                });
            }
        }

        private static bool SystemPrefersLight()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                if (key?.GetValue("AppsUseLightTheme") is int v) return v != 0;
            }
            catch { }
            return true;
        }
    }
}
