using System;
using System.IO;

namespace ClashNetSwitcher.Services
{
    public static class AppLogger
    {
        private static readonly object LockObj = new object();

        public static string DataDir
        {
            get
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var dir = Path.Combine(localAppData, "ClashNetSwitcher");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string LogPath => Path.Combine(DataDir, "app.log");

        public static void Info(string message) => Write("INFO", message);
        public static void Warn(string message) => Write("WARN", message);
        public static void Error(string message, Exception? ex = null)
            => Write("ERROR", ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

        private static void Write(string level, string message)
        {
            try
            {
                lock (LockObj)
                {
                    var path = LogPath;
                    if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
                    {
                        var bak = path + ".old";
                        if (File.Exists(bak)) File.Delete(bak);
                        File.Move(path, bak);
                    }
                    var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                    File.AppendAllText(path, line);
                }
            }
            catch
            {
                // Ignore logging failures
            }
        }
    }
}
