using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace YeLink
{
    public static class ProxyRepairService
    {
        private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        private const string ConnectionsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections";

        private const int INTERNET_OPTION_REFRESH = 37;
        private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
        private const int INTERNET_OPTION_PER_CONNECTION_OPTION = 75;

        private const int INTERNET_PER_CONN_FLAGS = 1;
        private const int INTERNET_PER_CONN_PROXY_SERVER = 2;
        private const int INTERNET_PER_CONN_PROXY_BYPASS = 3;
        private const int INTERNET_PER_CONN_AUTOCONFIG_URL = 4;

        private const int PROXY_TYPE_DIRECT = 0x00000001;
        private const int PROXY_TYPE_PROXY = 0x00000002;
        private const int PROXY_TYPE_AUTO_PROXY_URL = 0x00000004;

        [StructLayout(LayoutKind.Explicit)]
        private struct INTERNET_PER_CONN_OPTION_VALUE
        {
            [FieldOffset(0)] public int dwValue;
            [FieldOffset(0)] public IntPtr pszValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INTERNET_PER_CONN_OPTION
        {
            public int dwOption;
            public INTERNET_PER_CONN_OPTION_VALUE Value;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct INTERNET_PER_CONN_OPTION_LIST
        {
            public int dwSize;
            public IntPtr pszConnection;
            public int dwOptionCount;
            public int dwOptionError;
            public IntPtr pOptions;
        }

        [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetSetOptionW(
            IntPtr hInternet,
            int dwOption,
            IntPtr lpBuffer,
            int dwBufferLength);

        private static readonly HashSet<string> BuiltinConnectionValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DefaultConnectionSettings",
            "SavedLegacySettings"
        };

        public static ConnectionProxyEntry ParseConnectionBlob(string name, byte[] blob, HashSet<string> validPhonebookNames)
        {
            int flags = 1;
            string proxy = "";
            string pac = "";

            try
            {
                if (blob != null && blob.Length >= 16)
                {
                    flags = BitConverter.ToInt32(blob, 8);
                    int proxyLen = BitConverter.ToInt32(blob, 12);
                    int pos = 16;
                    if (proxyLen > 0 && pos + proxyLen <= blob.Length)
                    {
                        proxy = Encoding.ASCII.GetString(blob, pos, proxyLen);
                        pos += proxyLen;
                    }
                    if (pos + 4 <= blob.Length)
                    {
                        int bypassLen = BitConverter.ToInt32(blob, pos);
                        pos += 4;
                        if (bypassLen > 0 && pos + bypassLen <= blob.Length)
                        {
                            pos += bypassLen;
                        }
                    }
                    if (pos + 4 <= blob.Length)
                    {
                        int pacLen = BitConverter.ToInt32(blob, pos);
                        pos += 4;
                        if (pacLen > 0 && pos + pacLen <= blob.Length)
                        {
                            pac = Encoding.ASCII.GetString(blob, pos, pacLen);
                        }
                    }
                }
            }
            catch
            {
            }

            bool isMojibake = IsSuspectedMojibakeKey(name, validPhonebookNames);
            return new ConnectionProxyEntry
            {
                Name = name,
                Flags = flags,
                ProxyEnabled = (flags & PROXY_TYPE_PROXY) != 0 || (flags & PROXY_TYPE_AUTO_PROXY_URL) != 0,
                ProxyServer = proxy,
                PacUrl = pac,
                IsMojibake = isMojibake
            };
        }

        public static bool IsSuspectedMojibakeKey(string keyName, HashSet<string> validPhonebookNames)
        {
            if (string.IsNullOrWhiteSpace(keyName)) return false;
            if (BuiltinConnectionValues.Contains(keyName)) return false;
            if (validPhonebookNames != null && validPhonebookNames.Contains(keyName)) return false;

            // 修复：严禁 Contains("")，仅匹配真实乱码特征符（含 Unicode 替换符 \uFFFD）或孤立的非 ASCII 键名
            if (keyName.Contains("锟") || keyName.IndexOf('\uFFFD') >= 0 || keyName.Contains("瀹") || keyName.Contains("杩"))
                return true;

            return RasEngine.HasNonAscii(keyName);
        }

        public static ProxyDiagnosticInfo Diagnose(string targetConnectionName, List<PhonebookEntryInfo> preloadedEntries = null)
        {
            bool sysEnabled = false;
            string sysServer = "";
            string sysPac = "";

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
            {
                if (key != null)
                {
                    object en = key.GetValue("ProxyEnable");
                    sysEnabled = en != null && Convert.ToInt32(en) != 0;
                    sysServer = (key.GetValue("ProxyServer") as string ?? "").Trim();
                    sysPac = (key.GetValue("AutoConfigURL") as string ?? "").Trim();
                }
            }

            var pbkList = preloadedEntries ?? RasEngine.ListPhonebookEntries();
            var validPbk = new HashSet<string>(
                pbkList.Select(e => e.Name),
                StringComparer.OrdinalIgnoreCase);

            var entries = new List<ConnectionProxyEntry>();
            var mojibakes = new List<string>();

            using (RegistryKey connKey = Registry.CurrentUser.OpenSubKey(ConnectionsKey, false))
            {
                if (connKey != null)
                {
                    foreach (string valName in connKey.GetValueNames())
                    {
                        byte[] blob = connKey.GetValue(valName) as byte[];
                        if (blob == null) continue;
                        var parsed = ParseConnectionBlob(valName, blob, validPbk);
                        entries.Add(parsed);
                        if (parsed.IsMojibake) mojibakes.Add(valName);
                    }
                }
            }

            ConnectionProxyEntry pppoe = null;
            if (!string.IsNullOrWhiteSpace(targetConnectionName))
            {
                pppoe = entries.FirstOrDefault(e =>
                    string.Equals(e.Name, targetConnectionName, StringComparison.OrdinalIgnoreCase));
            }

            bool sysHasAnyProxy = (sysEnabled && !string.IsNullOrEmpty(sysServer)) || !string.IsNullOrEmpty(sysPac);
            bool isSynced;
            string syncDetail;

            if (!sysHasAnyProxy)
            {
                if (pppoe == null || !pppoe.ProxyEnabled)
                {
                    isSynced = true;
                    syncDetail = "系统未开代理，宽带连接为直连（一致）。";
                }
                else
                {
                    isSynced = false;
                    syncDetail = "系统代理已关闭，但宽带连接仍残留旧代理（" + (string.IsNullOrEmpty(pppoe.ProxyServer) ? pppoe.PacUrl : pppoe.ProxyServer) + "）。";
                }
            }
            else
            {
                if (pppoe == null)
                {
                    isSynced = false;
                    syncDetail = "系统代理已开（" + (string.IsNullOrEmpty(sysServer) ? sysPac : sysServer) + "），但宽带连接尚未同步。";
                }
                else if (!pppoe.ProxyEnabled)
                {
                    isSynced = false;
                    syncDetail = "系统代理已开，但宽带连接仍是直连（flags=" + pppoe.Flags + "），浏览器走宽带时会失效。";
                }
                else if (sysEnabled && !string.IsNullOrEmpty(sysServer) && !string.Equals(pppoe.ProxyServer ?? "", sysServer, StringComparison.OrdinalIgnoreCase))
                {
                    isSynced = false;
                    syncDetail = "端口不一致：系统=" + sysServer + "，宽带=" + pppoe.ProxyServer + "。";
                }
                else if (!string.IsNullOrEmpty(sysPac) && !string.Equals(pppoe.PacUrl ?? "", sysPac, StringComparison.OrdinalIgnoreCase))
                {
                    isSynced = false;
                    syncDetail = "PAC 地址不一致：系统=" + sysPac + "，宽带=" + (string.IsNullOrEmpty(pppoe.PacUrl) ? "空" : pppoe.PacUrl) + "。";
                }
                else
                {
                    isSynced = true;
                    syncDetail = "已同步（" + (string.IsNullOrEmpty(pppoe.ProxyServer) ? pppoe.PacUrl : pppoe.ProxyServer) + "）。";
                }
            }

            bool portListening = false;
            if (sysEnabled && !string.IsNullOrEmpty(sysServer))
            {
                portListening = CheckProxyPortListening(sysServer);
            }
            else if (!string.IsNullOrEmpty(sysPac))
            {
                portListening = CheckPacEndpointListening(sysPac);
            }

            string latestBackup = GetLatestBackupTimestamp(false);
            string latestPbkBackup = GetLatestBackupTimestamp(true);

            return new ProxyDiagnosticInfo
            {
                SystemProxyEnabled = sysEnabled,
                SystemProxyServer = sysServer,
                SystemAutoConfigUrl = sysPac,
                HasEffectiveSystemProxy = sysHasAnyProxy,
                ProxyPortListening = portListening,
                PppoeEntryExists = pppoe != null,
                PppoeProxyEnabled = pppoe != null && pppoe.ProxyEnabled,
                PppoeProxyServer = pppoe != null ? pppoe.ProxyServer : "",
                PppoePacUrl = pppoe != null ? pppoe.PacUrl : "",
                IsSynced = isSynced,
                SyncDetail = syncDetail,
                MojibakeEntries = mojibakes,
                ConnectionEntries = entries,
                HasBackup = !string.IsNullOrEmpty(latestBackup),
                LatestBackupTime = latestBackup ?? "",
                HasPhonebookBackup = !string.IsNullOrEmpty(latestPbkBackup),
                LatestPhonebookBackupTime = latestPbkBackup ?? ""
            };
        }

        public static bool IsProxyServerAlive(string proxyServer)
        {
            return CheckProxyPortListening(proxyServer);
        }

        private static bool CheckPacEndpointListening(string pacUrl)
        {
            if (string.IsNullOrWhiteSpace(pacUrl)) return false;
            try
            {
                Uri uri;
                if (!Uri.TryCreate(pacUrl.Trim(), UriKind.Absolute, out uri)) return false;
                // 仅对本机回环 PAC 端口做存活探测，外网托管 PAC 不误判为死代理
                if (!uri.IsLoopback) return true;
                int port = uri.Port;
                if (port <= 0) port = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
                return ProbeTcpEndpoint(uri.Host, port, 500);
            }
            catch
            {
                return false;
            }
        }

        private static bool CheckProxyPortListening(string proxyServer)
        {
            if (string.IsNullOrWhiteSpace(proxyServer)) return false;
            try
            {
                string target = proxyServer.Trim();
                if (target.Contains("="))
                {
                    string[] parts = target.Split(';');
                    // 优先挑选 http= 或第一个有效分段
                    string picked = parts.FirstOrDefault(p => p.Trim().StartsWith("http=", StringComparison.OrdinalIgnoreCase)) ?? parts[0];
                    int eq = picked.IndexOf('=');
                    target = eq >= 0 ? picked.Substring(eq + 1).Trim() : picked.Trim();
                }
                if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) target = target.Substring(7);
                else if (target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) target = target.Substring(8);
                else if (target.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase)) target = target.Substring(9);
                else if (target.StartsWith("socks://", StringComparison.OrdinalIgnoreCase)) target = target.Substring(8);

                int slash = target.IndexOf('/');
                if (slash > 0) target = target.Substring(0, slash);

                string host;
                int port;
                if (target.StartsWith("["))
                {
                    // IPv6 bracket format, e.g. [::1]:7890
                    int closeBracket = target.IndexOf(']');
                    if (closeBracket <= 1 || closeBracket + 2 > target.Length || target[closeBracket + 1] != ':')
                        return false;
                    host = target.Substring(1, closeBracket - 1);
                    if (!int.TryParse(target.Substring(closeBracket + 2), out port)) return false;
                }
                else
                {
                    int colon = target.LastIndexOf(':');
                    if (colon <= 0) return false;
                    host = target.Substring(0, colon).Trim();
                    if (!int.TryParse(target.Substring(colon + 1), out port)) return false;
                }

                if (port <= 0 || port > 65535) return false;
                return ProbeTcpEndpoint(host, port, 500);
            }
            catch
            {
                return false;
            }
        }

        private static bool ProbeTcpEndpoint(string host, int port, int timeoutMs)
        {
            try
            {
                IPAddress ip;
                if (IPAddress.TryParse(host, out ip))
                {
                    using (var client = new TcpClient(ip.AddressFamily))
                    {
                        var ar = client.BeginConnect(ip, port, null, null);
                        bool ok = ar.AsyncWaitHandle.WaitOne(timeoutMs);
                        if (ok && client.Connected)
                        {
                            client.EndConnect(ar);
                            return true;
                        }
                    }
                    return false;
                }

                using (var client = new TcpClient())
                {
                    var ar = client.BeginConnect(host, port, null, null);
                    bool ok = ar.AsyncWaitHandle.WaitOne(timeoutMs);
                    if (ok && client.Connected)
                    {
                        client.EndConnect(ar);
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool SetWinInetConnectionOptions(string connectionName, int flags, string proxyServer, string proxyBypass, string pacUrl, out int win32Error)
        {
            win32Error = 0;
            var options = new INTERNET_PER_CONN_OPTION[4];
            options[0].dwOption = INTERNET_PER_CONN_FLAGS;
            options[0].Value.dwValue = flags;

            IntPtr pServer = Marshal.StringToHGlobalUni(proxyServer ?? "");
            IntPtr pBypass = Marshal.StringToHGlobalUni(string.IsNullOrWhiteSpace(proxyBypass) ? "<local>" : proxyBypass);
            IntPtr pPac = Marshal.StringToHGlobalUni(pacUrl ?? "");
            IntPtr pConn = string.IsNullOrWhiteSpace(connectionName) ? IntPtr.Zero : Marshal.StringToHGlobalUni(connectionName);
            IntPtr pOptions = IntPtr.Zero;
            IntPtr pList = IntPtr.Zero;

            try
            {
                options[1].dwOption = INTERNET_PER_CONN_PROXY_SERVER;
                options[1].Value.pszValue = pServer;

                options[2].dwOption = INTERNET_PER_CONN_PROXY_BYPASS;
                options[2].Value.pszValue = pBypass;

                options[3].dwOption = INTERNET_PER_CONN_AUTOCONFIG_URL;
                options[3].Value.pszValue = pPac;

                int optSize = Marshal.SizeOf(typeof(INTERNET_PER_CONN_OPTION));
                pOptions = Marshal.AllocHGlobal(optSize * options.Length);
                for (int i = 0; i < options.Length; i++)
                {
                    Marshal.StructureToPtr(options[i], IntPtr.Add(pOptions, i * optSize), false);
                }

                var list = new INTERNET_PER_CONN_OPTION_LIST
                {
                    dwSize = Marshal.SizeOf(typeof(INTERNET_PER_CONN_OPTION_LIST)),
                    pszConnection = pConn,
                    dwOptionCount = options.Length,
                    dwOptionError = 0,
                    pOptions = pOptions
                };

                pList = Marshal.AllocHGlobal(list.dwSize);
                Marshal.StructureToPtr(list, pList, false);

                bool ok = InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, pList, list.dwSize);
                if (!ok)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                return true;
            }
            finally
            {
                if (pList != IntPtr.Zero) Marshal.FreeHGlobal(pList);
                if (pOptions != IntPtr.Zero) Marshal.FreeHGlobal(pOptions);
                if (pConn != IntPtr.Zero) Marshal.FreeHGlobal(pConn);
                Marshal.FreeHGlobal(pServer);
                Marshal.FreeHGlobal(pBypass);
                Marshal.FreeHGlobal(pPac);
            }
        }

        public static bool EnsureDirectForConnection(string connectionName, out string detail)
        {
            detail = "";
            if (string.IsNullOrWhiteSpace(connectionName))
            {
                detail = "宽带连接名为空。";
                return false;
            }

            int err;
            bool ok = SetWinInetConnectionOptions(connectionName, PROXY_TYPE_DIRECT, "", "<local>", "", out err);
            if (!ok)
            {
                detail = "设置宽带「" + connectionName + "」为本地直连失败（Win32 错误 " + err + "）。";
                AppLogger.Error(detail);
                return false;
            }

            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
            detail = "已确保宽带「" + connectionName + "」使用本地直连。";
            AppLogger.Info(detail);
            return true;
        }

        public static bool ApplyPostDialNetworkPolicy(YeLinkConfig cfg, out string detail)
        {
            detail = "";
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.ConnectionName))
            {
                detail = "未配置宽带连接名。";
                return false;
            }

            var diag = Diagnose(cfg.ConnectionName);
            bool deadProxy = diag.HasEffectiveSystemProxy && !diag.ProxyPortListening;

            if (deadProxy)
            {
                if (cfg.AutoRescueDeadProxy)
                {
                    detail = ResetToDirectRescue(cfg.ConnectionName);
                    return true;
                }
                bool directOk = EnsureDirectForConnection(cfg.ConnectionName, out detail);
                detail = "检测到系统代理端口未监听（死代理），已将宽带保持为本地直连。";
                return directOk;
            }

            if (!cfg.ProxySyncEnabled)
            {
                if (diag.PppoeProxyEnabled)
                {
                    return EnsureDirectForConnection(cfg.ConnectionName, out detail);
                }
                detail = "宽带「" + cfg.ConnectionName + "」当前为本地直连模式。";
                return true;
            }

            return SyncSystemProxyToPppoe(cfg.ConnectionName, out detail);
        }

        /// <summary>
        /// 统一代理同步入口：主界面按钮、托盘右键、--sync-once 桌面快捷方式、联启代理全部走此管线。
        /// 兼容 HTTP/SOCKS 代理与纯 PAC 自动配置脚本，并在有效代理存在时自动持久化开启 ProxySyncEnabled，防止被看门狗打回直连。
        /// </summary>
        public static bool SyncProxyIntent(YeLinkConfig cfg, bool enablePersistentSync, out string detail, out bool configChanged)
        {
            detail = "";
            configChanged = false;
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.ConnectionName))
            {
                detail = "宽带连接名为空，无法同步代理。";
                return false;
            }

            var preDiag = Diagnose(cfg.ConnectionName);
            bool ok = SyncSystemProxyToPppoe(cfg.ConnectionName, out detail);
            if (!ok) return false;

            if (enablePersistentSync && preDiag.HasEffectiveSystemProxy && preDiag.ProxyPortListening && !cfg.ProxySyncEnabled)
            {
                cfg.ProxySyncEnabled = true;
                ConfigStore.Save(cfg);
                configChanged = true;
                detail += "（已自动开启宽带代理同步，避免被切回直连）";
            }
            return true;
        }

        public static bool SyncSystemProxyToPppoe(string connectionName, out string detail)
        {
            detail = "";
            if (string.IsNullOrWhiteSpace(connectionName))
            {
                detail = "宽带连接名为空，无法同步代理。";
                return false;
            }

            bool sysEnabled = false;
            string sysServer = "";
            string sysBypass = "<local>";
            string sysPac = "";

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
            {
                if (key != null)
                {
                    object en = key.GetValue("ProxyEnable");
                    sysEnabled = en != null && Convert.ToInt32(en) != 0;
                    sysServer = (key.GetValue("ProxyServer") as string ?? "").Trim();
                    string rawBypass = key.GetValue("ProxyOverride") as string;
                    if (!string.IsNullOrWhiteSpace(rawBypass)) sysBypass = rawBypass;
                    sysPac = (key.GetValue("AutoConfigURL") as string ?? "").Trim();
                }
            }

            // 安全门禁：系统代理或本机 PAC 指向未监听的死端口时，绝不把死代理写入宽带连接，防止断网
            if (sysEnabled && !string.IsNullOrEmpty(sysServer) && !CheckProxyPortListening(sysServer))
            {
                int directErr;
                SetWinInetConnectionOptions(connectionName, PROXY_TYPE_DIRECT, "", "<local>", "", out directErr);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
                detail = "检测到系统代理（" + sysServer + "）端口未监听，已拒绝同步死代理并将宽带「" + connectionName + "」保持为本地直连。";
                AppLogger.Warn(detail);
                return true;
            }
            if (!sysEnabled && !string.IsNullOrEmpty(sysPac) && !CheckPacEndpointListening(sysPac))
            {
                int directErr;
                SetWinInetConnectionOptions(connectionName, PROXY_TYPE_DIRECT, "", "<local>", "", out directErr);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
                detail = "检测到本机 PAC 地址（" + sysPac + "）未监听，已拒绝同步并将宽带「" + connectionName + "」保持为本地直连。";
                AppLogger.Warn(detail);
                return true;
            }

            int flags = PROXY_TYPE_DIRECT;
            if (sysEnabled && !string.IsNullOrEmpty(sysServer)) flags |= PROXY_TYPE_PROXY;
            if (!string.IsNullOrEmpty(sysPac)) flags |= PROXY_TYPE_AUTO_PROXY_URL;

            int err;
            bool ok = SetWinInetConnectionOptions(connectionName, flags, sysServer, sysBypass, sysPac, out err);
            if (!ok)
            {
                detail = "WinINet 同步代理失败（Win32 错误 " + err + "）。请确认连接名「" + connectionName + "」存在。";
                AppLogger.Error(detail);
                return false;
            }

            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);

            detail = (flags == PROXY_TYPE_DIRECT)
                ? "已将宽带「" + connectionName + "」同步为本地直连。"
                : "已通过 WinINet 将系统代理（" + (string.IsNullOrEmpty(sysServer) ? sysPac : sysServer) + "）同步到宽带「" + connectionName + "」。";
            AppLogger.Info(detail);
            return true;
        }

        public static string CreateBackupFolder()
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            string dir = Path.Combine(AppMeta.BackupDir, stamp);
            Directory.CreateDirectory(dir);
            try
            {
                if (File.Exists(AppMeta.ConfigPath))
                {
                    File.Copy(AppMeta.ConfigPath, Path.Combine(dir, "config.json.bak"), true);
                }
            }
            catch
            {
            }
            PruneOldBackups(20);
            return dir;
        }

        private static void PruneOldBackups(int maxKeep)
        {
            try
            {
                if (!Directory.Exists(AppMeta.BackupDir)) return;
                var dirs = Directory.GetDirectories(AppMeta.BackupDir)
                    .OrderByDescending(d => Path.GetFileName(d))
                    .ToList();
                if (dirs.Count <= maxKeep) return;

                // 始终保留最近 2 份含 rasphone.pbk.bak 的重要备份
                int pbkKept = 0;
                for (int i = 0; i < dirs.Count; i++)
                {
                    bool hasPbk = File.Exists(Path.Combine(dirs[i], "rasphone.pbk.bak"));
                    if (hasPbk && pbkKept < 2)
                    {
                        pbkKept++;
                        continue;
                    }
                    if (i >= maxKeep)
                    {
                        try { Directory.Delete(dirs[i], true); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        public static void BackupConnectionsRegistry(string backupDir)
        {
            Directory.CreateDirectory(backupDir);
            string regOut = Path.Combine(backupDir, "connections_backup.reg");
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\reg.exe"),
                Arguments = "export \"HKCU\\" + ConnectionsKey + "\" \"" + regOut + "\" /y",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit(10000);
            }
        }

        public static int CleanMojibakeEntries(out string backupDir)
        {
            backupDir = CreateBackupFolder();
            BackupConnectionsRegistry(backupDir);

            var validPbk = new HashSet<string>(
                RasEngine.ListPhonebookEntries().Select(e => e.Name),
                StringComparer.OrdinalIgnoreCase);

            int removed = 0;
            using (RegistryKey connKey = Registry.CurrentUser.OpenSubKey(ConnectionsKey, true))
            {
                if (connKey != null)
                {
                    foreach (string valName in connKey.GetValueNames().ToList())
                    {
                        if (IsSuspectedMojibakeKey(valName, validPbk))
                        {
                            connKey.DeleteValue(valName, false);
                            removed++;
                            AppLogger.Info("已清理代理注册表乱码/孤立项：" + valName);
                        }
                    }
                }
            }

            if (removed > 0)
            {
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
            }
            return removed;
        }

        /// <summary>
        /// 无损迁移中文宽带为独立英文宽带（彻底剥离共享 DialParamsUID）。
        /// 若 YeLink 已有 DPAPI 密码，直接写入新连接完成独立解耦；否则自动带出原账号并引导用户补输一次密码。
        /// </summary>
        public static string MigrateChineseToEnglish(
            string sourceName,
            string targetName,
            YeLinkConfig config,
            out bool needPasswordInput,
            out string detectedUsername)
        {
            needPasswordInput = false;
            detectedUsername = "";
            if (string.IsNullOrWhiteSpace(targetName)) targetName = "Broadband";
            string cleanTarget = targetName.Trim();

            string backupDir = CreateBackupFolder();
            BackupConnectionsRegistry(backupDir);

            string srcWinUser;
            bool srcWinHasPwd;
            RasEngine.ProbeWindowsSavedCredential(sourceName, out srcWinUser, out srcWinHasPwd);
            detectedUsername = srcWinUser ?? "";

            bool newlyCloned = RasEngine.CloneEntryToAscii(sourceName, cleanTarget, backupDir);

            int cleaned = 0;
            var validPbk = new HashSet<string>(
                RasEngine.ListPhonebookEntries().Select(e => e.Name),
                StringComparer.OrdinalIgnoreCase);

            using (RegistryKey connKey = Registry.CurrentUser.OpenSubKey(ConnectionsKey, true))
            {
                if (connKey != null)
                {
                    foreach (string valName in connKey.GetValueNames().ToList())
                    {
                        if (IsSuspectedMojibakeKey(valName, validPbk))
                        {
                            connKey.DeleteValue(valName, false);
                            cleaned++;
                        }
                    }
                }
            }

            // 凭据独立化处理
            var existingTargetDpapi = CredentialService.LoadForConnection(cleanTarget);
            var existingSrcDpapi = CredentialService.LoadForConnection(sourceName);
            CredentialRecord chosenDpapi = existingTargetDpapi ?? existingSrcDpapi;

            string credNote;
            if (chosenDpapi != null && !string.IsNullOrEmpty(chosenDpapi.Username) && !string.IsNullOrEmpty(chosenDpapi.Password))
            {
                CredentialService.SaveForConnection(cleanTarget, chosenDpapi.Username, chosenDpapi.Password);
                int rasErr;
                RasEngine.SetWindowsSavedCredential(cleanTarget, chosenDpapi.Username, chosenDpapi.Password, out rasErr);
                config.UseWindowsSavedCredential = false;
                config.CredentialSourceEntry = "";
                detectedUsername = chosenDpapi.Username;
                credNote = "凭据已自动独立复制到「" + cleanTarget + "」，旧中文连接现已可安全删除";
            }
            else
            {
                string tgtWinUser;
                bool tgtWinHasPwd;
                bool targetOwnWin = RasEngine.ProbeWindowsSavedCredential(cleanTarget, out tgtWinUser, out tgtWinHasPwd) && tgtWinHasPwd && !string.IsNullOrEmpty(tgtWinUser);
                if (targetOwnWin && string.IsNullOrEmpty(RasEngine.FindSharedDialUidPeer(cleanTarget)))
                {
                    config.UseWindowsSavedCredential = true;
                    config.CredentialSourceEntry = "";
                    detectedUsername = tgtWinUser;
                    credNote = "已复用「" + cleanTarget + "」自身保存的独立凭据";
                }
                else
                {
                    config.UseWindowsSavedCredential = false;
                    config.CredentialSourceEntry = srcWinHasPwd ? sourceName : "";
                    needPasswordInput = true;
                    credNote = string.IsNullOrEmpty(detectedUsername)
                        ? "请补充输入一次宽带账号密码，使新连接完全独立"
                        : "已自动识别账号（" + detectedUsername + "），请补输一次密码使新连接完全独立（补录前请暂勿删除旧中文连接）";
                }
            }

            config.ConnectionName = cleanTarget;
            ConfigStore.Save(config);

            string syncMsg;
            ApplyPostDialNetworkPolicy(config, out syncMsg);

            string clonePhrase = newlyCloned
                ? "已克隆独立英文宽带「" + cleanTarget + "」"
                : "已就绪并校验英文宽带「" + cleanTarget + "」（原已存在）";

            string summary = string.Format("迁移完成：{0}，清理 {1} 条乱码项；{2}。（{3}）",
                clonePhrase, cleaned, credNote, syncMsg);
            AppLogger.Info(summary);
            return summary;
        }

        public static string GetLatestBackupTimestamp(bool requirePhonebook)
        {
            if (!Directory.Exists(AppMeta.BackupDir)) return "";
            var dirs = Directory.GetDirectories(AppMeta.BackupDir)
                .OrderByDescending(d => Path.GetFileName(d))
                .ToList();
            foreach (string d in dirs)
            {
                if (!requirePhonebook || File.Exists(Path.Combine(d, "rasphone.pbk.bak")))
                    return Path.GetFileName(d);
            }
            return "";
        }

        public static string RestoreLatestBackup(string restoreKind = "latest")
        {
            if (!Directory.Exists(AppMeta.BackupDir))
                throw new InvalidOperationException("还没有可还原的备份记录。");

            var dirs = Directory.GetDirectories(AppMeta.BackupDir)
                .OrderByDescending(d => Path.GetFileName(d))
                .ToList();
            if (dirs.Count == 0)
                throw new InvalidOperationException("还没有可还原的备份记录。");

            string chosen = null;
            if (string.Equals(restoreKind, "phonebook", StringComparison.OrdinalIgnoreCase))
            {
                chosen = dirs.FirstOrDefault(d => File.Exists(Path.Combine(d, "rasphone.pbk.bak")));
                if (string.IsNullOrEmpty(chosen))
                    throw new InvalidOperationException("没有找到包含电话簿（宽带迁移/删除前）的备份记录。");
            }
            else
            {
                // 默认优先还原最近含电话簿的备份（如果最新备份是自动救网且距今未做其他改动，避免顶掉迁移备份）
                chosen = dirs[0];
            }

            var restored = new List<string>();
            string pbkBak = Path.Combine(chosen, "rasphone.pbk.bak");
            string pbkOriginFile = Path.Combine(chosen, "rasphone_origin.txt");
            if (File.Exists(pbkBak) && File.Exists(pbkOriginFile))
            {
                string originPath = File.ReadAllText(pbkOriginFile, Encoding.UTF8).Trim();
                if (!string.IsNullOrEmpty(originPath))
                {
                    File.Copy(pbkBak, originPath, true);
                    restored.Add("电话簿 rasphone.pbk");
                }
            }

            string regBak = Path.Combine(chosen, "connections_backup.reg");
            if (File.Exists(regBak))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\reg.exe"),
                    Arguments = "import \"" + regBak + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(10000);
                }
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
                restored.Add("代理连接注册表");
            }

            string cfgBak = Path.Combine(chosen, "config.json.bak");
            bool restoredConfig = false;
            if (File.Exists(cfgBak))
            {
                try
                {
                    File.Copy(cfgBak, AppMeta.ConfigPath, true);
                    restored.Add("YeLink 配置");
                    restoredConfig = true;
                }
                catch
                {
                }
            }

            if (restored.Count == 0)
                throw new InvalidOperationException("备份目录 " + Path.GetFileName(chosen) + " 中没有可还原的文件。");

            // 兼容回滚旧版 v1.5 备份（无 config.json.bak）：若还原后的电话簿已不含当前目标连接，自动校准回可用宽带
            string recalibrateNote = "";
            if (!restoredConfig && File.Exists(pbkBak))
            {
                try
                {
                    var curCfg = ConfigStore.Load();
                    var entriesAfter = RasEngine.ListPhonebookEntries().Where(e => e.IsPppoe).ToList();
                    bool stillExists = entriesAfter.Any(e => string.Equals(e.Name, curCfg.ConnectionName, StringComparison.OrdinalIgnoreCase));
                    if (!stillExists && entriesAfter.Count > 0)
                    {
                        var fallback = entriesAfter.FirstOrDefault(e => !e.HasNonAscii) ?? entriesAfter[0];
                        curCfg.ConnectionName = fallback.Name;
                        curCfg.CredentialSourceEntry = "";
                        ConfigStore.Save(curCfg);
                        recalibrateNote = "，已自动将目标连接校准为「" + fallback.Name + "」";
                    }
                }
                catch
                {
                }
            }

            string msg = "已从备份 " + Path.GetFileName(chosen) + " 还原：" + string.Join("、", restored) + recalibrateNote + "。（提示：备份不含 Windows 加密密码，还原后如无法拨号请补输一次密码）";
            AppLogger.Info(msg);
            return msg;
        }

        public static string ResetToDirectRescue(string connectionName)
        {
            string backupDir = CreateBackupFolder();
            BackupConnectionsRegistry(backupDir);

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true))
            {
                if (key != null)
                {
                    key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                    key.SetValue("AutoConfigURL", "", RegistryValueKind.String);
                }
            }

            int lanErr;
            SetWinInetConnectionOptions(null, PROXY_TYPE_DIRECT, "", "<local>", "", out lanErr);
            if (!string.IsNullOrWhiteSpace(connectionName))
            {
                int pppoeErr;
                SetWinInetConnectionOptions(connectionName, PROXY_TYPE_DIRECT, "", "<local>", "", out pppoeErr);
            }
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);

            string summary = "已恢复本地直连：关闭系统失效代理，并将默认网络与宽带均重置为直连（备份：" + Path.GetFileName(backupDir) + "）。";
            AppLogger.Info(summary);
            return summary;
        }

        public static ProbeResult RunConnectivityProbe(string targetConnectionName)
        {
            var diag = Diagnose(targetConnectionName);
            var res = new ProbeResult();

            // 1. Direct probe
            var sw1 = Stopwatch.StartNew();
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://www.msftconnecttest.com/connecttest.txt");
                req.Proxy = null;
                req.Timeout = 4500;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    sw1.Stop();
                    res.DirectOk = ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 400);
                    res.DirectMs = (int)sw1.ElapsedMilliseconds;
                    res.DirectNote = "HTTP " + (int)resp.StatusCode + " · " + res.DirectMs + " ms";
                }
            }
            catch (Exception ex)
            {
                sw1.Stop();
                res.DirectOk = false;
                res.DirectMs = (int)sw1.ElapsedMilliseconds;
                res.DirectNote = "直连失败（" + ex.Message + "）";
            }

            // 2. Proxy probe
            if (!diag.HasEffectiveSystemProxy)
            {
                res.ProxyOk = false;
                res.ProxyMs = 0;
                res.ProxyNote = "当前未开启系统代理";
                return res;
            }

            if (!diag.SystemProxyEnabled || string.IsNullOrWhiteSpace(diag.SystemProxyServer))
            {
                // PAC-only mode
                res.ProxyOk = diag.ProxyPortListening;
                res.ProxySyncWarning = !diag.IsSynced;
                res.ProxyNote = diag.ProxyPortListening
                    ? (diag.IsSynced ? "PAC 已启用并已同步到宽带" : "PAC 已启用，但宽带尚未同步（浏览器可能仍直连）")
                    : "PAC 端口未监听";
                return res;
            }

            string proxyAddr = diag.SystemProxyServer;
            if (proxyAddr.Contains("="))
            {
                string[] parts = proxyAddr.Split(';');
                string picked = parts.FirstOrDefault(p => p.Trim().StartsWith("http=", StringComparison.OrdinalIgnoreCase)) ?? parts[0];
                int eq = picked.IndexOf('=');
                proxyAddr = eq >= 0 ? picked.Substring(eq + 1).Trim() : picked.Trim();
            }
            if (!proxyAddr.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !proxyAddr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                proxyAddr = "http://" + proxyAddr;
            }

            var sw2 = Stopwatch.StartNew();
            try
            {
                var req2 = (HttpWebRequest)WebRequest.Create("https://www.cloudflare.com/cdn-cgi/trace");
                req2.Proxy = new WebProxy(proxyAddr);
                req2.Timeout = 6000;
                using (var resp2 = (HttpWebResponse)req2.GetResponse())
                using (var reader = new StreamReader(resp2.GetResponseStream(), Encoding.UTF8))
                {
                    string body = reader.ReadToEnd();
                    sw2.Stop();
                    string loc = "";
                    foreach (string line in body.Split('\n'))
                    {
                        if (line.StartsWith("loc=")) { loc = line.Substring(4).Trim(); break; }
                    }
                    res.ProxyOk = true;
                    res.ProxyMs = (int)sw2.ElapsedMilliseconds;
                    if (!diag.IsSynced)
                    {
                        res.ProxySyncWarning = true;
                        res.ProxyNote = "代理端口通畅（" + res.ProxyMs + " ms），但宽带未同步，浏览器仍直连";
                    }
                    else
                    {
                        res.ProxyNote = "代理通畅" + (string.IsNullOrEmpty(loc) ? "" : "（出口 " + loc + "）") + " · " + res.ProxyMs + " ms";
                    }
                }
            }
            catch (Exception ex)
            {
                sw2.Stop();
                res.ProxyOk = false;
                res.ProxyMs = (int)sw2.ElapsedMilliseconds;
                res.ProxyNote = "经代理请求失败（" + ex.Message + "）";
            }

            return res;
        }
    }
}
