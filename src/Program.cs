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

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        private static void InitializeDpiAwareness()
        {
            try
            {
                // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }

            try { SetProcessDPIAware(); }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            bool background = false;
            bool bootOnce = false;
            bool syncOnce = false;
            bool selftest = false;
            bool dpapiSelfTest = false;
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
                    if (string.Equals(a, "--selftest-dpapi", StringComparison.OrdinalIgnoreCase))
                        dpapiSelfTest = true;
                }
            }

            if (dpapiSelfTest) return RunDpapiSelfTest();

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

            InitializeDpiAwareness();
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
                    using (var shutdownEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppMeta.ShutdownEvent))
                    using (var daemon = new DaemonCoordinator())
                    {
                        daemon.Start();
                        var form = new MainForm(daemon, background);

                        var listener = new Thread(() =>
                        {
                            var handles = new WaitHandle[] { showEvent, shutdownEvent };
                            while (!form.IsDisposed)
                            {
                                int signaled = WaitHandle.WaitAny(handles, 500);
                                if (signaled == 0 && !form.IsDisposed)
                                {
                                    form.BringToForeground();
                                }
                                else if (signaled == 1 && !form.IsDisposed)
                                {
                                    AppLogger.Info("收到新目录实例的温和接管退出信号，正在优雅退出。");
                                    form.RequestGracefulExit();
                                    break;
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
                FileSafe.AtomicWriteAllText(AppMeta.InstanceMetaPath, line, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("写入实例元数据失败：" + ex.Message);
            }
        }

        private static bool TryReadInstanceMeta(out string path, out string version, out int pid)
        {
            path = "";
            version = "";
            pid = -1;
            try
            {
                if (!File.Exists(AppMeta.InstanceMetaPath)) return false;
                string raw = File.ReadAllText(AppMeta.InstanceMetaPath, Encoding.UTF8).Trim();
                if (string.IsNullOrEmpty(raw)) return false;
                string[] parts = raw.Split('|');
                path = parts.Length > 0 ? parts[0].Trim() : "";
                version = parts.Length > 1 ? parts[1].Trim() : "";
                if (parts.Length > 2) int.TryParse(parts[2].Trim(), out pid);
                return !string.IsNullOrEmpty(path) || pid > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsNewerVersion(string candidate, string current)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(current)) return false;
                return new Version(candidate.Trim()) > new Version(current.Trim());
            }
            catch
            {
                return false;
            }
        }

        private static bool TryTakeOverDifferentPathInstance(string currentExePath)
        {
            try
            {
                string curFull = Path.GetFullPath(currentExePath);
                int curPid = Process.GetCurrentProcess().Id;

                string metaPath;
                string metaVersion;
                int metaPid;
                bool hasMeta = TryReadInstanceMeta(out metaPath, out metaVersion, out metaPid);

                // P1-4：严格只认 instance.meta 记录的常驻 GUI 实例，绝不误杀 --boot-once / --sync-once / --selftest
                if (!hasMeta || metaPid <= 0 || metaPid == curPid)
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(metaPath) &&
                    string.Equals(Path.GetFullPath(metaPath), curFull, StringComparison.OrdinalIgnoreCase))
                {
                    // 同路径实例，走正常唤起窗口
                    return false;
                }

                if (IsNewerVersion(metaVersion, AppMeta.Version))
                {
                    AppLogger.Info("另一目录正在运行更高版本 YeLink v" + metaVersion + "（PID=" + metaPid + "），不接管，改为唤起其窗口。");
                    return false;
                }

                Process proc = null;
                try
                {
                    proc = Process.GetProcessById(metaPid);
                    if (proc.HasExited) return false;
                    if (!string.Equals(proc.ProcessName, Path.GetFileNameWithoutExtension(currentExePath), StringComparison.OrdinalIgnoreCase))
                    {
                        AppLogger.Info("instance.meta 记录的 PID=" + metaPid + " 已非 YeLink 进程，跳过接管。");
                        return false;
                    }

                    string verLabel = string.IsNullOrEmpty(metaVersion) ? "版本未知" : ("v" + metaVersion);
                    AppLogger.Warn("检测到其他目录的 GUI 实例正在运行（PID=" + proc.Id + "，" + verLabel + "，路径=" + (string.IsNullOrEmpty(metaPath) ? "未知" : metaPath) + "），正由当前版本 v" + AppMeta.Version + " 发起温和接管。");

                    // 1. 优先通过命名事件通知新架构实例真正优雅退出（即便开了缩进托盘也能 200ms 内退出）
                    try
                    {
                        using (var sdEvt = EventWaitHandle.OpenExisting(AppMeta.ShutdownEvent))
                        {
                            sdEvt.Set();
                        }
                    }
                    catch
                    {
                        // 旧版不支持 ShutdownEvent，回退 CloseMainWindow
                        try { proc.CloseMainWindow(); } catch { }
                    }

                    if (!proc.WaitForExit(3500))
                    {
                        FileSafe.RunWithIoLock(delegate
                        {
                            if (!proc.HasExited)
                            {
                                AppLogger.Warn("旧 GUI 实例（PID=" + proc.Id + "，" + verLabel + "）在 3.5 秒内未温和退出（可能为旧版缩进托盘模式），已强制结束。");
                                try { proc.Kill(); proc.WaitForExit(2000); } catch { }
                            }
                        });
                    }
                    return true;
                }
                catch (ArgumentException)
                {
                    // PID 已不存在
                    return false;
                }
                finally
                {
                    if (proc != null) { try { proc.Dispose(); } catch { } }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("接管其他目录实例失败：" + ex.Message);
                return false;
            }
        }

        private static int RunDpapiSelfTest()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "YeLinkSelfTest_Dpapi_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            AppMeta.DataDirOverride = tmp;
            try
            {
                try
                {
                    System.Security.Cryptography.ProtectedData.Protect(new byte[] { 1 }, null,
                        System.Security.Cryptography.DataProtectionScope.CurrentUser);
                }
                catch (System.Security.Cryptography.CryptographicException ex)
                {
                    Console.Error.WriteLine("DPAPI UNAVAILABLE: CurrentUser protection failed before the credential test (0x" + ex.HResult.ToString("X8") + ").");
                    return 77;
                }
                bool ok = CredentialService.SelfTest(tmp) && TestCredentialAfterPhonebookDelete(tmp);
                Console.WriteLine(ok ? "DPAPI SELFTEST PASS" : "DPAPI SELFTEST FAIL");
                return ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("DPAPI SELFTEST EXCEPTION: " + ex.GetType().Name);
                return 1;
            }
            finally
            {
                AppMeta.DataDirOverride = null;
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        private static bool TestCredentialAfterPhonebookDelete(string tmp)
        {
            string pbk = Path.Combine(tmp, "dpapi_fixture.pbk");
            string vault = Path.Combine(tmp, "dpapi_clone_fixture.dat");
            File.WriteAllText(pbk, "[FixtureOld]\r\nType=5\r\n[Broadband]\r\nType=5\r\n", new UTF8Encoding(false));
            CredentialService.SaveForConnection("Broadband", "fixture-user", "fixture-password", vault);
            RasEngine.DeleteEntry("FixtureOld", Path.Combine(tmp, "dpapi_pbk_backup"), pbk);
            var retained = CredentialService.LoadForConnection("Broadband", vault);
            return retained != null && retained.Password == "fixture-password";
        }

        private static int RunSelfTest()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "YeLinkSelfTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            // P1-2：自检全过程重定向 DataDir 到临时目录，严禁污染用户真实 %LOCALAPPDATA%\YeLink\logs\yelink.log
            AppMeta.DataDirOverride = tmp;
            try
            {
                if (!QualityRegression.Run(tmp)) return 1;
                if (!CoreV17Regression.Run(tmp)) return 1;
                if (!V181StabilityRegression.RunAll()) return 1;

                // 2. Mojibake detection regression test (F-07: empty set MUST return false; orphan Chinese separated from confirmed mojibake)
                var valid = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Broadband" };
                var emptyValid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!ProxyRepairService.IsConfirmedMojibakeKey("瀹藉甫杩炴帴", valid) ||
                    !ProxyRepairService.IsConfirmedMojibakeKey("锟斤拷锟斤拷", valid) ||
                    !ProxyRepairService.IsConfirmedMojibakeKey("bad\uFFFDkey", valid) ||
                    ProxyRepairService.IsConfirmedMojibakeKey("旧宽带连接", valid) ||
                    !ProxyRepairService.IsOrphanNonAsciiKey("旧宽带连接", valid) ||
                    ProxyRepairService.IsConfirmedMojibakeKey("旧宽带连接", emptyValid) ||
                    ProxyRepairService.IsOrphanNonAsciiKey("旧宽带连接", emptyValid) ||
                    ProxyRepairService.IsConfirmedMojibakeKey("瀹藉甫杩炴帴", emptyValid) ||
                    ProxyRepairService.IsConfirmedMojibakeKey("Broadband", valid) ||
                    ProxyRepairService.IsConfirmedMojibakeKey("OfficeVPN", valid) ||
                    ProxyRepairService.IsConfirmedMojibakeKey("DefaultConnectionSettings", valid))
                {
                    Console.Error.WriteLine("FAIL: Mojibake & empty-set guard regression test");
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

                RasEngine.DeleteEntry("宽带连接", Path.Combine(tmp, "bak_del"), mockPbk);
                string afterDel = RasEngine.ReadTextDetectEncoding(mockPbk, out enc);
                var afterDelEntries = RasEngine.ParsePhonebookText(afterDel, mockPbk, false);
                if (afterDelEntries.Exists(e => e.Name == "宽带连接") || !afterDelEntries.Exists(e => e.Name == "Broadband"))
                {
                    Console.Error.WriteLine("FAIL: Post-delete Broadband independence test");
                    return 30;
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

                // 3d. Default config + Clone immutability + F-04 safe default (AutoRescueDeadProxy=false) + F-18 URL sanitize
                var defCfg = YeLinkConfig.CreateDefault();
                var clonedCfg = defCfg.Clone();
                clonedCfg.ConnectionName = "Mutated";
                if (defCfg.ProxySyncEnabled || defCfg.AutoRescueDeadProxy || defCfg.ConnectionName == "Mutated")
                {
                    Console.Error.WriteLine("FAIL: Default config (AutoRescueDeadProxy must default false) or Clone immutability test");
                    return 33;
                }
                if (YeLinkConfig.SanitizeHttpUrl("file:///C:/Windows/win.ini", AppMeta.DefaultDirectProbeUrl) != AppMeta.DefaultDirectProbeUrl ||
                    YeLinkConfig.SanitizeHttpUrl("https://example.com/probe", AppMeta.DefaultDirectProbeUrl) != "https://example.com/probe")
                {
                    Console.Error.WriteLine("FAIL: Probe URL sanitization test");
                    return 331;
                }

                // 3e. Dead-proxy port liveness check must reject closed port (IPv4 & IPv6)
                if (ProxyRepairService.IsProxyServerAlive("127.0.0.1:1") ||
                    ProxyRepairService.IsProxyServerAlive("[::1]:1"))
                {
                    Console.Error.WriteLine("FAIL: Closed port should not be reported alive");
                    return 34;
                }

                // 3f. Old v1.4 config migration test (P1-3: MUST NOT flip ProxySyncEnabled or AutoRescueDeadProxy)
                string legacyCfgPath = Path.Combine(tmp, "legacy_config.json");
                File.WriteAllText(legacyCfgPath, "{\"connectionName\":\"Broadband\",\"proxySyncEnabled\":true,\"autoRescueDeadProxy\":false,\"configVersion\":1}", new UTF8Encoding(false));
                var migratedCfg = ConfigStore.Load(legacyCfgPath);
                if (!migratedCfg.ProxySyncEnabled || migratedCfg.AutoRescueDeadProxy || migratedCfg.ConfigVersion < YeLinkConfig.CurrentConfigVersion)
                {
                    Console.Error.WriteLine("FAIL: Legacy config migration test (must preserve user toggles without silent flip)");
                    return 35;
                }

                // 3f1. P0-1 Encoding regression tests:
                //   (a) Real Windows rasapi32.dll UTF-8 no-BOM (Encoding=1) Chinese phonebook
                //   (b) Legacy ANSI/GBK (CodePage 936) Chinese phonebook
                //   (c) U+FFFD write guard must reject corrupted content
                string utf8Pbk = Path.Combine(tmp, "win_utf8_no_bom.pbk");
                string utf8CnSection = "[宽带连接]\r\nEncoding=1\r\nType=5\r\nDialParamsUID=112233\r\nDevice=WAN Miniport (PPPOE)\r\n";
                File.WriteAllBytes(utf8Pbk, new UTF8Encoding(false).GetBytes(utf8CnSection));
                Encoding detUtf8;
                string decUtf8 = RasEngine.ReadTextDetectEncoding(utf8Pbk, out detUtf8);
                if (!decUtf8.Contains("[宽带连接]") || detUtf8.CodePage != 65001)
                {
                    Console.Error.WriteLine("FAIL: P0-1 UTF-8 no-BOM (Encoding=1) decode test");
                    return 353;
                }
                if (!RasEngine.CloneEntryToAscii("宽带连接", "Broadband", Path.Combine(tmp, "bak_utf8"), utf8Pbk))
                {
                    Console.Error.WriteLine("FAIL: P0-1 UTF-8 no-BOM clone test");
                    return 354;
                }
                string afterUtf8Clone = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(utf8Pbk));
                if (!afterUtf8Clone.Contains("[宽带连接]") || !afterUtf8Clone.Contains("[Broadband]"))
                {
                    Console.Error.WriteLine("FAIL: P0-1 UTF-8 no-BOM clone preservation test");
                    return 355;
                }

                Encoding gbkEnc = Encoding.GetEncoding(936);
                string gbkPbk = Path.Combine(tmp, "legacy_gbk.pbk");
                string gbkCnSection = "[宽带连接]\r\nEncoding=0\r\nType=5\r\nDialParamsUID=445566\r\nDevice=WAN Miniport (PPPOE)\r\n";
                byte[] gbkOrigBytes = gbkEnc.GetBytes(gbkCnSection);
                File.WriteAllBytes(gbkPbk, gbkOrigBytes);
                Encoding detGbk;
                string decGbk = RasEngine.ReadTextDetectEncoding(gbkPbk, out detGbk);
                if (!decGbk.Contains("[宽带连接]") || detGbk.CodePage != Encoding.Default.CodePage)
                {
                    Console.Error.WriteLine("FAIL: P0-1 Legacy ANSI/GBK fallback decode test");
                    return 356;
                }
                if (!RasEngine.CloneEntryToAscii("宽带连接", "Broadband", Path.Combine(tmp, "bak_gbk"), gbkPbk))
                {
                    Console.Error.WriteLine("FAIL: P0-1 Legacy ANSI/GBK clone test");
                    return 357;
                }
                string afterGbkClone = gbkEnc.GetString(File.ReadAllBytes(gbkPbk));
                if (!afterGbkClone.Contains("[宽带连接]") || !afterGbkClone.Contains("[Broadband]") || afterGbkClone.IndexOf('\uFFFD') >= 0)
                {
                    Console.Error.WriteLine("FAIL: P0-1 Legacy ANSI/GBK byte preservation test");
                    return 358;
                }

                // U+FFFD write guard test
                string guardPbk = Path.Combine(tmp, "guard.pbk");
                File.WriteAllText(guardPbk, "[Safe]\r\nType=5\r\n", new UTF8Encoding(false));
                bool fffdBlocked = false;
                try
                {
                    RasEngine.WritePhonebookTextSafe(guardPbk, "[Bad\uFFFDName]\r\nType=5\r\n", new UTF8Encoding(false));
                }
                catch (InvalidOperationException)
                {
                    fffdBlocked = true;
                }
                if (!fffdBlocked || File.ReadAllText(guardPbk, Encoding.UTF8) != "[Safe]\r\nType=5\r\n")
                {
                    Console.Error.WriteLine("FAIL: P0-1 U+FFFD write guard test");
                    return 359;
                }

                // GBK unencodable char lossless upgrade test (must NOT silently turn into '?')
                string gbkUpgradePbk = Path.Combine(tmp, "gbk_upgrade.pbk");
                RasEngine.WritePhonebookTextSafe(gbkUpgradePbk, "[宽带连接•★]\r\nType=5\r\n", gbkEnc);
                string upgradedBack = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(gbkUpgradePbk));
                if (!upgradedBack.Contains("•") || upgradedBack.Contains("?"))
                {
                    Console.Error.WriteLine("FAIL: GBK lossless UTF-8 upgrade guard test");
                    return 360;
                }

                // 3f2. F-06 phonebook merge-restore regression test (MUST preserve newer connections & byte-copy .before-restore!)
                string bakPbk = Path.Combine(tmp, "merge_bak.pbk");
                string curPbk = Path.Combine(tmp, "merge_cur.pbk");
                File.WriteAllBytes(bakPbk, gbkEnc.GetBytes("[老校园网]\r\nType=5\r\nDialParamsUID=1001\r\n"));
                byte[] curPbkOrigBytes = gbkEnc.GetBytes("[新实验室]\r\nType=5\r\nDialParamsUID=2002\r\n");
                File.WriteAllBytes(curPbk, curPbkOrigBytes);
                int preservedCnt = RasEngine.MergeRestorePhonebook(bakPbk, curPbk);
                string mergedGbkText = gbkEnc.GetString(File.ReadAllBytes(curPbk));
                var mergedEntries = RasEngine.ParsePhonebookText(mergedGbkText, curPbk, false);
                byte[] beforeRestoreBytes = File.ReadAllBytes(curPbk + ".before-restore");
                bool exactBeforeCopy = beforeRestoreBytes.Length == curPbkOrigBytes.Length;
                for (int bi = 0; exactBeforeCopy && bi < beforeRestoreBytes.Length; bi++)
                {
                    if (beforeRestoreBytes[bi] != curPbkOrigBytes[bi]) exactBeforeCopy = false;
                }
                if (preservedCnt != 1 ||
                    !mergedEntries.Exists(e => e.Name == "老校园网") ||
                    !mergedEntries.Exists(e => e.Name == "新实验室") ||
                    !exactBeforeCopy)
                {
                    Console.Error.WriteLine("FAIL: F-06 + P0-1 GBK MergeRestorePhonebook & byte-copy backup test");
                    return 351;
                }

                // 3f3. F-13 backup pruning regression test (MUST keep oldest baseline + daily first + latest 20)
                string pruneRoot = Path.Combine(tmp, "prune_test");
                Directory.CreateDirectory(pruneRoot);
                for (int idx = 1; idx <= 28; idx++)
                {
                    string day = idx <= 5 ? "20261129" : (idx <= 12 ? "20261130" : "20261201");
                    string name = day + "_" + idx.ToString("D6");
                    Directory.CreateDirectory(Path.Combine(pruneRoot, name));
                }
                ProxyRepairService.PruneOldBackups(20, pruneRoot);
                if (!Directory.Exists(Path.Combine(pruneRoot, "20261129_000001")) ||
                    !Directory.Exists(Path.Combine(pruneRoot, "20261130_000006")) ||
                    !Directory.Exists(Path.Combine(pruneRoot, "20261201_000028")))
                {
                    Console.Error.WriteLine("FAIL: F-13 PruneOldBackups baseline/daily retention test");
                    return 352;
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

                // 5. Verify UI assets exist next to executable & P1-2 selftest log isolation
                string uiHtml = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui", "index.html");
                if (!File.Exists(uiHtml))
                {
                    Console.Error.WriteLine("FAIL: Missing ui/index.html at " + uiHtml);
                    return 5;
                }
                string isolatedLog = Path.Combine(tmp, "logs", "yelink.log");
                if (!File.Exists(isolatedLog))
                {
                    Console.Error.WriteLine("FAIL: P1-2 selftest log isolation check (expected log inside temp dir)");
                    return 51;
                }

                Console.WriteLine("SELFTEST PASS (v" + AppMeta.Version + "): QualityRegression + CoreV17Regression + MojibakeEmptyGuard + CloneUIDReset + UTF8NoBomPbk + LegacyGbkPbk + UfffdWriteGuard + MergeRestoreByteCopy + SafeMigration + LogIsolation + BackupRetention + WiredOnlyGuard + Snapshot + UIAssets");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SELFTEST EXCEPTION: " + ex);
                return 99;
            }
            finally
            {
                AppMeta.DataDirOverride = null;
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
    }
}
