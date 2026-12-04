using System;
using System.Globalization;

namespace YeLink
{
    public static class DialSchedulePolicy
    {
        public static bool TryParseTimeOfDay(string text, out TimeSpan value)
        {
            DateTime parsed;
            if (DateTime.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                value = parsed.TimeOfDay;
                return true;
            }
            value = TimeSpan.Zero;
            return false;
        }

        public static string NormalizeTimeString(string text, string fallback)
        {
            TimeSpan value;
            if (!TryParseTimeOfDay((text ?? "").Trim(), out value) &&
                !TryParseTimeOfDay(fallback, out value))
                value = TimeSpan.Zero;
            return value.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }

        public static bool IsInQuietHours(YeLinkConfig cfg, DateTime localNow)
        {
            TimeSpan start, end;
            if (cfg == null || !cfg.QuietHoursEnabled ||
                !TryParseTimeOfDay(cfg.QuietHoursStart, out start) ||
                !TryParseTimeOfDay(cfg.QuietHoursEnd, out end) || start == end)
                return false;

            TimeSpan now = localNow.TimeOfDay;
            return start < end ? now >= start && now < end : now >= start || now < end;
        }

        public static string FormatSummary(YeLinkConfig cfg, DateTime localNow)
        {
            return IsInQuietHours(cfg, localNow)
                ? "夜间静默中（" + cfg.QuietHoursStart + "–" + cfg.QuietHoursEnd + "），期间暂停自动重拨"
                : "";
        }

        public static bool ShouldAutoResetAuthLockout(YeLinkConfig cfg, bool wasInQuietHours, bool isInQuietHours,
            DateTime? lastAuthFailureUtc, DateTime utcNow, bool resumedFromSleep)
        {
            if (cfg == null || !cfg.AutoReset691AfterQuietHours) return false;
            return (wasInQuietHours && !isInQuietHours) ||
                (resumedFromSleep && cfg.HasEverConnected && lastAuthFailureUtc.HasValue &&
                utcNow - lastAuthFailureUtc.Value >= TimeSpan.FromMinutes(15));
        }
    }
}
