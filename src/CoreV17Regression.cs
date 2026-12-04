using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace YeLink
{
    internal static class CoreV17Regression
    {
        internal static bool Run(string root)
        {
            bool ok = true;
            Check("V17_01_CONFIG_DESERIALIZE_DEFAULTS", () => ConfigDefaults(root), ref ok);
            Check("V17_02_QUIET_HOURS_AND_691_RESET", QuietHours, ref ok);
            Check("V17_03_SESSION_STATS_ISOLATION", () => SessionStats(root), ref ok);
            Check("V17_04_ADAPTER_READINESS_THREE_STATE", AdapterReadiness, ref ok);
            Check("V17_05_CONFLICT_DIALER_CLASSIFIER", ConflictClassifier, ref ok);
            Check("V17_06_PBK_UTF8_UPGRADE_ENCODING_HEADER", () => PhonebookUpgrade(root), ref ok);
            Check("V17_07_SWITCH_CANCEL_AFTER_DIAL", CancelSwitch, ref ok);
            return ok;
        }

        private static void Check(string name, Action test, ref bool ok)
        {
            try { test(); Console.WriteLine("PASS " + name); }
            catch (Exception ex)
            {
                ok = false;
                Console.Error.WriteLine("FAIL " + name + ": " + ex.Message);
            }
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void ConfigDefaults(string root)
        {
            var config = JsonHelper.Deserialize<YeLinkConfig>("{\"connectionName\":\"MyNet\"}");
            var defaults = YeLinkConfig.CreateDefault();
            defaults.ConnectionName = "MyNet";
            Require(JsonHelper.Serialize(config) == JsonHelper.Serialize(defaults), "Missing fields did not get factory defaults.");
            Require(config.CheckIntervalSeconds == 8 && config.RetryBaseSeconds == 5 &&
                config.RetryMaxSeconds == 300 && config.MaxAuthFailures == 3 && config.AutostartDelaySeconds == 5,
                "Incorrect timing defaults.");
            Require(config.AutoDialEnabled && config.RequirePhysicalAdapter && config.SkipWhenOtherPhysicalInternet &&
                !config.QuietHoursEnabled && !config.ProxySyncEnabled && !config.AutoRescueDeadProxy,
                "Incorrect toggle defaults.");
            Require(config.QuietHoursStart == "23:30" && config.QuietHoursEnd == "06:00" && config.AutoReset691AfterQuietHours,
                "Incorrect quiet-hours defaults.");

            string path = Path.Combine(root, "v17-legacy-config.json");
            File.WriteAllText(path, "{\"configVersion\":2,\"connectionName\":\"MyNet\",\"proxySyncEnabled\":true," +
                "\"autoRescueDeadProxy\":true,\"autoDialEnabled\":false,\"requirePhysicalAdapter\":false," +
                "\"skipWhenOtherPhysicalInternet\":false,\"quietHoursStart\":\"24:00\",\"quietHoursEnd\":\" 07:30 \"}");
            var upgraded = ConfigStore.Load(path);
            Require(upgraded.ConfigVersion == YeLinkConfig.CurrentConfigVersion && upgraded.ProxySyncEnabled &&
                upgraded.AutoRescueDeadProxy && !upgraded.AutoDialEnabled && !upgraded.RequirePhysicalAdapter &&
                !upgraded.SkipWhenOtherPhysicalInternet, "Config upgrade overwrote explicit toggles.");
            Require(upgraded.QuietHoursStart == "23:30" && upgraded.QuietHoursEnd == "07:30",
                "Config upgrade did not normalize schedule values.");
            upgraded.QuietHoursEnabled = true;
            upgraded.AutoReset691AfterQuietHours = false;
            var roundTrip = ConfigStore.Replace(upgraded, path);
            Require(roundTrip.QuietHoursEnabled && !roundTrip.AutoReset691AfterQuietHours &&
                roundTrip.QuietHoursEnd == "07:30" && ConfigStore.Load(path).QuietHoursEnabled,
                "Config replacement dropped new fields.");
        }

        private static void QuietHours()
        {
            var config = YeLinkConfig.CreateDefault();
            var day = new DateTime(2026, 11, 20);
            Require(!DialSchedulePolicy.IsInQuietHours(config, day.AddHours(2)), "Default schedule must be disabled.");
            config.QuietHoursEnabled = true;
            Require(DialSchedulePolicy.IsInQuietHours(config, day.AddHours(23).AddMinutes(45)) &&
                DialSchedulePolicy.IsInQuietHours(config, day.AddHours(2)) &&
                !DialSchedulePolicy.IsInQuietHours(config, day.AddHours(6)) &&
                !DialSchedulePolicy.IsInQuietHours(config, day.AddHours(23).AddMinutes(29)),
                "Cross-midnight boundary incorrect.");
            Require(DialSchedulePolicy.FormatSummary(config, day.AddHours(2)).Contains("23:30") &&
                DialSchedulePolicy.FormatSummary(config, day.AddHours(6)) == "", "Quiet-hours summary incorrect.");
            config.QuietHoursStart = "01:00";
            config.QuietHoursEnd = "05:00";
            Require(!DialSchedulePolicy.IsInQuietHours(config, day) &&
                DialSchedulePolicy.IsInQuietHours(config, day.AddHours(1)) &&
                !DialSchedulePolicy.IsInQuietHours(config, day.AddHours(5)), "Same-day boundary incorrect.");
            config.QuietHoursEnd = "01:00";
            Require(!DialSchedulePolicy.IsInQuietHours(config, day.AddHours(1)), "Equal endpoints must be inactive.");
            TimeSpan parsed;
            Require(DialSchedulePolicy.TryParseTimeOfDay("00:00", out parsed) && parsed == TimeSpan.Zero &&
                DialSchedulePolicy.TryParseTimeOfDay("23:59", out parsed) &&
                !DialSchedulePolicy.TryParseTimeOfDay("24:00", out parsed) &&
                !DialSchedulePolicy.TryParseTimeOfDay("9:30", out parsed) &&
                !DialSchedulePolicy.TryParseTimeOfDay("08:60", out parsed), "Time-of-day parser accepts invalid input.");

            var utcNow = DateTime.SpecifyKind(day, DateTimeKind.Utc);
            Require(DialSchedulePolicy.ShouldAutoResetAuthLockout(config, true, false, null, utcNow, false) &&
                !DialSchedulePolicy.ShouldAutoResetAuthLockout(config, true, true, null, utcNow, false),
                "Quiet-hours exit recovery incorrect.");
            Require(!DialSchedulePolicy.ShouldAutoResetAuthLockout(config, false, false, utcNow.AddMinutes(-15), utcNow, true),
                "Sleep recovery should require a previous successful connection.");
            config.HasEverConnected = true;
            Require(DialSchedulePolicy.ShouldAutoResetAuthLockout(config, false, false, utcNow.AddMinutes(-15), utcNow, true) &&
                !DialSchedulePolicy.ShouldAutoResetAuthLockout(config, false, false, utcNow.AddMinutes(-15).AddSeconds(1), utcNow, true),
                "Sleep recovery threshold incorrect.");
            config.AutoReset691AfterQuietHours = false;
            Require(!DialSchedulePolicy.ShouldAutoResetAuthLockout(config, true, false, utcNow.AddMinutes(-30), utcNow, true),
                "Sleep and schedule recovery must honor the opt-out.");
        }

        private static void SessionStats(string root)
        {
            Require(Path.GetFullPath(AppMeta.DataDir) == Path.GetFullPath(root), "Statistics test data directory is not isolated.");
            var stats = new SessionStatsTracker();
            var utc = new DateTime(2026, 11, 20, 23, 55, 0, DateTimeKind.Local).ToUniversalTime();
            string path = Path.Combine(root, "stats.json");
            stats.RecordConnected(false, utc);
            stats.RecordConnected(true, utc.AddSeconds(30));
            var connected = stats.GetSnapshot(true, utc.AddSeconds(60));
            Require(connected.CurrentSessionSeconds == 60 && connected.TotalReconnects == 0 &&
                !string.IsNullOrEmpty(connected.ConnectedSinceUtc), "Initial or duplicate connected event counted incorrectly.");
            stats.RecordDisconnected("raw_username:raw_password", utc.AddSeconds(65));
            stats.RecordDisconnected(SessionStatsTracker.LineDrop, utc.AddSeconds(70));
            var disconnected = stats.GetSnapshot(false, utc.AddSeconds(80));
            Require(disconnected.TodayDrops == 1 && disconnected.CurrentSessionSeconds == 0 &&
                disconnected.ConnectedSinceUtc == "" && !disconnected.LastDisconnectReason.Contains("raw_"),
                "Disconnect was double-counted, leaked details, or kept a live session.");
            Require(File.Exists(path) && !File.ReadAllText(path).Contains("raw_"), "Statistics file missing or contains secrets.");

            stats.RecordConnected(true, utc.AddMinutes(2));
            var reloaded = new SessionStatsTracker();
            var sameDay = reloaded.GetSnapshot(true, utc.AddMinutes(3));
            Require(sameDay.TodayReconnects == 1 && sameDay.TotalReconnects == 1 && sameDay.TodayDrops == 1 &&
                sameDay.CurrentSessionSeconds == 60, "Persisted counters or uptime did not round-trip.");
            var tomorrow = reloaded.GetSnapshot(true, utc.AddMinutes(6));
            Require(tomorrow.TodayReconnects == 0 && tomorrow.TodayDrops == 0 && tomorrow.TotalReconnects == 1 &&
                tomorrow.CurrentSessionSeconds == 240, "Local date rollover reset the wrong fields.");

            foreach (string badJson in new[] { "{broken json", "null", "{}" })
            {
                File.WriteAllText(path, badJson);
                var fresh = reloaded.GetSnapshot(false, utc.AddMinutes(7));
                Require(fresh.TotalReconnects == 0 && fresh.LastDisconnectReason == "" &&
                    File.ReadAllText(path).Contains("todayDate"), "Corrupt statistics were not replaced with fresh data.");
            }
            reloaded.RecordConnected(true, utc.AddMinutes(8));
            reloaded.Reset();
            Require(reloaded.GetSnapshot(true, DateTime.UtcNow).TotalReconnects == 0, "Statistics reset did not persist.");
        }

        private static void AdapterReadiness()
        {
            var cfg = YeLinkConfig.CreateDefault();
            var adapters = new List<AdapterInfo>
            {
                new AdapterInfo { Name = "Ethernet", Status = "Down", IsPhysical = true },
                new AdapterInfo { Name = "Wi-Fi", Status = "Up", IsPhysical = true, IsWifi = true },
                new AdapterInfo { Name = "VPN", Status = "Up", IsVirtual = true }
            };
            Require(NetworkService.CheckPhysicalAdapterReadiness(cfg, adapters).State == AdapterReadinessState.Unplugged,
                "Automatic selection accepted Wi-Fi or a virtual interface.");
            cfg.PhysicalAdapterName = "ethernet";
            var unplugged = NetworkService.CheckPhysicalAdapterReadiness(cfg, adapters);
            Require(unplugged.State == AdapterReadinessState.Unplugged && unplugged.MatchedAdapterName == "Ethernet",
                "A down bound adapter should still match.");
            adapters[0].Status = "Up";
            string name;
            Require(NetworkService.CheckPhysicalAdapterReadiness(cfg, adapters).State == AdapterReadinessState.Ready &&
                NetworkService.IsPhysicalAdapterReady(cfg, out name, adapters) && name == "Ethernet",
                "Case-insensitive bound adapter or compatibility wrapper failed.");
            cfg.PhysicalAdapterName = "Old Ethernet";
            Require(NetworkService.CheckPhysicalAdapterReadiness(cfg, adapters).State == AdapterReadinessState.BoundMissing,
                "Missing bound name incorrectly fell back to a different adapter.");
            cfg.PhysicalAdapterName = "";
            Require(NetworkService.CheckPhysicalAdapterReadiness(cfg, adapters).State == AdapterReadinessState.Ready,
                "Automatic selection failed with an active wired adapter.");
        }

        private static void ConflictClassifier()
        {
            Require(AutostartService.IsConflictingDialerCommand("Old task", @"C:\Windows\System32\RASDIAL.EXE Broadband") &&
                AutostartService.IsConflictingDialerCommand("startup.cmd", "@echo off\r\ncmd /c rasphone -d Broadband") &&
                AutostartService.IsConflictingDialerCommand("startup.ps1", "& 'C:\\Windows\\rasdial.exe' Broadband") &&
                AutostartService.IsConflictingDialerCommand("startup.vbs", "Shell.Run \"rasdial Broadband\"") &&
                AutostartService.IsConflictingDialerCommand("startup.cmd", "cmd /c \"rasdial Broadband\""),
                "Third-party RAS command was missed.");
            Require(!AutostartService.IsConflictingDialerCommand(AppMeta.TaskName, "rasdial Broadband") &&
                !AutostartService.IsConflictingDialerCommand("startup", @"""C:\YeLink\YeLink.exe"" --background") &&
                !AutostartService.IsConflictingDialerCommand("backup", "tool.exe rasdial.txt") &&
                !AutostartService.IsConflictingDialerCommand("backup", "cmd /c echo rasdial Broadband") &&
                !AutostartService.IsConflictingDialerCommand("notes.cmd", "rem rasdial Broadband\r\necho ready"),
                "An unrelated startup command was treated as a competing dialer.");
            string taskXml = @"<Task xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task""><Actions>" +
                @"<Exec><Command>echo.exe</Command><Arguments>rasdial</Arguments></Exec>" +
                @"<Exec><Command>C:\Old Tools\rasphone.exe</Command><Arguments>-d Broadband</Arguments></Exec>" +
                "</Actions></Task>";
            Require(AutostartService.HasDialerExecAction("Old task", taskXml) &&
                !AutostartService.HasDialerExecAction(AppMeta.TaskName, taskXml), "Task actions were not scoped correctly.");
        }

        private static void PhonebookUpgrade(string root)
        {
            string path = Path.Combine(root, "v17-encoding-upgrade.pbk");
            var gbk = Encoding.GetEncoding(936);
            string ansi = "[宽带连接]\r\nEncoding=0\r\nType=5\r\nNote=Encoding=0\r\n";
            File.WriteAllText(path, ansi, gbk);
            string upgraded = ansi + "Description=\U0001F680\r\n";
            RasEngine.WritePhonebookTextSafe(path, upgraded, gbk);
            byte[] bytes = File.ReadAllBytes(path);
            string expected = upgraded.Replace("\r\nEncoding=0\r\n", "\r\nEncoding=1\r\n");
            Require(bytes.SequenceEqual(new UTF8Encoding(false, true).GetBytes(expected)),
                "GBK upgrade lost data, changed line endings, retained an ANSI header, or added a BOM.");

            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                int error;
                bool called = false;
                bool ok = RasEngine.TryWriteIndependentCredentials(
                    () => { RasEngine.EnsurePhonebookWritableOrThrow(path, "同步拨号凭据"); return true; },
                    () => { called = true; return 0; }, out error);
                Require(!ok && !called && error == 5 && RasEngine.DescribeCredentialWriteError(error).Contains("管理员权限"),
                    "Read-only phonebook did not produce actionable permission guidance.");
            }
            finally { File.SetAttributes(path, FileAttributes.Normal); }
        }

        private static void CancelSwitch()
        {
            bool dialled = false;
            bool cleanedUp = false;
            string result = DaemonCoordinator.SwitchValidated(
                () => () => { dialled = true; return new RasDialOutcome { ErrorCode = 0 }; },
                () => new RasStatusInfo { StateCode = 8193, ActiveOtherPppoe = "FixtureOld" },
                old => HangUpResult.Disconnected,
                old => new RasStatusInfo { StateCode = 8193 },
                () => dialled,
                () => cleanedUp = true);
            Require(dialled && cleanedUp && result.Contains("取消"), "A successful dial bypassed switch cancellation.");
        }
    }
}
