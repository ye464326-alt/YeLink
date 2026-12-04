using System;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace YeLink
{
    public sealed class SessionStatsTracker
    {
        internal const string ManualDisconnect = "手动断开";
        internal const string LineDrop = "线路掉线";
        internal const string RasError = "RAS 拨号错误";
        internal const string ConnectionSwitch = "切换宽带";
        private const string LocalDateFormat = "yyyy-MM-dd";
        private const string LocalTimeFormat = "yyyy-MM-dd HH:mm:ss";

        [DataContract]
        private sealed class StoredStats
        {
            [DataMember(Name = "todayDate")] public string TodayDate;
            [DataMember(Name = "connectedSinceUtc")] public string ConnectedSinceUtc;
            [DataMember(Name = "todayReconnects")] public int TodayReconnects;
            [DataMember(Name = "totalReconnects")] public int TotalReconnects;
            [DataMember(Name = "todayDrops")] public int TodayDrops;
            [DataMember(Name = "lastDisconnectReason")] public string LastDisconnectReason;
            [DataMember(Name = "lastDisconnectTime")] public string LastDisconnectTime;
        }

        public void RecordConnected(bool isReconnect, DateTime utcNow)
        {
            utcNow = AsUtc(utcNow);
            Access(utcNow, stats =>
            {
                if (!string.IsNullOrEmpty(stats.ConnectedSinceUtc)) return false;
                stats.ConnectedSinceUtc = utcNow.ToString("o", CultureInfo.InvariantCulture);
                if (isReconnect)
                {
                    if (stats.TodayReconnects < int.MaxValue) stats.TodayReconnects++;
                    if (stats.TotalReconnects < int.MaxValue) stats.TotalReconnects++;
                }
                return true;
            });
        }

        public void RecordDisconnected(string reason, DateTime utcNow)
        {
            utcNow = AsUtc(utcNow);
            Access(utcNow, stats =>
            {
                if (string.IsNullOrEmpty(stats.ConnectedSinceUtc)) return false;
                stats.ConnectedSinceUtc = null;
                if (stats.TodayDrops < int.MaxValue) stats.TodayDrops++;
                stats.LastDisconnectReason = SanitizeReason(reason);
                stats.LastDisconnectTime = utcNow.ToLocalTime().ToString(LocalTimeFormat, CultureInfo.InvariantCulture);
                return true;
            });
        }

        public SessionStatsSnapshot GetSnapshot(bool currentlyConnected, DateTime utcNow)
        {
            utcNow = AsUtc(utcNow);
            StoredStats stats = Access(utcNow, null);
            DateTime since = DateTime.MinValue;
            bool active = currentlyConnected && TryReadUtc(stats.ConnectedSinceUtc, out since);
            return new SessionStatsSnapshot
            {
                ConnectedSinceUtc = active ? stats.ConnectedSinceUtc : "",
                CurrentSessionSeconds = active ? Math.Max(0L, (long)(utcNow - since).TotalSeconds) : 0L,
                TodayReconnects = stats.TodayReconnects,
                TotalReconnects = stats.TotalReconnects,
                TodayDrops = stats.TodayDrops,
                LastDisconnectReason = string.IsNullOrEmpty(stats.LastDisconnectReason) ? "" : SanitizeReason(stats.LastDisconnectReason),
                LastDisconnectTime = IsLocalTime(stats.LastDisconnectTime) ? stats.LastDisconnectTime : ""
            };
        }

        public void Reset()
        {
            Access(DateTime.UtcNow, stats =>
            {
                stats.ConnectedSinceUtc = null;
                stats.TodayReconnects = 0;
                stats.TotalReconnects = 0;
                stats.TodayDrops = 0;
                stats.LastDisconnectReason = null;
                stats.LastDisconnectTime = null;
                return true;
            });
        }

        private static StoredStats Access(DateTime utcNow, Func<StoredStats, bool> change)
        {
            string today = utcNow.ToLocalTime().ToString(LocalDateFormat, CultureInfo.InvariantCulture);
            var stats = new StoredStats { TodayDate = today };
            try
            {
                string path = Path.GetFullPath(Path.Combine(AppMeta.DataDir, "stats.json"));
                byte[] key;
                using (var sha = SHA256.Create())
                    key = sha.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
                string mutex = @"Local\YeLink_Stats_" + BitConverter.ToString(key).Replace("-", "");
                if (!FileSafe.TryRunWithNamedMutex(mutex, 5000, delegate
                {
                    bool dirty = false;
                    if (File.Exists(path))
                    {
                        try { stats = ReadStats(path); }
                        catch (SerializationException)
                        {
                            AppLogger.Warn("连接统计文件损坏，已重新初始化。");
                            dirty = true;
                        }
                    }
                    if (stats.TodayDate != today)
                    {
                        stats.TodayDate = today;
                        stats.TodayReconnects = 0;
                        stats.TodayDrops = 0;
                        dirty = true;
                    }
                    if (change != null && change(stats)) dirty = true;
                    if (dirty) FileSafe.AtomicWriteAllText(path, JsonHelper.Serialize(stats), new UTF8Encoding(false));
                }))
                    AppLogger.Warn("连接统计文件正在使用，本次未能访问。");
            }
            catch (IOException) { AppLogger.Warn("连接统计文件暂时无法读写。"); }
            catch (UnauthorizedAccessException) { AppLogger.Warn("当前用户无权访问连接统计文件。"); }
            return stats;
        }

        private static StoredStats ReadStats(string path)
        {
            if (new FileInfo(path).Length > 65536)
                throw new SerializationException("连接统计文件超过大小限制。");
            DateTime parsed;
            var stats = JsonHelper.Deserialize<StoredStats>(File.ReadAllText(path, Encoding.UTF8));
            if (stats == null || !DateTime.TryParseExact(stats.TodayDate, LocalDateFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed) ||
                stats.TodayReconnects < 0 || stats.TotalReconnects < stats.TodayReconnects || stats.TodayDrops < 0 ||
                (!string.IsNullOrEmpty(stats.ConnectedSinceUtc) && !TryReadUtc(stats.ConnectedSinceUtc, out parsed)))
                throw new SerializationException("连接统计数据格式无效。");
            return stats;
        }

        private static bool TryReadUtc(string text, out DateTime value)
        {
            if (!DateTime.TryParseExact(text, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value))
                return false;
            value = AsUtc(value);
            return true;
        }

        private static DateTime AsUtc(DateTime value)
        {
            return value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
        }

        private static bool IsLocalTime(string text)
        {
            DateTime value;
            return DateTime.TryParseExact(text, LocalTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
        }

        private static string SanitizeReason(string reason)
        {
            switch (reason)
            {
                case ManualDisconnect:
                case RasError:
                case ConnectionSwitch:
                case LineDrop:
                    return reason;
                default:
                    return "连接已断开";
            }
        }
    }
}
