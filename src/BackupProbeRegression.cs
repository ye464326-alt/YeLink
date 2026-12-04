using System;
using System.IO;
using System.Linq;
using System.Text;

namespace YeLink
{
    internal static class BackupProbeRegression
    {
        private const string LatestId = "20261204_200501_123_a1b2c3d4";
        private const string PhonebookId = "20261204_200500_000_e5f6a7b8";
        private const string IncompleteId = "20261204_200502_000_abcdef00";

        internal static bool Run(string root)
        {
            string backupRoot = Path.Combine(root, "backup-probe-regression");
            bool ok = true;
            Check("BKP_01_LIST_AND_COMPLETENESS", () => ListAndCompleteness(backupRoot), ref ok);
            Check("BKP_02_PATH_TRAVERSAL_REJECTED", () => RejectInvalidIds(backupRoot), ref ok);
            Check("BKP_03_SELECTIVE_RESOLVE_BY_ID", () => SelectById(Path.Combine(backupRoot, "selective")), ref ok);
            Check("BKP_04_CAPTIVE_PORTAL_BODY_GUARD", CaptivePortalBodyGuard, ref ok);
            Check("BKP_05_DIAGNOSE_CACHE_INVALIDATION", () => DiagnoseCache(root), ref ok);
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

        private static void RequireRejected(Action action, string expectedMessage)
        {
            try { action(); }
            catch (InvalidOperationException ex)
            {
                Require(ex.Message.Contains(expectedMessage), "Unexpected restore error: " + ex.Message);
                return;
            }
            throw new InvalidOperationException("Expected the backup request to be rejected.");
        }

        private static string CreateFixture(string root, string id, bool includeRootSettings)
        {
            string directory = Path.Combine(root, id);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "config.json.bak"), JsonHelper.Serialize(YeLinkConfig.CreateDefault()), Encoding.UTF8);
            File.WriteAllText(Path.Combine(directory, "connections_backup.reg"),
                "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\" + ProxyRepairService.ConnectionsKey + "]\r\n",
                Encoding.Unicode);
            if (includeRootSettings)
                File.WriteAllText(Path.Combine(directory, "internet_settings_root.json"), JsonHelper.Serialize(new InternetSettingsRootBackup()), Encoding.UTF8);
            return directory;
        }

        private static void WritePhonebookFixture(string directory, string origin)
        {
            File.WriteAllText(Path.Combine(directory, "rasphone.pbk.bak"), "[校园宽带]\r\nType=5\r\n", new UTF8Encoding(false));
            // The origin is metadata only. The actual phonebook is neither read nor written.
            File.WriteAllText(Path.Combine(directory, "rasphone_origin.txt"), origin, Encoding.UTF8);
        }

        private static void ListAndCompleteness(string root)
        {
            string latest = CreateFixture(root, LatestId, true);
            string phonebook = CreateFixture(root, PhonebookId, true);
            CreateFixture(root, IncompleteId, false);
            WritePhonebookFixture(phonebook, RasEngine.UserPhonebookPath);
            BackupStore.WriteBackupNote(latest, "手动快照");
            BackupStore.WriteBackupNote(phonebook, "迁移前");
            File.WriteAllText(Path.Combine(root, "junk.txt"), "junk");
            Directory.CreateDirectory(Path.Combine(root, "unrelated"));

            var entries = BackupStore.ListBackups(root);
            Require(entries.Select(entry => entry.Id).SequenceEqual(new[] { IncompleteId, LatestId, PhonebookId }), "Catalog order or filtering is wrong.");
            var incomplete = entries[0];
            Require(incomplete.HasConfig && !incomplete.HasProxy && !incomplete.HasPhonebook &&
                !incomplete.RestorableLatest && !incomplete.RestorablePhonebook && incomplete.Note == "", "Incomplete backup flags are wrong.");
            var proxy = entries[1];
            Require(proxy.HasConfig && proxy.HasProxy && !proxy.HasPhonebook && proxy.RestorableLatest &&
                !proxy.RestorablePhonebook && proxy.Note == "手动快照" && proxy.DisplayTime == "2026-12-04 20:05:01", "Standard backup metadata is wrong.");
            Require(proxy.SizeBytes == Directory.GetFiles(latest).Sum(path => new FileInfo(path).Length), "The catalog size differs from the backup files.");
            var pbk = entries[2];
            Require(pbk.HasConfig && pbk.HasProxy && pbk.HasPhonebook && pbk.RestorableLatest &&
                pbk.RestorablePhonebook && pbk.Note == "迁移前", "Phonebook backup flags are wrong.");
            Require(BackupStore.ListBackups(root, 1).Single().Id == IncompleteId && BackupStore.ListBackups(root, 0).Count == 0,
                "The list count limit was ignored.");
            Require(BackupStore.FormatBackupDisplayTime("legacy-backup") == "legacy-backup", "The legacy timestamp fallback is wrong.");
        }

        private static void RejectInvalidIds(string root)
        {
            foreach (string id in new[] { ".", "..", @"..\outside", "foo/bar", @"C:\Windows", "stamp..copy", "bad\n", "name.", "NUL.bak" })
            {
                Require(!BackupStore.IsSafeBackupId(id), "Accepted an unsafe backup ID.");
                RequireRejected(() => BackupStore.ResolveRestorableBackupDir(id, false, root), "备份编号无效");
            }
            foreach (string id in new[] { null, "", " \t" })
                Require(!BackupStore.IsSafeBackupId(id), "Accepted a blank backup ID.");
            Require(BackupStore.IsSafeBackupId("legacy-backup_01.2"), "Rejected a safe backup ID.");
            RequireRejected(() => BackupStore.ResolveRestorableBackupDir("missing-backup", false, root), "备份目录不存在");
            RequireRejected(() => ProxyRepairService.RestoreBackupById(@"..\outside", "latest"), "备份编号无效");
        }

        private static void SelectById(string root)
        {
            string latest = CreateFixture(root, LatestId, true);
            string older = CreateFixture(root, PhonebookId, true);
            WritePhonebookFixture(older, RasEngine.AllUsersPhonebookPath);
            CreateFixture(root, IncompleteId, false);
            Require(BackupStore.ResolveRestorableBackupDir(null, false, root) == latest, "Latest selection did not skip the incomplete backup.");
            Require(BackupStore.ResolveRestorableBackupDir(" \t", true, root) == older, "Latest phonebook selection picked the wrong backup.");
            Require(BackupStore.ResolveRestorableBackupDir(PhonebookId, false, root) == older, "Explicit selection did not retain the requested ID.");
            RequireRejected(() => BackupStore.ResolveRestorableBackupDir(LatestId, true, root), "电话簿");
            RequireRejected(() => BackupStore.ResolveRestorableBackupDir(IncompleteId, false, root), "代理");

            WritePhonebookFixture(older, Path.Combine(root, "rasphone.pbk"));
            RequireRejected(() => BackupStore.ResolveRestorableBackupDir(PhonebookId, true, root), "电话簿");
            RequireRejected(() => BackupStore.ResolveRestorableBackupDir(PhonebookId, false, root), "电话簿");
        }

        private static void CaptivePortalBodyGuard()
        {
            string note;
            string defaultUrl = AppMeta.DefaultDirectProbeUrl;
            Require(ProxyRepairService.EvaluateDirectProbeResponse(defaultUrl, 200, "Microsoft Connect Test", out note) &&
                note == "直连探测成功", "Valid NCSI response was rejected.");
            Require(!ProxyRepairService.EvaluateDirectProbeResponse(defaultUrl, 200, "<html>校园网认证登录</html>", out note) &&
                note == "返回非预期页面（可能被校园网认证页劫持）", "A 200 captive portal response was accepted.");
            Require(ProxyRepairService.EvaluateDirectProbeResponse("http://MSFTCONNECTTEST.COM/CONNECTTEST.TXT", 200,
                "\r\nmicrosoft connect test \r\n", out note), "NCSI URL or response comparison was case sensitive.");
            Require(!ProxyRepairService.EvaluateDirectProbeResponse(defaultUrl, 200,
                new string(' ', 512) + "Microsoft Connect Test", out note), "NCSI matched text beyond 512 characters.");
            foreach (int code in new[] { 301, 302, 303, 307, 308 })
                Require(!ProxyRepairService.EvaluateDirectProbeResponse(defaultUrl, code, "", out note) &&
                    note == "HTTP " + code + "（可能存在校园网网页认证拦截）", "Redirect status or portal hint was lost.");
            Require(!ProxyRepairService.EvaluateDirectProbeResponse(defaultUrl, 404, "", out note) && note == "HTTP 404",
                "Ordinary HTTP errors should retain the HTTP status.");
            Require(ProxyRepairService.EvaluateDirectProbeResponse("https://example.com/health", 200, "ok", out note),
                "A custom successful endpoint was rejected.");
        }

        private static void DiagnoseCache(string root)
        {
            string previousDataDir = AppMeta.DataDirOverride;
            string fingerprint = "proxy-off";
            int reads = 0;
            Func<ProxyDiagnosticInfo> read = () => { reads++; return new ProxyDiagnosticInfo(); };
            Func<string, int, ProxyDiagnosticInfo> diagnose = (target, age) =>
                ProxyRepairService.DiagnoseCached(target, age, () => fingerprint, read);

            ProxyRepairService.InvalidateDiagnoseCache();
            try
            {
                var first = diagnose(null, 12000);
                Require(ReferenceEquals(first, diagnose("", 12000)) && reads == 1, "An identical cache key did not reuse the diagnosis.");
                ProxyRepairService.InvalidateDiagnoseCache();
                var refreshed = diagnose("", 12000);
                Require(!ReferenceEquals(first, refreshed) && reads == 2, "Manual invalidation did not refresh the diagnosis.");
                fingerprint = "proxy-on";
                var changedProxy = diagnose("", 12000);
                Require(!ReferenceEquals(refreshed, changedProxy) && reads == 3, "Changing the registry fingerprint did not refresh the diagnosis.");
                var changedTarget = diagnose("fixture-broadband", 12000);
                Require(!ReferenceEquals(changedProxy, changedTarget) && reads == 4, "Changing the target did not refresh the diagnosis.");
                AppMeta.DataDirOverride = Path.Combine(root, "backup-probe-cache-other-data");
                var changedData = diagnose("fixture-broadband", 12000);
                Require(!ReferenceEquals(changedTarget, changedData) && reads == 5, "Changing the data directory did not refresh the diagnosis.");
                Require(!ReferenceEquals(changedData, diagnose("fixture-broadband", 0)) && reads == 6, "A zero cache age did not force a refresh.");

                var interrupted = ProxyRepairService.DiagnoseCached("fixture-broadband", 0, () => fingerprint, () =>
                {
                    ProxyRepairService.InvalidateDiagnoseCache();
                    return new ProxyDiagnosticInfo();
                });
                Require(!ReferenceEquals(interrupted, diagnose("fixture-broadband", 12000)) && reads == 7,
                    "An in-flight diagnosis repopulated the cache after invalidation.");
            }
            finally
            {
                AppMeta.DataDirOverride = previousDataDir;
                ProxyRepairService.InvalidateDiagnoseCache();
            }
        }
    }
}
