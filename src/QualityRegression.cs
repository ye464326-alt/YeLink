using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace YeLink
{
    internal static class QualityRegression
    {
        internal static bool Run(string root)
        {
            bool ok = true;
            Check("01 CONFIG_CONCURRENT_UPDATE", ConfigDuringDial, ref ok);
            Check("02 SWITCH_MISSING_CREDENTIAL", SwitchKeepsOldLine, ref ok);
            Check("03 MIGRATION_VPN_NAME_COLLISION", () => MigrationRejectsVpn(root), ref ok);
            Check("04 WINDOWS_CREDENTIAL_WRITE_GATE", () => CredentialWriteGate(root), ref ok);
            Check("05 MIXED_PROXY_ENDPOINTS", MixedProxyHealth, ref ok);
            Check("06 CREDENTIAL_IMPORT_AND_DIAGNOSTICS", DiagnosticPrivacy, ref ok);
            Check("07 RESTORE_SKIPS_INCOMPLETE_BACKUP", () => SelectCompleteBackup(root), ref ok);
            Check("08 RESET_REMOVES_CREDENTIAL_COPIES", () => ResetClearsCopies(root), ref ok);
            Check("09 TASK_XML_SCOPE", TaskXmlStatus, ref ok);
            Check("10 RAS_UNKNOWN_ABORTS_MUTATIONS", RasUnknown, ref ok);
            Check("11 FULL_PROXY_READBACK", ProxyReadback, ref ok);
            Check("12 PROBE_PATH_REPORTING", ProbeReporting, ref ok);
            Check("13 MIGRATION_CORRUPT_VAULT_PREFLIGHT", () => MigrationRejectsCorruptVault(root), ref ok);
            if (!BackupProbeRegression.Run(root)) ok = false;
            return ok;
        }

        private static void Check(string name, Action test, ref bool allPassed)
        {
            try { test(); Console.WriteLine("PASS " + name); }
            catch (Exception ex)
            {
                allPassed = false;
                Console.Error.WriteLine("FAIL " + name + ": " + ex.Message);
            }
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void Throws(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Expected operation to be blocked.");
        }

        private static void ConfigDuringDial()
        {
            ConfigStore.Replace(YeLinkConfig.CreateDefault());
            using (var read = new ManualResetEventSlim())
            using (var finish = new ManualResetEventSlim())
            {
                Task dial = Task.Factory.StartNew(() =>
                {
                    var initial = ConfigStore.Load();
                    read.Set();
                    Require(finish.Wait(5000), "Timed out awaiting concurrent settings save.");
                    DaemonCoordinator.RecordConnected(initial.ConnectionName);
                });
                try
                {
                    Require(read.Wait(5000), "Tentative dial configuration was not read.");
                    ConfigStore.Update(cfg => { cfg.Theme = "dark"; cfg.ProxySyncEnabled = true; cfg.AutostartDelaySeconds = 45; });
                }
                finally
                {
                    finish.Set();
                    Require(dial.Wait(7000), "Dial completion did not finish.");
                }
            }
            var after = ConfigStore.Load();
            Require(after.HasEverConnected && after.ProxySyncEnabled && after.Theme == "dark" && after.AutostartDelaySeconds == 45,
                "Dial completion lost concurrent settings.");
            ConfigStore.Update(cfg => { cfg.ConnectionName = "FixtureNewTarget"; cfg.HasEverConnected = false; });
            DaemonCoordinator.RecordConnected("Broadband");
            Require(!ConfigStore.Load().HasEverConnected, "An old dial marked a different target as connected.");
        }

        private static void SwitchKeepsOldLine()
        {
            bool oldOnline = true;
            bool dialled = false;
            Throws(() => DaemonCoordinator.SwitchValidated(() =>
            {
                DaemonCoordinator.RequireSwitchCredential(false);
                return () => { dialled = true; return new RasDialOutcome(); };
            }, () => new RasStatusInfo { ActiveOtherPppoe = "FixtureOld" },
                old => { oldOnline = false; return HangUpResult.Disconnected; },
                old => new RasStatusInfo { Connected = oldOnline }));
            Require(oldOnline && !dialled, "Preflight failure touched the old line or dialled.");
            try
            {
                DaemonCoordinator.SwitchValidated(() => () => new RasDialOutcome { ErrorCode = 691 },
                    () => new RasStatusInfo { StateCode = 8193, ActiveOtherPppoe = "FixtureOld" },
                    old => { oldOnline = false; return HangUpResult.Disconnected; },
                    old => new RasStatusInfo { Connected = oldOnline, StateCode = 8193 });
            }
            catch (InvalidOperationException ex)
            {
                Require(!oldOnline && ex.Message.Contains("旧线路已断开"), "Switch failure did not report the observed old line state.");
                return;
            }
            throw new InvalidOperationException("The failed target dial was reported as a successful switch.");
        }

        private static void MigrationRejectsVpn(string root)
        {
            string phonebook = Path.Combine(root, "fixture_vpn.pbk");
            string backup = Path.Combine(root, "fixture_vpn_backup");
            string configBefore = File.ReadAllText(AppMeta.ConfigPath);
            const string text = "[FixtureSource]\r\nType=5\r\nDialParamsUID=100\r\n\r\n[Broadband]\r\nType=2\r\nVpnStrategy=2\r\n";
            File.WriteAllText(phonebook, text, new UTF8Encoding(false));
            Throws(() => ProxyRepairService.PreflightMigration("FixtureSource", "Broadband", phonebook));
            Throws(() => RasEngine.CloneEntryToAscii("FixtureSource", "Broadband", backup, phonebook));
            Require(File.ReadAllText(phonebook) == text && !Directory.Exists(backup) && File.ReadAllText(AppMeta.ConfigPath) == configBefore &&
                !File.Exists(AppMeta.SecretPath) && !File.Exists(AppMeta.SecretPathV2), "Collision changed a fixture destination.");
        }

        private static void MigrationRejectsCorruptVault(string root)
        {
            string pbk = Path.Combine(root, "migration_corrupt.pbk");
            const string original = "[FixtureSource]\r\nType=5\r\n";
            File.WriteAllText(pbk, original);
            string vault = AppMeta.SecretPathV2;
            Directory.CreateDirectory(Path.GetDirectoryName(vault));
            const string corrupt = "fixture-not-base64!";
            File.WriteAllText(vault, corrupt);
            try
            {
                Throws(() => ProxyRepairService.PreflightMigration("FixtureSource", "Broadband", pbk));
                Require(File.ReadAllText(pbk) == original && File.ReadAllText(vault) == corrupt,
                    "Migration preflight changed an unreadable vault or the phonebook.");
            }
            finally { File.Delete(vault); }
        }

        private static void CredentialWriteGate(string root)
        {
            int error;
            int writes = 0;
            Func<int> write = () => { writes++; return 0; };
            bool ok = RasEngine.TryWriteIndependentCredentials(() => { throw new IOException("fixture"); }, write, out error);
            Require(!ok && error != 0 && writes == 0, "An unverified credential slot reached the Windows writer.");
            ok = RasEngine.TryWriteIndependentCredentials(() => false, write, out error);
            Require(!ok && writes == 0, "A shared slot reached the Windows writer.");
            Require(RasEngine.TryWriteIndependentCredentials(() => true, write, out error) && writes == 1,
                "A verified slot did not reach the writer.");
            string pbk = Path.Combine(root, "shared_slot.pbk");
            File.WriteAllText(pbk, "[Old]\r\nType=5\r\nDialParamsUID=00100\r\n[Target]\r\nType=5\r\nDialParamsUID=100\r\n", new UTF8Encoding(false));
            Require(RasEngine.VerifyIndependentCredentialSlot("Target", pbk, true), "The shared fixture slot was not isolated.");
            var entries = RasEngine.ParsePhonebookText(File.ReadAllText(pbk), pbk, false);
            Require(entries[0].DialParamsUid == "00100" && uint.Parse(entries[1].DialParamsUid) != 100,
                "The old credential UID was changed or remained shared.");
        }

        private static void MixedProxyHealth()
        {
            var live = new TcpListener(IPAddress.Loopback, 0);
            var closed = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                live.Start();
                closed.Start();
                int livePort = ((IPEndPoint)live.LocalEndpoint).Port;
                int closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
                closed.Stop();
                var profile = new ProxyRepairService.ProxyOptions
                {
                    Flags = 3, Server = "http=127.0.0.1:" + closedPort + ";https=127.0.0.1:" + livePort
                };
                var health = ProxyRepairService.EvaluateProxyHealth(profile, ProxyRepairService.IsProxyServerAlive, url => null);
                Require(health.Routes["http"] == false && health.Routes["https"] == true && !health.AllFailed &&
                    !ProxyRepairService.CanRepairAffectedProxy(profile, profile, profile, health),
                    "A partial outage qualified for automatic repair.");
                var down = ProxyRepairService.EvaluateProxyHealth(profile, endpoint => false, url => null);
                Require(!ProxyRepairService.CanRepairAffectedProxy(profile,
                    new ProxyRepairService.ProxyOptions { Flags = 3, Server = "127.0.0.1:1" }, profile, down),
                    "A changed proxy profile qualified for automatic repair.");
                Require(ProxyRepairService.CanRepairAffectedProxy(profile, profile, profile, down),
                    "The unchanged, affected target was not recognized.");
            }
            finally { live.Stop(); closed.Stop(); }
        }

        private static void DiagnosticPrivacy()
        {
            const string account = "TEST-ONLY-ACCOUNT-847153";
            string prefill;
            DaemonCoordinator.CompleteCredentialImport("FixtureSource", "FixtureSource", account, true, "", (enabled, source) => { }, out prefill);
            DaemonCoordinator.CompleteCredentialImport("FixtureSource", "FixtureOther", account, false, "", (enabled, source) => { }, out prefill);
            Require(prefill == account, "The local credential editor lost the account.");
            Require(!File.ReadAllText(AppLogger.LogFilePath).Contains(account), "The imported account was written to the log.");
            var snapshot = new AppSnapshot
            {
                Version = AppMeta.Version, Config = YeLinkConfig.CreateDefault(),
                RasStatus = new RasStatusInfo(), ProxyDiag = new ProxyDiagnosticInfo { SyncDetail = account },
                SavedUsername = account, Logs = new List<LogEntry> { new LogEntry { Message = account } }
            };
            Require(!DaemonCoordinator.FormatDiagnosticReport(snapshot).Contains(account), "Untrusted snapshot text reached the shareable card.");
            Require(JsonHelper.Serialize(snapshot).Length > 0, "Snapshot could not be serialized.");
        }

        private static void SelectCompleteBackup(string root)
        {
            string backups = Path.Combine(root, "fixture_backups");
            string older = Path.Combine(backups, "20261204_120000_000");
            string latest = Path.Combine(backups, "20261204_120001_000");
            Directory.CreateDirectory(older);
            Directory.CreateDirectory(latest);
            string config = JsonHelper.Serialize(YeLinkConfig.CreateDefault());
            File.WriteAllText(Path.Combine(older, "config.json.bak"), config);
            File.WriteAllText(Path.Combine(latest, "config.json.bak"), config);
            File.WriteAllText(Path.Combine(older, "internet_settings_root.json"), JsonHelper.Serialize(new InternetSettingsRootBackup()));
            File.WriteAllText(Path.Combine(older, "connections_backup.reg"),
                "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings\\Connections]\r\n",
                Encoding.Unicode);
            Require(ProxyRepairService.SelectRestorableBackup(backups, false) == older, "The newest incomplete backup masked the complete backup.");
            Require(ProxyRepairService.SelectRestorableBackup(backups, true) == null, "An absent phonebook was accepted for migration rollback.");
        }

        private static void ResetClearsCopies(string root)
        {
            string legacy = Path.Combine(root, "test-credential.dat");
            string current = Path.Combine(root, "test-credentials_v2.dat");
            foreach (string path in new[] { legacy, current })
            {
                FileSafe.AtomicWriteAllText(path, "DEMO 1", Encoding.UTF8);
                FileSafe.AtomicWriteAllText(path, "DEMO 2", Encoding.UTF8);
                Require(File.Exists(FileSafe.BackupPath(path)), "The atomic-write backup fixture was not created.");
            }
            CredentialService.DeleteAll(current, legacy);
            foreach (string path in new[] { legacy, current })
                Require(!File.Exists(path) && !File.Exists(FileSafe.BackupPath(path)), "A credential copy survived reset.");
            Directory.CreateDirectory(FileSafe.BackupPath(current));
            try { CredentialService.DeleteAll(current, legacy); }
            catch (IOException) { return; }
            throw new InvalidOperationException("The credential cleanup failure was hidden.");
        }

        private static void TaskXmlStatus()
        {
            const string xml = "<Task xmlns='http://schemas.microsoft.com/windows/2004/02/mit/task'>" +
                "<Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>" +
                "<Settings><Enabled>false</Enabled></Settings><Actions><Exec><Command>A&amp;B.exe</Command></Exec></Actions></Task>";
            var task = AutostartService.ParseTaskDefinition(xml);
            Require(!task.Enabled && task.Command == "A&B.exe", "The trigger value overrode the task or the XML path was not decoded.");
            Require(AutostartService.ParseTaskDefinition(xml.Replace("<Enabled>false</Enabled>", "<Enabled>true</Enabled>")).Enabled,
                "A task with enabled logon triggering was not recognized.");
        }

        private static void RasUnknown()
        {
            var connections = new List<RasEngine.ActiveRasConn>
            {
                new RasEngine.ActiveRasConn { EntryName = "FixtureTarget", Handle = new IntPtr(1), State = -1, QueryError = 87 }
            };
            var result = RasEngine.BuildStatus("FixtureTarget", new List<PhonebookEntryInfo>(), connections, 0);
            Require(result.QueryFailed && result.QueryErrorCode == 87, "A single RAS error became a normal disconnected state.");
            Throws(() => RasEngine.SelectHangUpTargets(connections, "FixtureTarget"));
            Throws(() => RasEngine.RequireDisconnectedForDeletion(HangUpResult.Unknown));
        }

        private static void ProxyReadback()
        {
            var expected = new ProxyRepairService.ProxyOptions { Flags = 15, Server = "localhost:80", Bypass = "<local>", Pac = "https://example.invalid/path" };
            var actual = new ProxyRepairService.ProxyOptions { Flags = 15, Server = expected.Server, Bypass = expected.Bypass, Pac = expected.Pac };
            Require(ProxyRepairService.MatchProxyReadback(expected, actual, true), "An identical readback was rejected.");
            Require(!ProxyRepairService.MatchProxyReadback(expected, actual, false), "A missing record was accepted.");
            actual.Bypass = "test.invalid";
            Require(!ProxyRepairService.MatchProxyReadback(expected, actual, true), "A mismatched bypass rule was accepted.");
            byte[] blob = new byte[28];
            BitConverter.GetBytes(9).CopyTo(blob, 8);
            Require(ProxyRepairService.ParseConnectionBlob("Fixture", blob, null).ProxyEnabled, "Auto-detect was ignored.");
        }

        private static void ProbeReporting()
        {
            var pac = new ProxyRepairService.ProxyOptions { Flags = 5, Pac = "https://example.invalid/test.pac" };
            Require(ProxyRepairService.UnverifiedProxyNote(pac, null).Contains("未读取脚本") &&
                ProxyRepairService.UnverifiedProxyNote(pac, true).Contains("仅验证本机 PAC 端口"),
                "PAC presence or port listening was presented as a verified proxy request.");
        }
    }
}
