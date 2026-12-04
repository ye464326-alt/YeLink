using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace YeLink
{
    [DataContract]
    public class InternetSettingsRootBackup
    {
        [DataMember(Name = "hasProxyEnable")] public bool HasProxyEnable { get; set; }
        [DataMember(Name = "proxyEnable")] public int ProxyEnable { get; set; }
        [DataMember(Name = "hasProxyServer")] public bool HasProxyServer { get; set; }
        [DataMember(Name = "proxyServer")] public string ProxyServer { get; set; }
        [DataMember(Name = "hasProxyOverride")] public bool HasProxyOverride { get; set; }
        [DataMember(Name = "proxyOverride")] public string ProxyOverride { get; set; }
        [DataMember(Name = "hasAutoConfigUrl")] public bool HasAutoConfigUrl { get; set; }
        [DataMember(Name = "autoConfigUrl")] public string AutoConfigUrl { get; set; }
        [DataMember(Name = "hasAutoDetect")] public bool HasAutoDetect { get; set; }
        [DataMember(Name = "autoDetect")] public int AutoDetect { get; set; }
    }

    public static class ProxyRepairService
    {
        private static readonly object ProxyWriteLock = new object();
        private static readonly object DiagnoseCacheLock = new object();
        private static readonly string[] ProxyFingerprintValues = { "ProxyEnable", "ProxyServer", "ProxyOverride", "AutoConfigURL", "AutoDetect" };
        private static long diagnoseCacheRevision;
        private static DiagnoseCacheEntry diagnoseCache;
        private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        internal const string ConnectionsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections";

        private sealed class DiagnoseCacheEntry
        {
            public Tuple<string, string, string> Key;
            public Stopwatch Age;
            public ProxyDiagnosticInfo Result;
        }

        private const int INTERNET_OPTION_REFRESH = 37;
        private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
        private const int INTERNET_OPTION_PER_CONNECTION_OPTION = 75;

        private const int INTERNET_PER_CONN_FLAGS = 1;
        private const int INTERNET_PER_CONN_FLAGS_UI = 10;
        private const int INTERNET_PER_CONN_PROXY_SERVER = 2;
        private const int INTERNET_PER_CONN_PROXY_BYPASS = 3;
        private const int INTERNET_PER_CONN_AUTOCONFIG_URL = 4;

        private const int PROXY_TYPE_DIRECT = 0x00000001;
        private const int PROXY_TYPE_PROXY = 0x00000002;
        private const int PROXY_TYPE_AUTO_PROXY_URL = 0x00000004;
        internal const int PROXY_TYPE_AUTO_DETECT = 0x00000008;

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

        [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetQueryOptionW(IntPtr internet, int option, IntPtr buffer, ref int size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr memory);

        internal sealed class ProxyOptions
        {
            public int Flags;
            public string Server;
            public string Bypass;
            public string Pac;

            public bool SameAs(ProxyOptions other)
            {
                return other != null && Flags == other.Flags &&
                    string.Equals(Server ?? "", other.Server ?? "", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Bypass ?? "", other.Bypass ?? "", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Pac ?? "", other.Pac ?? "", StringComparison.Ordinal);
            }
        }

        internal sealed class ProxyHealth
        {
            public readonly Dictionary<string, bool?> Routes = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
            public bool AnyListening { get { return Routes.Values.Any(v => v == true); } }
            public bool AllFailed { get { return Routes.Count > 0 && Routes.Values.All(v => v == false); } }
            public bool HasFailure { get { return Routes.Values.Any(v => v == false); } }
        }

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
            catch (Exception ex)
            {
                AppLogger.Warn("解析代理连接二进制数据失败（" + name + "）：" + ex.Message);
            }

            bool isMojibake = IsConfirmedMojibakeKey(name, validPhonebookNames);
            bool isOrphanNonAscii = IsOrphanNonAsciiKey(name, validPhonebookNames);
            return new ConnectionProxyEntry
            {
                Name = name,
                Flags = flags,
                ProxyEnabled = (flags & (PROXY_TYPE_PROXY | PROXY_TYPE_AUTO_PROXY_URL | PROXY_TYPE_AUTO_DETECT)) != 0,
                ProxyServer = proxy,
                PacUrl = pac,
                IsMojibake = isMojibake,
                IsOrphanNonAscii = isOrphanNonAscii
            };
        }

        /// <summary>
        /// 明确乱码特征项（空电话簿集合时一律返回 false，杜绝误删正常中文连接）。
        /// </summary>
        public static bool IsConfirmedMojibakeKey(string keyName, HashSet<string> validPhonebookNames)
        {
            if (string.IsNullOrWhiteSpace(keyName)) return false;
            if (BuiltinConnectionValues.Contains(keyName)) return false;
            if (validPhonebookNames == null || validPhonebookNames.Count == 0) return false;
            if (validPhonebookNames.Contains(keyName)) return false;

            return keyName.Contains("锟") || keyName.IndexOf('\uFFFD') >= 0 || keyName.Contains("瀹") || keyName.Contains("杩");
        }

        /// <summary>
        /// 不在当前电话簿中的孤立非 ASCII 键名（待用户确认后才允许清理，绝不自动删除）。
        /// </summary>
        public static bool IsOrphanNonAsciiKey(string keyName, HashSet<string> validPhonebookNames)
        {
            if (string.IsNullOrWhiteSpace(keyName)) return false;
            if (BuiltinConnectionValues.Contains(keyName)) return false;
            if (validPhonebookNames == null || validPhonebookNames.Count == 0) return false;
            if (validPhonebookNames.Contains(keyName)) return false;
            if (IsConfirmedMojibakeKey(keyName, validPhonebookNames)) return false;

            return RasEngine.HasNonAscii(keyName);
        }

        public static bool IsSuspectedMojibakeKey(string keyName, HashSet<string> validPhonebookNames)
        {
            return IsConfirmedMojibakeKey(keyName, validPhonebookNames);
        }

        private static bool ReadSystemProxyRoot(out bool sysEnabled, out string sysServer, out string sysBypass, out string sysPac)
        {
            sysEnabled = false;
            sysServer = "";
            sysBypass = "";
            sysPac = "";
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
                {
                    if (key == null) return false;
                    object en = key.GetValue("ProxyEnable");
                    sysEnabled = en != null && Convert.ToInt32(en) != 0;
                    sysServer = (key.GetValue("ProxyServer") as string ?? "").Trim();
                    string rawBypass = key.GetValue("ProxyOverride") as string;
                    if (!string.IsNullOrWhiteSpace(rawBypass)) sysBypass = rawBypass;
                    sysPac = (key.GetValue("AutoConfigURL") as string ?? "").Trim();
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("读取系统代理根键失败：" + ex.Message);
                return false;
            }
        }

        private static ConnectionProxyEntry ReadSingleConnectionEntry(string connectionName, HashSet<string> validPbk)
        {
            if (string.IsNullOrWhiteSpace(connectionName)) return null;
            try
            {
                using (RegistryKey connKey = Registry.CurrentUser.OpenSubKey(ConnectionsKey, false))
                {
                    if (connKey == null) return null;
                    foreach (string valName in connKey.GetValueNames())
                    {
                        if (!string.Equals(valName, connectionName, StringComparison.OrdinalIgnoreCase)) continue;
                        byte[] blob = connKey.GetValue(valName) as byte[];
                        if (blob != null) return ParseConnectionBlob(valName, blob, validPbk);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("回读连接代理注册表项失败（" + connectionName + "）：" + ex.Message);
            }
            return null;
        }

        public static ProxyDiagnosticInfo Diagnose(string targetConnectionName, List<PhonebookEntryInfo> preloadedEntries = null)
        {
            return GetDiagnosis(targetConnectionName, 0, ReadSystemProxyFingerprint, () => DiagnoseCore(targetConnectionName, preloadedEntries));
        }

        public static ProxyDiagnosticInfo DiagnoseCached(string targetConnection, int maxAgeMs = 12000)
        {
            return DiagnoseCached(targetConnection, maxAgeMs, ReadSystemProxyFingerprint, () => DiagnoseCore(targetConnection, null));
        }

        internal static ProxyDiagnosticInfo DiagnoseCached(string targetConnection, int maxAgeMs,
            Func<string> readFingerprint, Func<ProxyDiagnosticInfo> diagnose)
        {
            return GetDiagnosis(targetConnection, maxAgeMs, readFingerprint, diagnose);
        }

        public static void InvalidateDiagnoseCache()
        {
            lock (DiagnoseCacheLock)
            {
                diagnoseCache = null;
                diagnoseCacheRevision++;
            }
        }

        private static ProxyDiagnosticInfo GetDiagnosis(string targetConnection, int maxAgeMs,
            Func<string> readFingerprint, Func<ProxyDiagnosticInfo> diagnose)
        {
            long revision;
            string fingerprint;
            Tuple<string, string, string> key;
            lock (DiagnoseCacheLock)
            {
                fingerprint = readFingerprint();
                key = Tuple.Create(AppMeta.DataDir, targetConnection ?? "", fingerprint);
                if (fingerprint != null && diagnoseCache != null && diagnoseCache.Key.Equals(key) &&
                    diagnoseCache.Age.Elapsed.TotalMilliseconds < maxAgeMs)
                    return diagnoseCache.Result;
                revision = ++diagnoseCacheRevision;
            }

            ProxyDiagnosticInfo result = diagnose();
            lock (DiagnoseCacheLock)
            {
                // An overlapping refresh or mutation must not publish an older diagnosis.
                if (revision == diagnoseCacheRevision && fingerprint != null)
                    diagnoseCache = new DiagnoseCacheEntry { Key = key, Age = Stopwatch.StartNew(), Result = result };
            }
            return result;
        }

        private static string ReadSystemProxyFingerprint()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
                {
                    if (key == null) return "";
                    var fingerprint = new StringBuilder();
                    foreach (string name in ProxyFingerprintValues)
                    {
                        object value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        if (value == null)
                        {
                            fingerprint.Append('-');
                            continue;
                        }
                        var bytes = value as byte[];
                        var strings = value as string[];
                        string raw = bytes != null ? Convert.ToBase64String(bytes) :
                            strings != null ? string.Join("\0", strings) : Convert.ToString(value, CultureInfo.InvariantCulture);
                        fingerprint.Append(value.GetType().Name).Append(':').Append(raw.Length).Append(':').Append(raw);
                    }
                    return fingerprint.ToString();
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException) && !(ex is System.Security.SecurityException)) throw;
                return null;
            }
        }

        private static ProxyDiagnosticInfo DiagnoseCore(string targetConnectionName, List<PhonebookEntryInfo> preloadedEntries)
        {
            ProxyOptions system;
            bool readSystem = TryReadSystemOptions(out system);
            bool sysEnabled = readSystem && (system.Flags & PROXY_TYPE_PROXY) != 0;
            string sysServer = readSystem ? system.Server : "";
            string sysPac = readSystem ? system.Pac : "";

            bool pbkReadFailed = false;
            var pbkList = preloadedEntries ?? RasEngine.ListPhonebookEntries(out pbkReadFailed);
            var validPbk = pbkReadFailed
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(pbkList.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);

            var entries = new List<ConnectionProxyEntry>();
            var mojibakes = new List<string>();
            var orphans = new List<string>();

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
                        else if (parsed.IsOrphanNonAscii) orphans.Add(valName);
                    }
                }
            }

            ConnectionProxyEntry pppoe = null;
            if (!string.IsNullOrWhiteSpace(targetConnectionName))
            {
                pppoe = entries.FirstOrDefault(e =>
                    string.Equals(e.Name, targetConnectionName, StringComparison.OrdinalIgnoreCase));
            }

            var health = readSystem ? EvaluateProxyHealth(system, CheckProxyEndpointListening, CheckPacEndpointListening) : new ProxyHealth();
            bool sysHasAnyProxy = readSystem && HasProxy(system.Flags);
            ProxyOptions target = null;
            bool targetRead = pppoe != null && TryReadConnectionOptions(targetConnectionName, out target);
            bool isSynced = readSystem && (targetRead
                ? system.SameAs(target)
                : pppoe == null && !sysHasAnyProxy);
            string syncDetail = !readSystem ? "无法读取系统代理配置。" :
                isSynced ? "系统与宽带代理设置一致。" :
                targetRead ? "宽带代理模式或参数与系统配置不同。" : "尚未读取到目标宽带代理设置。";

            string latestBackup = GetLatestBackupTimestamp(false);
            string latestPbkBackup = GetLatestBackupTimestamp(true);

            return new ProxyDiagnosticInfo
            {
                SystemProxyEnabled = sysEnabled,
                SystemProxyServer = sysServer,
                SystemAutoConfigUrl = sysPac,
                HasEffectiveSystemProxy = sysHasAnyProxy,
                ProxyPortListening = health.AnyListening,
                ProxyAllRoutesFailed = health.AllFailed,
                ProxySomeRoutesFailed = health.HasFailure,
                SystemOptions = system,
                PppoeEntryExists = pppoe != null,
                PppoeProxyEnabled = pppoe != null && pppoe.ProxyEnabled,
                PppoeProxyServer = pppoe != null ? pppoe.ProxyServer : "",
                PppoePacUrl = pppoe != null ? pppoe.PacUrl : "",
                IsSynced = isSynced,
                SyncDetail = syncDetail,
                PhonebookReadFailed = pbkReadFailed,
                MojibakeEntries = mojibakes,
                OrphanNonAsciiEntries = orphans,
                ConnectionEntries = entries,
                HasBackup = !string.IsNullOrEmpty(latestBackup),
                LatestBackupTime = latestBackup ?? "",
                HasPhonebookBackup = !string.IsNullOrEmpty(latestPbkBackup),
                LatestPhonebookBackupTime = latestPbkBackup ?? ""
            };
        }

        public static bool IsProxyServerAlive(string proxyServer)
        {
            var endpoints = ParseProxyEndpoints(proxyServer);
            return endpoints.Count > 0 && endpoints.Values.Any(CheckProxyEndpointListening);
        }

        private static bool HasProxy(int flags)
        {
            return (flags & (PROXY_TYPE_PROXY | PROXY_TYPE_AUTO_PROXY_URL | PROXY_TYPE_AUTO_DETECT)) != 0;
        }

        internal static Dictionary<string, string> ParseProxyEndpoints(string value)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in (value ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = part.IndexOf('=');
                string protocol = separator < 0 ? "*" : part.Substring(0, separator).Trim();
                string endpoint = part.Substring(separator + 1).Trim();
                if (protocol.Length != 0 && endpoint.Length != 0)
                    result[protocol] = endpoint;
            }
            return result;
        }

        internal static ProxyHealth EvaluateProxyHealth(ProxyOptions options, Func<string, bool> probe, Func<string, bool?> probePac)
        {
            var health = new ProxyHealth();
            if ((options.Flags & PROXY_TYPE_PROXY) != 0)
            {
                var endpoints = ParseProxyEndpoints(options.Server);
                foreach (var endpoint in endpoints)
                    health.Routes[endpoint.Key] = probe(endpoint.Value);
                if (endpoints.Count == 0) health.Routes["代理"] = null;
            }
            if ((options.Flags & PROXY_TYPE_AUTO_PROXY_URL) != 0)
                health.Routes["PAC"] = probePac(options.Pac);
            if ((options.Flags & PROXY_TYPE_AUTO_DETECT) != 0)
                health.Routes["自动检测"] = null;
            return health;
        }

        private static bool? CheckPacEndpointListening(string pacUrl)
        {
            Uri url;
            if (!Uri.TryCreate(pacUrl, UriKind.Absolute, out url) || !url.IsLoopback || url.IsFile || url.Port <= 0)
                return null;
            return ProbeTcpEndpoint(url.Host, url.Port, 500);
        }

        private static bool CheckProxyEndpointListening(string endpoint)
        {
            Uri url;
            string uriText = endpoint.Contains("://") ? endpoint : "http://" + endpoint;
            if (!Uri.TryCreate(uriText, UriKind.Absolute, out url) || string.IsNullOrWhiteSpace(url.Host))
                return false;
            int port = url.Port;
            if (port <= 0 && url.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase)) port = 1080;
            return port > 0 && port <= 65535 && ProbeTcpEndpoint(url.Host, port, 500);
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
                // 端口探测超时或拒绝连接属于预期失败路径，直接返回 false
            }
            return false;
        }

        private static bool TryReadSystemOptions(out ProxyOptions profile)
        {
            profile = null;
            bool enabled;
            string server, bypass, pac;
            ProxyOptions native;
            if (!ReadSystemProxyRoot(out enabled, out server, out bypass, out pac) ||
                !TryReadConnectionOptions(null, out native)) return false;
            int flags = PROXY_TYPE_DIRECT | (native.Flags & PROXY_TYPE_AUTO_DETECT);
            if (enabled) flags |= PROXY_TYPE_PROXY;
            if (!string.IsNullOrEmpty(pac)) flags |= PROXY_TYPE_AUTO_PROXY_URL;
            profile = new ProxyOptions
            {
                Flags = flags,
                Server = enabled ? server : "",
                Bypass = enabled ? bypass : "",
                Pac = pac
            };
            return true;
        }

        private static bool TryReadConnectionOptions(string name, out ProxyOptions result)
        {
            return ReadConnectionOptions(name, INTERNET_PER_CONN_FLAGS_UI, out result) ||
                ReadConnectionOptions(name, INTERNET_PER_CONN_FLAGS, out result);
        }

        private static bool ReadConnectionOptions(string name, int flagsOption, out ProxyOptions result)
        {
            result = null;
            int[] options = { flagsOption, INTERNET_PER_CONN_PROXY_SERVER, INTERNET_PER_CONN_PROXY_BYPASS, INTERNET_PER_CONN_AUTOCONFIG_URL };
            int stride = Marshal.SizeOf(typeof(INTERNET_PER_CONN_OPTION));
            int size = Marshal.SizeOf(typeof(INTERNET_PER_CONN_OPTION_LIST));
            IntPtr array = IntPtr.Zero, buffer = IntPtr.Zero, connection = IntPtr.Zero;
            int initialized = 0;
            try
            {
                array = Marshal.AllocHGlobal(stride * options.Length);
                for (; initialized < options.Length; initialized++)
                    Marshal.StructureToPtr(new INTERNET_PER_CONN_OPTION { dwOption = options[initialized] }, IntPtr.Add(array, initialized * stride), false);
                connection = string.IsNullOrEmpty(name) ? IntPtr.Zero : Marshal.StringToHGlobalUni(name);
                var list = new INTERNET_PER_CONN_OPTION_LIST
                {
                    dwSize = size, pszConnection = connection, dwOptionCount = options.Length, pOptions = array
                };
                buffer = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(list, buffer, false);
                if (!InternetQueryOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, buffer, ref size))
                    return false;
                result = new ProxyOptions
                {
                    Flags = ReadOption(array, 0, stride).Value.dwValue,
                    Server = Marshal.PtrToStringUni(ReadOption(array, 1, stride).Value.pszValue) ?? "",
                    Bypass = Marshal.PtrToStringUni(ReadOption(array, 2, stride).Value.pszValue) ?? "",
                    Pac = Marshal.PtrToStringUni(ReadOption(array, 3, stride).Value.pszValue) ?? ""
                };
                return true;
            }
            finally
            {
                if (array != IntPtr.Zero)
                {
                    for (int i = 1; i < initialized; i++)
                    {
                        IntPtr ptr = ReadOption(array, i, stride).Value.pszValue;
                        if (ptr != IntPtr.Zero) GlobalFree(ptr);
                    }
                    Marshal.FreeHGlobal(array);
                }
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (connection != IntPtr.Zero) Marshal.FreeHGlobal(connection);
            }
        }

        private static INTERNET_PER_CONN_OPTION ReadOption(IntPtr array, int index, int stride)
        {
            return (INTERNET_PER_CONN_OPTION)Marshal.PtrToStructure(IntPtr.Add(array, index * stride), typeof(INTERNET_PER_CONN_OPTION));
        }

        private static bool SetWinInetConnectionOptions(string connectionName, int flags, string proxyServer, string proxyBypass, string pacUrl, out int win32Error)
        {
            win32Error = 0;
            var options = new INTERNET_PER_CONN_OPTION[4];
            options[0].dwOption = INTERNET_PER_CONN_FLAGS;
            options[0].Value.dwValue = flags;

            IntPtr pServer = Marshal.StringToHGlobalUni(proxyServer ?? "");
            IntPtr pBypass = Marshal.StringToHGlobalUni(proxyBypass ?? "");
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

            lock (ProxyWriteLock)
            {
                return WriteVerifiedConnection(connectionName, new ProxyOptions { Flags = PROXY_TYPE_DIRECT }, out detail);
            }
        }

        /// <summary>
        /// 拨号后出口策略：绝不在拨号瞬间零容差清空用户全局系统代理。
        /// 发现死代理时仅把宽带连接本身保持为本地直连；全局代理自愈由后台 15 秒去抖看门狗（需用户手动开启）或用户点击按钮触发。
        /// </summary>
        public static bool ApplyPostDialNetworkPolicy(YeLinkConfig cfg, out string detail)
        {
            detail = "";
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.ConnectionName))
            {
                detail = "未配置宽带连接名。";
                return false;
            }

            var diag = Diagnose(cfg.ConnectionName);
            bool deadProxy = diag.ProxyAllRoutesFailed;

            if (deadProxy && !cfg.ProxySyncEnabled)
            {
                string directDetail;
                bool directOk = EnsureDirectForConnection(cfg.ConnectionName, out directDetail);
                detail = directOk
                    ? "检测到系统代理端口未监听，已将宽带保持为本地直连（未改动系统全局代理设置）。"
                    : directDetail;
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

            if (deadProxy)
            {
                if (TryRepairAffectedConnection(cfg.ConnectionName, diag.SystemOptions, out detail)) return true;
                detail = "已确认系统代理失效，保留当前宽带配置，等待代理恢复。";
                return false;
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
                bool enabled = false;
                try
                {
                    ConfigStore.UpdateIf(latest =>
                    {
                        if (latest.ProxySyncEnabled || !string.Equals(latest.ConnectionName, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                            return false;
                        latest.ProxySyncEnabled = true;
                        enabled = true;
                        return true;
                    });
                }
                finally { InvalidateDiagnoseCache(); }
                configChanged = enabled;
                if (enabled) detail += "（已自动开启宽带代理同步，避免被切回直连）";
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

            lock (ProxyWriteLock)
            {
                ProxyOptions system;
                if (!TryReadSystemOptions(out system))
                {
                    detail = "无法读取 Windows 系统代理配置，已停止同步。";
                    return false;
                }
                var health = EvaluateProxyHealth(system, CheckProxyEndpointListening, CheckPacEndpointListening);
                if (health.HasFailure)
                {
                    detail = "至少一条代理路径未监听，已停止同步，请检查相应协议端口。";
                    return false;
                }
                return WriteVerifiedConnection(connectionName, system, out detail);
            }
        }

        internal static bool MatchProxyReadback(ProxyOptions expected, ProxyOptions actual, bool recordExists)
        {
            return recordExists && expected.SameAs(actual);
        }

        private static bool WriteVerifiedConnection(string connectionName, ProxyOptions desired, out string detail)
        {
            try
            {
                int error;
                if (!SetWinInetConnectionOptions(connectionName, desired.Flags, desired.Server, desired.Bypass, desired.Pac, out error))
                {
                    detail = "WinINet 写入宽带代理失败（错误 " + error + "）。";
                    return false;
                }
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
                ProxyOptions current;
                bool exists = ReadSingleConnectionEntry(connectionName, null) != null;
                if (!TryReadConnectionOptions(connectionName, out current) || !MatchProxyReadback(desired, current, exists))
                {
                    detail = "WinINet 写入后无法确认目标宽带代理配置，或回读项目不一致。";
                    return false;
                }
                detail = HasProxy(desired.Flags) ? "已同步并核对宽带代理设置。" : "已核对宽带直连设置。";
                return true;
            }
            finally { InvalidateDiagnoseCache(); }
        }

        internal static bool CanRepairAffectedProxy(ProxyOptions observed, ProxyOptions current, ProxyOptions target, ProxyHealth health)
        {
            return observed != null && health.AllFailed && observed.SameAs(current) && current.SameAs(target);
        }

        internal static bool TryRepairAffectedConnection(string connectionName, ProxyOptions observed, out string detail)
        {
            detail = "";
            lock (ProxyWriteLock)
            {
                ProxyOptions current, target, beforeWrite;
                if (ReadSingleConnectionEntry(connectionName, null) == null ||
                    !TryReadSystemOptions(out current) || !TryReadConnectionOptions(connectionName, out target)) return false;
                var health = EvaluateProxyHealth(current, CheckProxyEndpointListening, CheckPacEndpointListening);
                if (!CanRepairAffectedProxy(observed, current, target, health)) return false;
                string backupDir = CreateBackupFolder();
                string error;
                if (!BackupProxyState(backupDir, out error))
                {
                    detail = "无法备份代理设置，保留当前宽带配置。";
                    return false;
                }
                if (!TryReadSystemOptions(out beforeWrite) || !current.SameAs(beforeWrite) ||
                    !TryReadConnectionOptions(connectionName, out target) || !current.SameAs(target) ||
                    !EvaluateProxyHealth(beforeWrite, CheckProxyEndpointListening, CheckPacEndpointListening).AllFailed) return false;
                return WriteVerifiedConnection(connectionName, new ProxyOptions { Flags = PROXY_TYPE_DIRECT }, out detail);
            }
        }

        public static string CreateBackupFolder()
        {
            lock (ProxyWriteLock)
            {
                try
                {
                    string directory = BackupStore.CreateConfigBackupFolder();
                    PruneOldBackups(20);
                    return directory;
                }
                finally { InvalidateDiagnoseCache(); }
            }
        }

        public static string CreateBackupSnapshot(bool includePhonebook = false)
        {
            return CreateBackupSnapshot(includePhonebook, "手动快照");
        }

        public static string CreateBackupSnapshot(bool includePhonebook, string note)
        {
            lock (ProxyWriteLock)
            {
                try
                {
                    string directory = BackupStore.CreateSnapshot(includePhonebook, note);
                    PruneOldBackups(20);
                    return directory;
                }
                finally { InvalidateDiagnoseCache(); }
            }
        }

        /// <summary>
        /// 备份轮转保留策略（F-13）：
        /// 始终保留：最近 maxKeep 份 + 最早一份基线 + 每天首份 + 最近 2 份含 rasphone.pbk.bak 的备份。
        /// </summary>
        internal static void PruneOldBackups(int maxKeep, string overrideRoot = null)
        {
            try
            {
                string root = overrideRoot ?? AppMeta.BackupDir;
                if (!Directory.Exists(root)) return;
                var dirs = Directory.GetDirectories(root)
                    .OrderByDescending(d => Path.GetFileName(d))
                    .ToList();
                if (dirs.Count <= maxKeep) return;

                var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 1. 最近 maxKeep 份
                for (int i = 0; i < Math.Min(maxKeep, dirs.Count); i++)
                {
                    protectedSet.Add(dirs[i]);
                }

                // 2. 最早一份干净基线（防止故障期把原始恢复点吃掉）
                protectedSet.Add(dirs[dirs.Count - 1]);

                // 3. 每天最早一份（按目录名前 8 位 yyyyMMdd 分组）
                var dailyFirst = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = dirs.Count - 1; i >= 0; i--)
                {
                    string name = Path.GetFileName(dirs[i]) ?? "";
                    if (name.Length >= 8)
                    {
                        string day = name.Substring(0, 8);
                        if (!dailyFirst.ContainsKey(day))
                        {
                            dailyFirst[day] = dirs[i];
                            protectedSet.Add(dirs[i]);
                        }
                    }
                }

                // 4. 最近 2 份含 rasphone.pbk.bak 的重要备份
                int pbkKept = 0;
                for (int i = 0; i < dirs.Count; i++)
                {
                    if (File.Exists(Path.Combine(dirs[i], "rasphone.pbk.bak")))
                    {
                        protectedSet.Add(dirs[i]);
                        pbkKept++;
                        if (pbkKept >= 2) break;
                    }
                }

                foreach (string d in dirs)
                {
                    if (!protectedSet.Contains(d))
                    {
                        try { Directory.Delete(d, true); }
                        catch (Exception ex) { AppLogger.Warn("清理旧备份目录失败（" + d + "）：" + ex.Message); }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("执行备份轮转清理异常：" + ex.Message);
            }
            finally { InvalidateDiagnoseCache(); }
        }

        public static bool BackupConnectionsRegistry(string backupDir)
        {
            try
            {
                Directory.CreateDirectory(backupDir);
                string regOut = Path.Combine(backupDir, "connections_backup.reg");
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\reg.exe"),
                    Arguments = "export \"HKCU\\" + ConnectionsKey + "\" \"" + regOut + "\" /y",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                using (Process p = Process.Start(psi))
                {
                    if (p == null)
                    {
                        AppLogger.Error("无法启动 reg.exe 导出代理连接备份。");
                        return false;
                    }
                    string errText = "";
                    var tErr = System.Threading.Tasks.Task.Factory.StartNew(() => p.StandardError.ReadToEnd());
                    bool exited = p.WaitForExit(10000);
                    if (!exited)
                    {
                        try { p.Kill(); } catch { }
                        AppLogger.Error("reg.exe 导出 Connections 备份超时（10s）。");
                        return false;
                    }
                    try { if (tErr.Wait(2000) && !tErr.IsFaulted) errText = tErr.Result; } catch { }
                    if (p.ExitCode != 0)
                    {
                        AppLogger.Error("reg.exe 导出 Connections 备份失败（退出码 " + p.ExitCode + "）：" + (errText ?? "").Trim());
                        return false;
                    }
                }

                var fi = new FileInfo(regOut);
                if (!fi.Exists || fi.Length == 0)
                {
                    AppLogger.Error("reg.exe 导出成功但 connections_backup.reg 不存在或为空。");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error("备份 Connections 注册表异常：" + ex.Message);
                return false;
            }
            finally { InvalidateDiagnoseCache(); }
        }

        public static bool BackupInternetSettingsRoot(string backupDir, out string error)
        {
            error = "";
            try
            {
                Directory.CreateDirectory(backupDir);
                var snap = new InternetSettingsRootBackup();
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false))
                {
                    if (key == null)
                    {
                        error = "无法打开 Internet Settings 注册表键。";
                        AppLogger.Error("备份系统代理根值失败：" + error);
                        return false;
                    }

                    object vEnable = key.GetValue("ProxyEnable");
                    if (vEnable != null) { snap.HasProxyEnable = true; snap.ProxyEnable = Convert.ToInt32(vEnable); }

                    object vServer = key.GetValue("ProxyServer");
                    if (vServer != null) { snap.HasProxyServer = true; snap.ProxyServer = vServer.ToString(); }

                    object vOverride = key.GetValue("ProxyOverride");
                    if (vOverride != null) { snap.HasProxyOverride = true; snap.ProxyOverride = vOverride.ToString(); }

                    object vPac = key.GetValue("AutoConfigURL");
                    if (vPac != null) { snap.HasAutoConfigUrl = true; snap.AutoConfigUrl = vPac.ToString(); }

                    object vDetect = key.GetValue("AutoDetect");
                    if (vDetect != null) { snap.HasAutoDetect = true; snap.AutoDetect = Convert.ToInt32(vDetect); }
                }

                string outPath = Path.Combine(backupDir, "internet_settings_root.json");
                string json = JsonHelper.Serialize(snap);
                FileSafe.AtomicWriteAllText(outPath, json, new UTF8Encoding(false));
                var fi = new FileInfo(outPath);
                if (!fi.Exists || fi.Length == 0)
                {
                    error = "internet_settings_root.json 写入后为空。";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLogger.Error("备份系统代理根值失败：" + ex.Message);
                return false;
            }
            finally { InvalidateDiagnoseCache(); }
        }

        public static bool BackupProxyState(string backupDir, out string error)
        {
            error = "";
            if (!BackupConnectionsRegistry(backupDir))
            {
                error = "导出 Connections 注册表备份失败（reg.exe 未成功生成非空文件）。";
                return false;
            }
            string rootErr;
            if (!BackupInternetSettingsRoot(backupDir, out rootErr))
            {
                error = "导出系统代理根值快照失败：" + rootErr;
                return false;
            }

            try
            {
                string fp = ComputeProxyBackupFingerprint(backupDir);
                FileSafe.AtomicWriteAllText(Path.Combine(backupDir, "fingerprint.txt"), fp, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("写入备份指纹失败：" + ex.Message);
            }
            finally { InvalidateDiagnoseCache(); }
            return true;
        }

        private static string ComputeProxyBackupFingerprint(string backupDir)
        {
            using (var sha = SHA256.Create())
            using (var ms = new MemoryStream())
            {
                string[] parts = new[] { "connections_backup.reg", "internet_settings_root.json", "rasphone.pbk.bak", "config.json.bak" };
                foreach (string name in parts)
                {
                    string p = Path.Combine(backupDir, name);
                    if (File.Exists(p))
                    {
                        byte[] nameBytes = Encoding.UTF8.GetBytes(name + "|");
                        ms.Write(nameBytes, 0, nameBytes.Length);
                        byte[] data = File.ReadAllBytes(p);
                        ms.Write(data, 0, data.Length);
                    }
                }
                byte[] hash = sha.ComputeHash(ms.ToArray());
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string DeduplicateBackupFolderIfUnchanged(string newBackupDir)
        {
            try
            {
                if (File.Exists(Path.Combine(newBackupDir, "rasphone.pbk.bak"))) return newBackupDir;
                string newFpPath = Path.Combine(newBackupDir, "fingerprint.txt");
                if (!File.Exists(newFpPath)) return newBackupDir;
                string newFp = File.ReadAllText(newFpPath, Encoding.UTF8).Trim();
                if (string.IsNullOrEmpty(newFp)) return newBackupDir;

                var dirs = Directory.GetDirectories(AppMeta.BackupDir)
                    .OrderByDescending(d => Path.GetFileName(d))
                    .Where(d => !string.Equals(d, newBackupDir, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (dirs.Count == 0) return newBackupDir;

                string prevFpPath = Path.Combine(dirs[0], "fingerprint.txt");
                if (File.Exists(prevFpPath))
                {
                    string prevFp = File.ReadAllText(prevFpPath, Encoding.UTF8).Trim();
                    if (string.Equals(newFp, prevFp, StringComparison.OrdinalIgnoreCase))
                    {
                        try { Directory.Delete(newBackupDir, true); } catch { }
                        return dirs[0];
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("备份内容去重检查异常：" + ex.Message);
            }
            return newBackupDir;
        }

        public static int CleanMojibakeEntries(out string backupDir, bool includeOrphanNonAscii = false)
        {
            lock (ProxyWriteLock)
            {
                try
                {
                    bool pbkReadFailed;
                    var pbkEntries = RasEngine.ListPhonebookEntries(out pbkReadFailed);
                    var validPbk = new HashSet<string>(
                        pbkEntries.Select(e => e.Name),
                        StringComparer.OrdinalIgnoreCase);

                    if (pbkReadFailed || validPbk.Count == 0)
                    {
                        backupDir = "";
                        AppLogger.Warn("电话簿读取失败或条目为空，已中止注册表乱码清理以防误删正常中文连接。");
                        return 0;
                    }

                    backupDir = CreateBackupFolder();
                    string bakErr;
                    if (!BackupProxyState(backupDir, out bakErr))
                    {
                        throw new InvalidOperationException("清理前备份注册表失败，已中止删除操作：" + bakErr);
                    }

                    int removed = 0;
                    using (RegistryKey connKey = Registry.CurrentUser.OpenSubKey(ConnectionsKey, true))
                    {
                        if (connKey != null)
                        {
                            foreach (string valName in connKey.GetValueNames().ToList())
                            {
                                bool match = IsConfirmedMojibakeKey(valName, validPbk) ||
                                    (includeOrphanNonAscii && IsOrphanNonAsciiKey(valName, validPbk));
                                if (match)
                                {
                                    connKey.DeleteValue(valName, false);
                                    removed++;
                                    AppLogger.Info("已清理代理注册表异常项：" + valName);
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
                finally { InvalidateDiagnoseCache(); }
            }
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
            lock (ProxyWriteLock)
            {
                try
                {
                    return MigrateWithBackup(sourceName, targetName, config, out needPasswordInput, out detectedUsername);
                }
                finally { InvalidateDiagnoseCache(); }
            }
        }

        private static string MigrateWithBackup(string sourceName, string targetName, YeLinkConfig config,
            out bool needPasswordInput, out string detectedUsername)
        {
            needPasswordInput = false;
            detectedUsername = "";
            if (string.IsNullOrWhiteSpace(targetName)) targetName = "Broadband";
            string cleanTarget = targetName.Trim();

            var chosenDpapi = PreflightMigration(sourceName, cleanTarget);

            string backupDir = CreateBackupFolder();
            string bakErr;
            if (!BackupProxyState(backupDir, out bakErr))
            {
                throw new InvalidOperationException("迁移前备份代理注册表失败，已中止迁移：" + bakErr);
            }

            string srcWinUser;
            bool srcWinHasPwd;
            RasEngine.ProbeWindowsSavedCredential(sourceName, out srcWinUser, out srcWinHasPwd);
            detectedUsername = srcWinUser ?? "";

            bool newlyCloned = RasEngine.CloneEntryToAscii(sourceName, cleanTarget, backupDir);

            int cleaned = 0;
            bool pbkReadFailed;
            var validPbk = new HashSet<string>(
                RasEngine.ListPhonebookEntries(out pbkReadFailed).Select(e => e.Name),
                StringComparer.OrdinalIgnoreCase);

            // 迁移时仅在电话簿读取可靠且非空时，清理明确乱码特征项（绝不自动删孤立中文项）
            if (!pbkReadFailed && validPbk.Count > 0)
            {
                lock (ProxyWriteLock)
                {
                    using (RegistryKey connKey = Registry.CurrentUser.OpenSubKey(ConnectionsKey, true))
                    {
                        if (connKey != null)
                        {
                            foreach (string valName in connKey.GetValueNames().ToList())
                            {
                                if (IsConfirmedMojibakeKey(valName, validPbk))
                                {
                                    connKey.DeleteValue(valName, false);
                                    cleaned++;
                                }
                            }
                        }
                    }
                }
            }

            string credNote;
            if (chosenDpapi != null && !string.IsNullOrEmpty(chosenDpapi.Username) && !string.IsNullOrEmpty(chosenDpapi.Password))
            {
                CredentialService.SaveForConnection(cleanTarget, chosenDpapi.Username, chosenDpapi.Password);
                int rasErr;
                bool rasOk = RasEngine.SetWindowsSavedCredential(cleanTarget, chosenDpapi.Username, chosenDpapi.Password, out rasErr);
                config.UseWindowsSavedCredential = false;
                config.CredentialSourceEntry = "";
                detectedUsername = chosenDpapi.Username;
                if (rasOk)
                {
                    credNote = "凭据已自动独立复制到「" + cleanTarget + "」，旧中文连接现已可安全删除";
                }
                else
                {
                    string detail = RasEngine.DescribeCredentialWriteError(rasErr);
                    AppLogger.Warn("迁移时同步写入 Windows RAS 凭据失败：" + detail);
                    credNote = "DPAPI 独立凭据已复制到「" + cleanTarget + "」（Windows 系统拨号凭据同步失败：" + detail + "）";
                }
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

            config = ConfigStore.Update(latest =>
            {
                if (!string.Equals(latest.ConnectionName, cleanTarget, StringComparison.OrdinalIgnoreCase))
                    latest.HasEverConnected = false;
                latest.ConnectionName = cleanTarget;
                latest.UseWindowsSavedCredential = config.UseWindowsSavedCredential;
                latest.CredentialSourceEntry = config.CredentialSourceEntry;
            });

            string syncMsg;
            ApplyPostDialNetworkPolicy(config, out syncMsg);

            string clonePhrase = newlyCloned
                ? "已克隆独立英文宽带「" + cleanTarget + "」"
                : "已就绪并校验英文宽带「" + cleanTarget + "」（原已存在）";

            string summary = string.Format("迁移完成：{0}，清理 {1} 条明确乱码项；{2}。（{3}）",
                clonePhrase, cleaned, credNote, syncMsg);
            AppLogger.Info("宽带迁移已完成，清理明确乱码项 " + cleaned + " 条。");
            return summary;
        }

        internal static CredentialRecord PreflightMigration(string sourceName, string cleanTarget, string fixturePhonebook = null)
        {
            RasEngine.ValidateMigrationEntries(sourceName, cleanTarget, fixturePhonebook);
            var sourceCredential = CredentialService.LoadForConnectionDetailed(sourceName, promoteLegacy: false);
            var targetCredential = CredentialService.LoadForConnectionDetailed(cleanTarget, promoteLegacy: false, allowUnboundLegacy: false);
            if (sourceCredential.Status == CredentialReadStatus.Unreadable)
                throw new InvalidOperationException(sourceCredential.ErrorMessage);
            if (targetCredential.Status == CredentialReadStatus.Unreadable)
                throw new InvalidOperationException(targetCredential.ErrorMessage);
            return targetCredential.Record ?? sourceCredential.Record;
        }

        public static string GetLatestBackupTimestamp(bool requirePhonebook)
        {
            string candidate = SelectRestorableBackup(AppMeta.BackupDir, requirePhonebook);
            return candidate == null ? "" : Path.GetFileName(candidate);
        }

        internal static string SelectRestorableBackup(string root, bool requirePhonebook)
        {
            return BackupStore.SelectLatestRestorableBackup(root, requirePhonebook);
        }

        private static bool RestoreInternetSettingsRoot(string rootJsonPath, out string error)
        {
            error = "";
            try
            {
                string json = File.ReadAllText(rootJsonPath, Encoding.UTF8);
                var snap = JsonHelper.Deserialize<InternetSettingsRootBackup>(json);
                if (snap == null)
                {
                    error = "代理根值快照内容无效。";
                    return false;
                }

                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true))
                {
                    if (key == null)
                    {
                        error = "无法以写权限打开 Internet Settings 注册表键。";
                        return false;
                    }

                    if (snap.HasProxyEnable) key.SetValue("ProxyEnable", snap.ProxyEnable, RegistryValueKind.DWord);
                    else key.DeleteValue("ProxyEnable", false);

                    if (snap.HasProxyServer) key.SetValue("ProxyServer", snap.ProxyServer ?? "", RegistryValueKind.String);
                    else key.DeleteValue("ProxyServer", false);

                    if (snap.HasProxyOverride) key.SetValue("ProxyOverride", snap.ProxyOverride ?? "", RegistryValueKind.String);
                    else key.DeleteValue("ProxyOverride", false);

                    if (snap.HasAutoConfigUrl) key.SetValue("AutoConfigURL", snap.AutoConfigUrl ?? "", RegistryValueKind.String);
                    else key.DeleteValue("AutoConfigURL", false);

                    if (snap.HasAutoDetect) key.SetValue("AutoDetect", snap.AutoDetect, RegistryValueKind.DWord);
                    else key.DeleteValue("AutoDetect", false);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLogger.Error("还原系统代理根值失败：" + ex.Message);
                return false;
            }
        }

        public static string RestoreLatestBackup(string restoreKind = "latest")
        {
            return RestoreBackupById(null, restoreKind);
        }

        public static string RestoreBackupById(string backupId, string restoreKind)
        {
            lock (ProxyWriteLock)
            {
                try
                {
                    bool requirePhonebook = string.Equals(restoreKind, "phonebook", StringComparison.OrdinalIgnoreCase);
                    string chosen = BackupStore.ResolveRestorableBackupDir(backupId, requirePhonebook);

                    var restored = new List<string>();
                    var failures = new List<string>();

                    string pbkBak = Path.Combine(chosen, "rasphone.pbk.bak");
                    string pbkOriginFile = Path.Combine(chosen, "rasphone_origin.txt");
                    if (File.Exists(pbkBak) && File.Exists(pbkOriginFile))
                    {
                        string originPath = File.ReadAllText(pbkOriginFile, Encoding.UTF8).Trim();
                        if (BackupStore.IsAllowedPhonebookOrigin(originPath))
                        {
                            int preservedNew = RasEngine.MergeRestorePhonebook(pbkBak, originPath);
                            restored.Add(preservedNew > 0
                                ? ("电话簿 rasphone.pbk（已保留 " + preservedNew + " 个新建连接）")
                                : "电话簿 rasphone.pbk");
                        }
                        else
                        {
                            failures.Add("电话簿还原目标路径校验失败");
                        }
                    }

                    string regBak = Path.Combine(chosen, "connections_backup.reg");
                    if (File.Exists(regBak))
                    {
                        var fi = new FileInfo(regBak);
                        if (fi.Length == 0)
                        {
                            failures.Add("代理连接注册表备份为空");
                        }
                        else
                        {
                            var psi = new ProcessStartInfo
                            {
                                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\reg.exe"),
                                Arguments = "import \"" + regBak + "\"",
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                RedirectStandardError = true
                            };
                            using (Process p = Process.Start(psi))
                            {
                                string errText = "";
                                var tErr = System.Threading.Tasks.Task.Factory.StartNew(() => p.StandardError.ReadToEnd());
                                bool exited = p.WaitForExit(10000);
                                if (!exited)
                                {
                                    try { p.Kill(); } catch { }
                                    failures.Add("导入代理连接注册表超时");
                                }
                                else
                                {
                                    try { if (tErr.Wait(2000) && !tErr.IsFaulted) errText = tErr.Result; } catch { }
                                    if (p.ExitCode != 0)
                                    {
                                        failures.Add("导入代理连接注册表失败（退出码 " + p.ExitCode + "）");
                                        AppLogger.Error("reg.exe import 失败（退出码 " + p.ExitCode + "）：" + (errText ?? "").Trim());
                                    }
                                    else
                                    {
                                        restored.Add("代理连接注册表");
                                    }
                                }
                            }
                        }
                    }

                    string rootBak = Path.Combine(chosen, "internet_settings_root.json");
                    if (File.Exists(rootBak))
                    {
                        string rootErr;
                        if (RestoreInternetSettingsRoot(rootBak, out rootErr))
                        {
                            restored.Add("系统代理根设置");
                        }
                        else
                        {
                            failures.Add("系统代理根设置还原失败：" + rootErr);
                        }
                    }

                    if (restored.Any(r => r.Contains("代理")))
                    {
                        InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                        InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
                    }

                    string cfgBak = Path.Combine(chosen, "config.json.bak");
                    if (File.Exists(cfgBak))
                    {
                        try
                        {
                            string cfgRaw = File.ReadAllText(cfgBak, Encoding.UTF8);
                            var savedConfig = JsonHelper.Deserialize<YeLinkConfig>(cfgRaw);
                            if (savedConfig == null) throw new InvalidDataException("配置备份为空。");
                            ConfigStore.Replace(savedConfig);
                            restored.Add("YeLink 配置");
                        }
                        catch (Exception ex)
                        {
                            failures.Add("YeLink 配置还原失败：" + ex.Message);
                        }
                    }

                    if (restored.Count == 0)
                    {
                        string failReason = failures.Count > 0 ? ("：" + string.Join("；", failures)) : "中没有可还原的文件。";
                        throw new InvalidOperationException("备份目录 " + Path.GetFileName(chosen) + " 还原失败" + failReason);
                    }

                    string failSuffix = failures.Count > 0 ? ("；部分项失败：" + string.Join("；", failures)) : "";
                    string msg = "已从备份 " + Path.GetFileName(chosen) + " 还原：" + string.Join("、", restored) + failSuffix + "。（提示：备份不含 Windows 加密密码，还原后如无法拨号请补输一次密码）";
                    if (failures.Count > 0) AppLogger.Warn(msg);
                    else AppLogger.Info(msg);
                    return msg;
                }
                finally { InvalidateDiagnoseCache(); }
            }
        }

        public static string ResetToDirectRescue(string connectionName)
        {
            bool allOk;
            return ResetToDirectRescue(connectionName, out allOk);
        }

        public static string ResetToDirectRescue(string connectionName, out bool allSucceeded)
        {
            allSucceeded = false;
            lock (ProxyWriteLock)
            {
                try
                {
                    string backupDir = CreateBackupFolder();
                    string bakErr;
                    if (!BackupProxyState(backupDir, out bakErr))
                    {
                        throw new InvalidOperationException("重置代理前备份失败（已中止修改，系统代理未受影响）：" + bakErr);
                    }
                    backupDir = DeduplicateBackupFolderIfUnchanged(backupDir);

                    var failures = new List<string>();

                    // 1. 清空系统根代理配置并回读核验
                    try
                    {
                        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true))
                        {
                            if (key == null)
                            {
                                failures.Add("无法打开 Internet Settings 写入权限");
                            }
                            else
                            {
                                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                                key.SetValue("AutoConfigURL", "", RegistryValueKind.String);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add("写入系统代理根键失败（" + ex.Message + "）");
                    }

                    // 2. 重置默认网络（LAN）为直连
                    int lanErr;
                    if (!SetWinInetConnectionOptions(null, PROXY_TYPE_DIRECT, "", "<local>", "", out lanErr))
                    {
                        failures.Add("重置默认网络直连失败（Win32 错误 " + lanErr + "）");
                    }

                    // 3. 重置目标宽带为直连
                    if (!string.IsNullOrWhiteSpace(connectionName))
                    {
                        int pppoeErr;
                        if (!SetWinInetConnectionOptions(connectionName, PROXY_TYPE_DIRECT, "", "<local>", "", out pppoeErr))
                        {
                            failures.Add("重置宽带「" + connectionName + "」直连失败（Win32 错误 " + pppoeErr + "）");
                        }
                    }

                    InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                    InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);

                    // 4. 回读验证系统代理根键确实已关闭
                    bool afterEn;
                    string afterServer;
                    string afterBypass;
                    string afterPac;
                    if (!ReadSystemProxyRoot(out afterEn, out afterServer, out afterBypass, out afterPac))
                    {
                        failures.Add("回读验证系统代理根键失败");
                    }
                    else if (afterEn || !string.IsNullOrEmpty(afterPac))
                    {
                        failures.Add("回读校验发现系统代理仍处于启用状态（可能被其他程序或策略立即覆写）");
                    }

                    if (failures.Count == 0)
                    {
                        allSucceeded = true;
                        string summary = "已恢复本地直连并完成回读校验（完整代理备份：" + Path.GetFileName(backupDir) + "，可随时在「代理修护 → 回滚备份」一键恢复原代理）。";
                        AppLogger.Info(summary);
                        return summary;
                    }
                    else
                    {
                        allSucceeded = false;
                        string summary = "恢复本地直连仅部分完成：" + string.Join("；", failures) + "（备份：" + Path.GetFileName(backupDir) + "）。";
                        AppLogger.Warn(summary);
                        return summary;
                    }
                }
                finally { InvalidateDiagnoseCache(); }
            }
        }

        public static ProbeResult RunConnectivityProbe(string targetConnectionName)
        {
            var cfg = YeLinkConfig.CreateDefault();
            cfg.ConnectionName = targetConnectionName;
            return RunConnectivityProbe(cfg);
        }

        public static ProbeResult RunConnectivityProbe(YeLinkConfig cfg)
        {
            string targetConnectionName = cfg != null ? cfg.ConnectionName : "";
            string directUrl = YeLinkConfig.SanitizeHttpUrl(cfg != null ? cfg.DirectProbeUrl : null, AppMeta.DefaultDirectProbeUrl);
            string proxyUrl = YeLinkConfig.SanitizeHttpUrl(cfg != null ? cfg.ProxyProbeUrl : null, AppMeta.DefaultProxyProbeUrl);

            var diag = Diagnose(targetConnectionName);
            var res = new ProbeResult();

            int elapsed;
            string status;
            res.DirectOk = TryHttpProbe(directUrl, null, true, out elapsed, out status);
            res.DirectMs = elapsed;
            res.DirectNote = "系统默认路由（请求禁用代理） · " + status;

            var options = diag.SystemOptions;
            if (options == null)
            {
                res.ProxyNote = "无法读取系统代理设置，未验证代理出口。";
                return res;
            }
            if (!diag.HasEffectiveSystemProxy)
            {
                res.ProxyNote = "系统未配置代理路径。";
                return res;
            }
            var endpoints = ParseProxyEndpoints(options.Server);
            Uri requestUrl = new Uri(proxyUrl);
            string endpoint;
            if ((options.Flags & PROXY_TYPE_PROXY) == 0 ||
                (!endpoints.TryGetValue(requestUrl.Scheme, out endpoint) && !endpoints.TryGetValue("*", out endpoint)))
            {
                res.ProxyNote = UnverifiedProxyNote(options, CheckPacEndpointListening(options.Pac));
                return res;
            }

            Uri proxy;
            string address = endpoint.Contains("://") ? endpoint : "http://" + endpoint;
            if (!Uri.TryCreate(address, UriKind.Absolute, out proxy) || proxy.Scheme != "http" || proxy.UserInfo.Length != 0)
            {
                res.ProxyNote = "该代理协议或认证形式未实测。";
                return res;
            }

            var explicitProxy = new WebProxy(proxy);
            if (explicitProxy.IsBypassed(requestUrl))
            {
                res.ProxyNote = "探测地址会绕过代理，未验证代理出口。";
                return res;
            }
            res.ProxyOk = TryHttpProbe(proxyUrl, explicitProxy, false, out elapsed, out status);
            res.ProxyMs = elapsed;
            res.ProxySyncWarning = !diag.IsSynced;
            res.ProxyNote = "显式 " + requestUrl.Scheme.ToUpperInvariant() + " 代理请求 · " + status +
                (diag.IsSynced ? "。未绑定指定宽带。" : "。目标宽带代理设置尚未同步。");
            return res;
        }

        internal static string UnverifiedProxyNote(ProxyOptions options, bool? pacListening)
        {
            if ((options.Flags & PROXY_TYPE_AUTO_PROXY_URL) != 0)
            {
                if (!pacListening.HasValue) return "PAC 地址已配置，未读取脚本或验证代理出口。";
                return pacListening.Value
                    ? "仅验证本机 PAC 端口在监听，代理出口还未实测。"
                    : "本机 PAC 端口未监听，代理出口还未实测。";
            }
            return (options.Flags & PROXY_TYPE_AUTO_DETECT) != 0
                ? "已启用自动检测，未执行自动代理发现或验证出口。"
                : "探测 URL 对应的协议未配置代理，未验证代理出口。";
        }

        private const int MaxProbeBodyChars = 512;

        internal static bool EvaluateDirectProbeResponse(string url, int statusCode, string responseBody, out string note)
        {
            if (statusCode < 200 || statusCode >= 300)
            {
                note = "HTTP " + statusCode;
                if (statusCode == 301 || statusCode == 302 || statusCode == 303 || statusCode == 307 || statusCode == 308)
                    note += "（可能存在校园网网页认证拦截）";
                return false;
            }

            if (IsConnectTestUrl(url))
            {
                string body = responseBody ?? "";
                if (body.Length > MaxProbeBodyChars) body = body.Substring(0, MaxProbeBodyChars);
                if (!string.Equals(body.Trim(), "Microsoft Connect Test", StringComparison.OrdinalIgnoreCase))
                {
                    note = "返回非预期页面（可能被校园网认证页劫持）";
                    return false;
                }
            }
            note = "直连探测成功";
            return true;
        }

        private static bool IsConnectTestUrl(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                (string.Equals(uri.Host, "www.msftconnecttest.com", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Host, "msftconnecttest.com", StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(uri.AbsolutePath, "/connecttest.txt", StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadProbeBody(HttpWebResponse response)
        {
            using (Stream stream = response.GetResponseStream())
            {
                if (stream == null) return "";
                using (var reader = new StreamReader(stream, Encoding.UTF8, true, MaxProbeBodyChars))
                {
                    var buffer = new char[MaxProbeBodyChars];
                    return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
                }
            }
        }

        private static bool TryHttpProbe(string url, IWebProxy proxy, bool direct, out int elapsed, out string status)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Proxy = proxy;
                request.Timeout = 4500;
                request.ReadWriteTimeout = 4500;
                request.AllowAutoRedirect = false;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    int code = (int)response.StatusCode;
                    bool success = code >= 200 && code < 300;
                    if (direct)
                    {
                        string body = success && IsConnectTestUrl(url) ? ReadProbeBody(response) : null;
                        success = EvaluateDirectProbeResponse(url, code, body, out status);
                    }
                    else status = "HTTP " + code;
                    elapsed = (int)sw.ElapsedMilliseconds;
                    status += " · " + elapsed + " ms";
                    return success;
                }
            }
            catch (WebException ex)
            {
                elapsed = (int)sw.ElapsedMilliseconds;
                using (WebResponse response = ex.Response)
                {
                    var http = response as HttpWebResponse;
                    if (direct && http != null)
                    {
                        EvaluateDirectProbeResponse(url, (int)http.StatusCode, null, out status);
                        status += " · " + elapsed + " ms";
                    }
                    else status = "请求失败（" + ex.Status + "，" + elapsed + " ms）";
                }
                return false;
            }
            catch (IOException)
            {
                elapsed = (int)sw.ElapsedMilliseconds;
                status = "读取探测响应失败（" + elapsed + " ms）";
                return false;
            }
        }
    }
}
