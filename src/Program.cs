using System;
using System.Collections.Generic;
using System.Diagnostics;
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
                bool hasMutex = createdNew;
                if (!hasMutex)
                {
                    // 防多版本并存冲突：如果正在运行的是不同目录的旧版 YeLink，自动结束旧版并由当前版本接管；
                    // 仅当同一目录的同程序已在运行时才唤起已有窗口。
                    if (TryTakeOverDifferentPathInstance(Application.ExecutablePath))
                    {
                        try
                        {
                            hasMutex = mutex.WaitOne(3000);
                        }
                        catch (AbandonedMutexException)
                        {
                            hasMutex = true;
                        }
                    }

                    if (!hasMutex)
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
                }

                WriteInstanceMeta(Application.ExecutablePath);
                try
                {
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
                finally
                {
                    try { if (hasMutex) mutex.ReleaseMutex(); } catch { }
                }
            }
            return 0;
        }

        private static void WriteInstanceMeta(string exePath)
        {
            try
            {
                string line = Path.GetFullPath(exePath) + "|" + AppMeta.Version + "|" + Process.GetCurrentProcess().Id;
                File.WriteAllText(AppMeta.InstanceMetaPath, line, Encoding.UTF8);
            }
            catch
            {
            }
        }

        private static bool TryTakeOverDifferentPathInstance(string currentExePath)
        {
            try
            {
                string curFull = Path.GetFullPath(currentExePath);
                int curPid = Process.GetCurrentProcess().Id;
                var others = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(currentExePath));
                bool tookOver = false;

                foreach (var proc in others)
                {
                    try
                    {
                        if (proc.Id == curPid) continue;
                        string otherPath = "";
                        try { otherPath = proc.MainModule != null ? proc.MainModule.FileName : ""; } catch { }
                        if (string.IsNullOrEmpty(otherPath))
                        {
                            otherPath = ReadRecordedInstancePath();
                        }
                        if (!string.IsNullOrEmpty(otherPath) &&
                            string.Equals(Path.GetFullPath(otherPath), curFull, StringComparison.OrdinalIgnoreCase))
                        {
                            // 同路径实例，走正常唤起窗口
                            continue;
                        }

                        AppLogger.Warn("检测到其他目录的旧版 YeLink 正在运行（PID=" + proc.Id + "，路径=" + (string.IsNullOrEmpty(otherPath) ? "未知" : otherPath) + "），正由当前版本 v" + AppMeta.Version + " 自动接管。");
                        try { proc.CloseMainWindow(); } catch { }
                        if (!proc.WaitForExit(800))
                        {
                            try { proc.Kill(); proc.WaitForExit(2000); } catch { }
                        }
                        tookOver = true;
                    }
                    catch
                    {
                    }
                    finally
                    {
                        try { proc.Dispose(); } catch { }
                    }
                }
                return tookOver;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadRecordedInstancePath()
        {
            try
            {
                if (!File.Exists(AppMeta.InstanceMetaPath)) return "";
                string raw = File.ReadAllText(AppMeta.InstanceMetaPath, Encoding.UTF8).Trim();
                int sep = raw.IndexOf('|');
                return sep > 0 ? raw.Substring(0, sep) : raw;
            }
            catch
            {
                return "";
            }
        }

        private static int RunSelfTest()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "YeLinkSelfTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                // 1. Per-connection DPAPI encrypt/decrypt & isolation test
                if (!CredentialService.SelfTest(tmp))
                {
                    Console.Error.WriteLine("FAIL: DPAPI CredentialService.SelfTest");
                    return 1;
                }

                // 2. Mojibake detection regression test (must NOT flag normal ASCII key outside phonebook)
                var valid = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Broadband" };
                if (!ProxyRepairService.IsSuspectedMojibakeKey("瀹藉甫杩炴帴", valid) ||
                    !ProxyRepairService.IsSuspectedMojibakeKey("锟斤拷锟斤拷", valid) ||
                    !ProxyRepairService.IsSuspectedMojibakeKey("bad\uFFFDkey", valid) ||
                    !ProxyRepairService.IsSuspectedMojibakeKey("旧宽带连接", valid) ||
                    ProxyRepairService.IsSuspectedMojibakeKey("Broadband", valid) ||
                    ProxyRepairService.IsSuspectedMojibakeKey("OfficeVPN", valid) ||
                    ProxyRepairService.IsSuspectedMojibakeKey("DefaultConnectionSettings", valid))
                {
                    Console.Error.WriteLine("FAIL: Mojibake detection regression test");
                    return 2;
                }

                // 3. Mock UTF-16LE phonebook Chinese -> English clone test: MUST strip Guid AND reset DialParamsUID=0
                string mockPbk = Path.Combine(tmp, "rasphone.pbk");
                string mockBackup = Path.Combine(tmp, "bak");
                File.WriteAllText(mockPbk, "[宽带连接]\r\nType=5\r\nDialParamsUID=55667788\r\nDevice=PPPoE\r\nGuid=12345\r\n", new UnicodeEncoding(false, true));
                bool newlyCloned = RasEngine.CloneEntryToAscii("宽带连接", "Broadband", mockBackup, mockPbk);
                Encoding enc;
                string after = RasEngine.ReadTextDetectEncoding(mockPbk, out enc);
                var clonedEntries = RasEngine.ParsePhonebookText(after, mockPbk, false);
                var clonedBb = clonedEntries.Find(e => e.Name == "Broadband");
                if (!newlyCloned || !after.Contains("[宽带连接]") || clonedBb == null ||
                    clonedBb.DialParamsUid == "55667788" ||
                    !string.IsNullOrEmpty(RasEngine.FindSharedDialUidPeer("Broadband", clonedEntries)) ||
                    !File.Exists(Path.Combine(mockBackup, "rasphone.pbk.bak")))
                {
                    Console.Error.WriteLine("FAIL: CloneEntryToAscii DialParamsUID isolation test");
                    return 3;
                }

                // 3a. Delete source Chinese entry -> verify Broadband & its DPAPI credential remain intact
                string credPath = Path.Combine(tmp, "cred_clone.dat");
                CredentialService.SaveForConnection("Broadband", "student01", "secret123", credPath);
                RasEngine.DeleteEntry("宽带连接", Path.Combine(tmp, "bak_del"), mockPbk);
                string afterDel = RasEngine.ReadTextDetectEncoding(mockPbk, out enc);
                var afterDelEntries = RasEngine.ParsePhonebookText(afterDel, mockPbk, false);
                var bbCredAfterDel = CredentialService.LoadForConnection("Broadband", credPath);
                if (afterDelEntries.Exists(e => e.Name == "宽带连接") ||
                    !afterDelEntries.Exists(e => e.Name == "Broadband") ||
                    bbCredAfterDel == null || bbCredAfterDel.Password != "secret123")
                {
                    Console.Error.WriteLine("FAIL: Post-delete Broadband independence test");
                    return 30;
                }

                // 3a2. Legacy shared DialParamsUID detection & auto-repair test
                string sharedPbk = Path.Combine(tmp, "shared.pbk");
                File.WriteAllText(sharedPbk,
                    "[宽带连接]\r\nType=5\r\nDialParamsUID=998877\r\n\r\n" +
                    "[Broadband]\r\nType=5\r\nDialParamsUID=998877\r\n",
                    new UTF8Encoding(false));
                var sharedEntries = RasEngine.ParsePhonebookText(File.ReadAllText(sharedPbk, Encoding.UTF8), sharedPbk, false);
                if (RasEngine.FindSharedDialUidPeer("Broadband", sharedEntries) != "宽带连接")
                {
                    Console.Error.WriteLine("FAIL: Shared DialParamsUID detection test");
                    return 301;
                }
                if (!RasEngine.EnsureUniqueDialParamsUid("Broadband", sharedPbk))
                {
                    Console.Error.WriteLine("FAIL: EnsureUniqueDialParamsUid did not repair shared UID");
                    return 302;
                }
                var fixedEntries = RasEngine.ParsePhonebookText(File.ReadAllText(sharedPbk, Encoding.UTF8), sharedPbk, false);
                if (!string.IsNullOrEmpty(RasEngine.FindSharedDialUidPeer("Broadband", fixedEntries)))
                {
                    Console.Error.WriteLine("FAIL: Shared DialParamsUID still present after repair");
                    return 303;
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

                // 3c. VPN vs PPPoE phonebook classification regression test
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

                // 3d. Default config + Clone immutability test
                var defCfg = YeLinkConfig.CreateDefault();
                var clonedCfg = defCfg.Clone();
                clonedCfg.ConnectionName = "Mutated";
                if (defCfg.ProxySyncEnabled || !defCfg.AutoRescueDeadProxy || defCfg.ConnectionName == "Mutated")
                {
                    Console.Error.WriteLine("FAIL: Default config or Clone immutability test");
                    return 33;
                }

                // 3e. Dead-proxy port liveness check must reject closed port (IPv4 & IPv6)
                if (ProxyRepairService.IsProxyServerAlive("127.0.0.1:1") ||
                    ProxyRepairService.IsProxyServerAlive("[::1]:1"))
                {
                    Console.Error.WriteLine("FAIL: Closed port should not be reported alive");
                    return 34;
                }

                // 3f. Old v1.4 config migration test
                string legacyCfgPath = Path.Combine(tmp, "legacy_config.json");
                File.WriteAllText(legacyCfgPath, "{\"connectionName\":\"Broadband\",\"proxySyncEnabled\":true,\"autoRescueDeadProxy\":false}", new UTF8Encoding(false));
                var migratedCfg = ConfigStore.Load(legacyCfgPath);
                if (migratedCfg.ProxySyncEnabled || !migratedCfg.AutoRescueDeadProxy || migratedCfg.ConfigVersion < YeLinkConfig.CurrentConfigVersion)
                {
                    Console.Error.WriteLine("FAIL: Legacy config migration test");
                    return 35;
                }

                // 3g. Wired-only auto physical adapter check (must NOT treat Wi-Fi Up as wired Ethernet ready)
                var mockAdapters = new List<AdapterInfo>
                {
                    new AdapterInfo { Name = "以太网", Status = "Down", IsPhysical = true, IsWifi = false },
                    new AdapterInfo { Name = "WLAN", Status = "Up", IsPhysical = true, IsWifi = true }
                };
                string pickedAdp;
                if (NetworkService.IsPhysicalAdapterReady(YeLinkConfig.CreateDefault(), out pickedAdp, mockAdapters))
                {
                    Console.Error.WriteLine("FAIL: Auto wired adapter check must not fall back to Wi-Fi");
                    return 36;
                }
                var explicitWifiCfg = YeLinkConfig.CreateDefault();
                explicitWifiCfg.PhysicalAdapterName = "WLAN";
                if (!NetworkService.IsPhysicalAdapterReady(explicitWifiCfg, out pickedAdp, mockAdapters) || pickedAdp != "WLAN")
                {
                    Console.Error.WriteLine("FAIL: Explicit adapter binding check");
                    return 37;
                }

                // 4. Snapshot non-destructive build test
                using (var daemon = new DaemonCoordinator())
                {
                    var snap = daemon.BuildSnapshot(Application.ExecutablePath, false);
                    string json = JsonHelper.Serialize(snap);
                    if (string.IsNullOrEmpty(json) || snap.Version != AppMeta.Version)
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

                Console.WriteLine("SELFTEST PASS (v" + AppMeta.Version + "): DPAPI-Isolation + Mojibake + CloneUIDReset + PostDeleteIndependence + LegacyUIDRepair + VpnFilter + WiredOnlyGuard + CloneImmutability + Snapshot + UIAssets");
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
