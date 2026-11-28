using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace YeLink
{
    public static class AppLogger
    {
        private static readonly object SyncLock = new object();
        private static readonly List<LogEntry> Ring = new List<LogEntry>();
        private const int MaxRing = 250;
        private const long MaxFileBytes = 1024 * 1024;

        public static string LogFilePath
        {
            get
            {
                Directory.CreateDirectory(AppMeta.LogDir);
                return Path.Combine(AppMeta.LogDir, "yelink.log");
            }
        }

        public static void Info(string message) { Write("INFO", message); }
        public static void Warn(string message) { Write("WARN", message); }
        public static void Error(string message) { Write("ERROR", message); }

        private static void Write(string level, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            string clean = message.Replace("\r", " ").Replace("\n", " | ").Trim();
            string time = DateTime.Now.ToString("HH:mm:ss");
            string fullTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

            lock (SyncLock)
            {
                Ring.Add(new LogEntry { Time = time, Level = level, Message = clean });
                if (Ring.Count > MaxRing)
                {
                    Ring.RemoveRange(0, Ring.Count - MaxRing);
                }

                try
                {
                    string path = LogFilePath;
                    if (File.Exists(path) && new FileInfo(path).Length >= MaxFileBytes)
                    {
                        Rotate(path);
                    }
                    string line = string.Format("[{0}] [{1,-5}] {2}{3}", fullTime, level, clean, Environment.NewLine);
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
                catch
                {
                }
            }
        }

        private static void Rotate(string path)
        {
            try
            {
                string f3 = path + ".3";
                string f2 = path + ".2";
                string f1 = path + ".1";
                if (File.Exists(f3)) File.Delete(f3);
                if (File.Exists(f2)) File.Move(f2, f3);
                if (File.Exists(f1)) File.Move(f1, f2);
                if (File.Exists(path)) File.Move(path, f1);
            }
            catch
            {
            }
        }

        public static List<LogEntry> GetRecent(int maxCount = 80)
        {
            lock (SyncLock)
            {
                int count = Math.Min(maxCount, Ring.Count);
                var result = new List<LogEntry>(count);
                for (int i = Ring.Count - count; i < Ring.Count; i++)
                {
                    result.Add(Ring[i]);
                }
                result.Reverse();
                return result;
            }
        }
    }
}
