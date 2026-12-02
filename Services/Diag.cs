using System;
using System.IO;
using System.Text;

namespace DeskDock.Services
{
    internal static class Diag
    {
        private static readonly object Gate = new object();

        public static bool Enabled =>
            Environment.GetEnvironmentVariable("ZHUONA_LOG") == "1"
                || Environment.GetEnvironmentVariable("PANEDESK_LOG") == "1"
                || Environment.GetEnvironmentVariable("DESKDOCK_LOG") == "1";

        public static void Log(string message)
        {
            if (!Enabled) return;
            try
            {
                lock (Gate)
                {
                    File.AppendAllText(AppPaths.LogFile,
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch { }
        }
    }
}
