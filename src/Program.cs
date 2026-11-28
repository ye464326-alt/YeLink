using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace YeLink
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            bool background = false;
            bool bootOnce = false;
            bool syncOnce = false;
            bool selftest = false;
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase))
                        background = true;
                    if (string.Equals(a, "--boot-once", StringComparison.OrdinalIgnoreCase))
                        bootOnce = true;
                    if (string.Equals(a, "--sync-once", StringComparison.OrdinalIgnoreCase))
                        syncOnce = true;
                    if (string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase))
                        selftest = true;
                }
            }

            if (selftest)
            {
                return RunSelfTest();
            }

            if (bootOnce)
            {
                return DaemonCoordinator.RunBootOnceSilent();
            }

            if (syncOnce)
            {
                return DaemonCoordinator.RunSyncOnceSilent();
            }

            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool createdNew;
            using (var mutex = new Mutex(true, AppMeta.SingleInstanceMutex, out createdNew))
            {
                if (!createdNew)
                {
                    try
                    {
                        using (var evt = EventWaitHandle.OpenExisting(AppMeta.ShowWindowEvent))
                        {
                            evt.Set();
                        }
                    }
                    catch
                    {
                    }
                    return 0;
                }

                using (var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppMeta.ShowWindowEvent))
                using (var daemon = new DaemonCoordinator())
                {
                    daemon.Start();
                    var form = new MainForm(daemon, background);

                    var listener = new Thread(() =>
                    {
                        while (!form.IsDisposed)
                        {
                            if (showEvent.WaitOne(500))
                            {
                                if (!form.IsDisposed) form.BringToForeground();
                            }
                        }
                    }) { IsBackground = true };
                    listener.Start();

                    Application.Run(form);
                    daemon.Stop();
                }
            }
            return 0;
        }

        private static int RunSelfTest()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "YeLinkSelfTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                // 1. DPAPI encrypt/decrypt test
                if (!CredentialService.SelfTest(tmp))
                {
                    Console.Error.WriteLine("FAIL: DPAPI CredentialService.SelfTest");
                    return 1;
                }

                // 2. Mojibake detection test
                var valid = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Broadband" };
                if (!ProxyRepairService.IsSuspectedMojibakeKey("瀹藉甫杩炴帴", valid) ||
                    !ProxyRepairService.IsSuspectedMojibakeKey("锟斤拷锟斤拷", valid) ||
                    ProxyRepairService.IsSuspectedMojibakeKey("Broadband", valid) ||
                    ProxyRepairService.IsSuspectedMojibakeKey("DefaultConnectionSettings", valid))
                {
                    Console.Error.WriteLine("FAIL: Mojibake detection logic");
                    return 2;
                }

                // 3. Mock UTF-16LE phonebook Chinese -> English clone test
                string mockPbk = Path.Combine(tmp, "rasphone.pbk");
                string mockBackup = Path.Combine(tmp, "bak");
                File.WriteAllText(mockPbk, "[宽带连接]\r\nType=5\r\nDevice=PPPoE\r\nGuid=12345\r\n", new UnicodeEncoding(false, true));
                RasEngine.CloneEntryToAscii("宽带连接", "Broadband", mockBackup, mockPbk);
                Encoding enc;
                string after = RasEngine.ReadTextDetectEncoding(mockPbk, out enc);
                if (!after.Contains("[宽带连接]") || !after.Contains("[Broadband]") || !File.Exists(Path.Combine(mockBackup, "rasphone.pbk.bak")))
                {
                    Console.Error.WriteLine("FAIL: CloneEntryToAscii test");
                    return 3;
                }

                // 3b. Create standard PPPoE Broadband entry test
                string mockNewPbk = Path.Combine(tmp, "new_rasphone.pbk");
                RasEngine.CreateStandardBroadbandEntry("Broadband", mockNewPbk);
                Encoding enc2;
                string created = RasEngine.ReadTextDetectEncoding(mockNewPbk, out enc2);
                if (!created.Contains("[Broadband]") || !created.Contains("Type=5"))
                {
                    Console.Error.WriteLine("FAIL: CreateStandardBroadbandEntry test");
                    return 31;
                }

                // 3c. VPN vs PPPoE phonebook classification regression test (MEDIA=rastapi must NOT mark VPN as PPPoE)
                string mixedPbk =
                    "[WorkVPN]\r\nType=2\r\nVpnStrategy=7\r\nMEDIA=rastapi\r\nPort=VPN2-0\r\nDevice=WAN Miniport (IKEv2)\r\n\r\n" +
                    "[宽带连接]\r\nType=5\r\nVpnStrategy=0\r\nMEDIA=rastapi\r\nPort=PPPoE5-0\r\nDevice=WAN Miniport (PPPOE)\r\n";
                var parsedEntries = RasEngine.ParsePhonebookText(mixedPbk, "mock.pbk", false);
                var vpnEntry = parsedEntries.Find(e => e.Name == "WorkVPN");
                var pppEntry = parsedEntries.Find(e => e.Name == "宽带连接");
                if (vpnEntry == null || vpnEntry.IsPppoe || pppEntry == null || !pppEntry.IsPppoe)
                {
                    Console.Error.WriteLine("FAIL: VPN vs PPPoE classification regression test");
                    return 32;
                }

                // 3d. Default config must prefer direct broadband + dead-proxy auto-rescue
                var defCfg = YeLinkConfig.CreateDefault();
                if (defCfg.ProxySyncEnabled || !defCfg.AutoRescueDeadProxy)
                {
                    Console.Error.WriteLine("FAIL: Default config must be direct-first with AutoRescueDeadProxy=true");
                    return 33;
                }

                // 3e. Dead-proxy port liveness check must reject closed port
                if (ProxyRepairService.IsProxyServerAlive("127.0.0.1:1"))
                {
                    Console.Error.WriteLine("FAIL: Closed port should not be reported alive");
                    return 34;
                }

                // 3f. Old v1.4 config migration test (must upgrade to direct-first + dead-proxy rescue)
                string legacyCfgPath = Path.Combine(tmp, "legacy_config.json");
                File.WriteAllText(legacyCfgPath, "{\"connectionName\":\"Broadband\",\"proxySyncEnabled\":true,\"autoRescueDeadProxy\":false}", new UTF8Encoding(false));
                var migratedCfg = ConfigStore.Load(legacyCfgPath);
                if (migratedCfg.ProxySyncEnabled || !migratedCfg.AutoRescueDeadProxy || migratedCfg.ConfigVersion < YeLinkConfig.CurrentConfigVersion)
                {
                    Console.Error.WriteLine("FAIL: Legacy config migration test");
                    return 35;
                }

                // 4. Snapshot non-destructive build test
                using (var daemon = new DaemonCoordinator())
                {
                    var snap = daemon.BuildSnapshot();
                    string json = JsonHelper.Serialize(snap);
                    if (string.IsNullOrEmpty(json) || snap.HealthChecks == null || snap.HealthChecks.Count == 0)
                    {
                        Console.Error.WriteLine("FAIL: Snapshot serialization");
                        return 4;
                    }
                }

                // 5. Verify UI assets exist next to executable
                string uiHtml = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui", "index.html");
                if (!File.Exists(uiHtml))
                {
                    Console.Error.WriteLine("FAIL: Missing ui/index.html at " + uiHtml);
                    return 5;
                }

                Console.WriteLine("SELFTEST PASS: DPAPI + Mojibake + PhonebookClone + VpnFilter + DirectDefault + DeadProxyGuard + Snapshot + UIAssets");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SELFTEST EXCEPTION: " + ex);
                return 99;
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
    }
}
