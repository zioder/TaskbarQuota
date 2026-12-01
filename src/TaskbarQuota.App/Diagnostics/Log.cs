using System;
using System.Diagnostics;
using System.IO;

namespace TaskbarQuota.Diagnostics
{
    /// <summary>Tiny logging shim so ported code can call Log.X without pulling Serilog.</summary>
    public static class Log
    {
        private const long DefaultMaxLogBytes = 5 * 1024 * 1024;
        private const int RotationCheckStride = 256;
        private static readonly string LogPath =
            Path.Combine(Path.GetTempPath(), "taskbarquota.log");
        private static readonly object FileLock = new();
        private static int _writesSinceRotationCheck = RotationCheckStride;
        public static void Information(string message) => Write("INFO", message);
        public static void Debug(string message) => Write("DEBUG", message);
        public static void Warning(string message) => Write("WARN", message);
        public static void Warning(Exception ex, string message) => Write("WARN", $"{message} :: {ex}");
        public static void Error(Exception ex, string message) => Write("ERROR", $"{message} :: {ex}");
        public static void Error(string message) => Write("ERROR", message);

        private static void Write(string level, string message)
        {
            // PID tag: several instances (installed + dev build) routinely run side by side and all append
            // to this one path, which made interleaved logs unreadable during the issue #70 investigation.
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] [pid {Environment.ProcessId}] {message}";
            Trace.WriteLine(line);
            try
            {
                lock (FileLock)
                {
                    if (++_writesSinceRotationCheck >= RotationCheckStride)
                    {
                        _writesSinceRotationCheck = 0;
                        RotateIfOversized(LogPath, DefaultMaxLogBytes);
                    }
                    File.AppendAllText(LogPath, line + Environment.NewLine);
                }
            }
            catch { }
        }

        internal static void RotateIfOversized(string path, long maxBytes = DefaultMaxLogBytes)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < maxBytes)
                    return;

                File.Move(path, path + ".1", overwrite: true);
            }
            catch { }
        }
    }
}
