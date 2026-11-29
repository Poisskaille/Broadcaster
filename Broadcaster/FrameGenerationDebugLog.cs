using System;
using System.IO;
using System.Text;

namespace Broadcaster
{
    [Flags]
    internal enum DebugLogFlags
    {
        None = 0,
        CaptureSession = 1,
        FrameGeneration = 2,
        DiscordPresence = 4,
    }

    internal static class FrameGenerationDebugLog
    {
        private static readonly object Sync = new object();
        private static string _cachedPath;
        private static DebugLogFlags _enabled = DebugLogFlags.None;

        public static string LogDirectory
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Broadcaster");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string LogPath
        {
            get
            {
                if (!string.IsNullOrEmpty(_cachedPath)) return _cachedPath;
                _cachedPath = Path.Combine(LogDirectory, "frame-generation.log");
                return _cachedPath;
            }
        }

        // Only remove the managed diagnostic log and its rotated backup.
        // Never delete config.ini, the Discord settings, video clips or screenshots.
        public static bool TryClearLogs(out int deleted, out string error)
        {
            deleted = 0;
            lock (Sync)
            {
                try
                {
                    foreach (string path in new[] { LogPath, LogPath + ".bak" })
                    {
                        if (!File.Exists(path)) continue;
                        File.Delete(path);
                        deleted++;
                    }
                    error = null;
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        public static void ApplySettings(AppConfig config)
        {
            DebugLogFlags flags = DebugLogFlags.None;
            if (config != null)
            {
                if (config.DebugLogCaptureSession) flags |= DebugLogFlags.CaptureSession;
                if (config.DebugLogFrameGeneration) flags |= DebugLogFlags.FrameGeneration;
                if (config.DebugLogDiscordPresence) flags |= DebugLogFlags.DiscordPresence;
            }
            _enabled = flags;
        }

        public static bool IsEnabled(DebugLogFlags flag) => (_enabled & flag) != 0;

        public static void StartSession(DebugLogFlags category, string title)
        {
            if (!IsEnabled(category)) return;
            lock (Sync)
            {
                try
                {
                    RotateIfNeeded();
                    File.AppendAllText(LogPath,
                        $"\r\n===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} | {title} [{category}] =====\r\n",
                        Encoding.UTF8);
                }
                catch { }
            }
        }

        public static void Log(DebugLogFlags category, string message)
        {
            if (!IsEnabled(category)) return;
            lock (Sync)
            {
                try
                {
                    RotateIfNeeded();
                    File.AppendAllText(LogPath,
                        $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}\r\n",
                        Encoding.UTF8);
                }
                catch { }
            }
        }

        private static void RotateIfNeeded()
        {
            try
            {
                var path = LogPath;
                if (!File.Exists(path)) return;
                var info = new FileInfo(path);
                if (info.Length < 512 * 1024) return;
                string backup = path + ".bak";
                try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                File.Move(path, backup);
            }
            catch { }
        }
    }
}
