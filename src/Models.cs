using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace YeLink
{
    public static class AppMeta
    {
        public const string AppName = "YeLink";
        public const string Version = "1.8.0";
        public const string TaskName = "YeLink-AutoDial";
        public const string SingleInstanceMutex = "Local\\YeLink_App_Mutex_v1";
        public const string IoBusyMutex = "Local\\YeLink_IoBusy_Mutex_v1";
        public const string DialMutex = "Local\\YeLink_Dial_Mutex_v1";
        public const string LogMutex = "Local\\YeLink_Log_Mutex_v1";
        public const string ShowWindowEvent = "Local\\YeLink_ShowWindow_Event_v1";
        public const string ShutdownEvent = "Local\\YeLink_Shutdown_Event_v1";
        public const string DefaultDirectProbeUrl = "http://www.msftconnecttest.com/connecttest.txt";
        public const string DefaultProxyProbeUrl = "https://www.cloudflare.com/cdn-cgi/trace";

        /// <summary>
        /// 仅用于 --selftest 等离线隔离场景，避免测试写盘或日志污染用户真实 %LOCALAPPDATA%\YeLink。
        /// </summary>
        public static string DataDirOverride { get; set; }

        public static string DataDir
        {
            get
            {
                string dir = !string.IsNullOrWhiteSpace(DataDirOverride)
                    ? DataDirOverride
                    : Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "YeLink");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string ConfigPath { get { return Path.Combine(DataDir, "config.json"); } }
        public static string SecretPath { get { return Path.Combine(DataDir, "secrets", "credential.dat"); } }
        public static string SecretPathV2 { get { return Path.Combine(DataDir, "secrets", "credentials_v2.dat"); } }
        public static string InstanceMetaPath { get { return Path.Combine(DataDir, "instance.meta"); } }
        public static string LogDir { get { return Path.Combine(DataDir, "logs"); } }
        public static string BackupDir { get { return Path.Combine(DataDir, "backups"); } }
        public static string WebViewDataDir { get { return Path.Combine(DataDir, "webview2"); } }
    }

    [DataContract]
    public class YeLinkConfig
    {
        [DataMember(Name = "connectionName")]
        public string ConnectionName { get; set; }

        [DataMember(Name = "autoDialEnabled")]
        public bool AutoDialEnabled { get; set; }

        [DataMember(Name = "proxySyncEnabled")]
        public bool ProxySyncEnabled { get; set; }

        [DataMember(Name = "checkIntervalSeconds")]
        public int CheckIntervalSeconds { get; set; }

        [DataMember(Name = "retryBaseSeconds")]
        public int RetryBaseSeconds { get; set; }

        [DataMember(Name = "retryMaxSeconds")]
        public int RetryMaxSeconds { get; set; }

        [DataMember(Name = "maxAuthFailures")]
        public int MaxAuthFailures { get; set; }

        [DataMember(Name = "requirePhysicalAdapter")]
        public bool RequirePhysicalAdapter { get; set; }

        [DataMember(Name = "physicalAdapterName")]
        public string PhysicalAdapterName { get; set; }

        [DataMember(Name = "skipWhenOtherPhysicalInternet")]
        public bool SkipWhenOtherPhysicalInternet { get; set; }

        [DataMember(Name = "autostartDelaySeconds")]
        public int AutostartDelaySeconds { get; set; }

        [DataMember(Name = "minimizeToTray")]
        public bool MinimizeToTray { get; set; }

        [DataMember(Name = "theme")]
        public string Theme { get; set; }

        [DataMember(Name = "useWindowsSavedCredential")]
        public bool UseWindowsSavedCredential { get; set; }

        [DataMember(Name = "credentialSourceEntry")]
        public string CredentialSourceEntry { get; set; }

        [DataMember(Name = "bootMode")]
        public string BootMode { get; set; } // oneshot | daemon

        [DataMember(Name = "hasEverConnected")]
        public bool HasEverConnected { get; set; }

        [DataMember(Name = "autoRescueDeadProxy")]
        public bool AutoRescueDeadProxy { get; set; }

        [DataMember(Name = "proxyClientPath")]
        public string ProxyClientPath { get; set; }

        [DataMember(Name = "directProbeUrl")]
        public string DirectProbeUrl { get; set; }

        [DataMember(Name = "proxyProbeUrl")]
        public string ProxyProbeUrl { get; set; }

        [DataMember(Name = "configVersion")]
        public int ConfigVersion { get; set; }

        [DataMember(Name = "quietHoursEnabled")]
        public bool QuietHoursEnabled { get; set; }

        [DataMember(Name = "quietHoursStart")]
        public string QuietHoursStart { get; set; }

        [DataMember(Name = "quietHoursEnd")]
        public string QuietHoursEnd { get; set; }

        [DataMember(Name = "autoReset691AfterQuietHours")]
        public bool AutoReset691AfterQuietHours { get; set; }

        public const int CurrentConfigVersion = 3;
        internal const string DefaultQuietHoursStart = "23:30";
        internal const string DefaultQuietHoursEnd = "06:00";

        public static YeLinkConfig CreateDefault()
        {
            var config = new YeLinkConfig();
            config.SetDefaults();
            return config;
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            SetDefaults();
        }

        private void SetDefaults()
        {
            ConnectionName = "Broadband";
            AutoDialEnabled = true;
            ProxySyncEnabled = false;
            CheckIntervalSeconds = 8;
            RetryBaseSeconds = 5;
            RetryMaxSeconds = 300;
            MaxAuthFailures = 3;
            RequirePhysicalAdapter = true;
            PhysicalAdapterName = "";
            SkipWhenOtherPhysicalInternet = true;
            AutostartDelaySeconds = 5;
            MinimizeToTray = false;
            Theme = "light";
            UseWindowsSavedCredential = false;
            CredentialSourceEntry = "";
            BootMode = "oneshot";
            HasEverConnected = false;
            AutoRescueDeadProxy = false;
            ProxyClientPath = "";
            DirectProbeUrl = AppMeta.DefaultDirectProbeUrl;
            ProxyProbeUrl = AppMeta.DefaultProxyProbeUrl;
            ConfigVersion = CurrentConfigVersion;
            QuietHoursEnabled = false;
            QuietHoursStart = DefaultQuietHoursStart;
            QuietHoursEnd = DefaultQuietHoursEnd;
            AutoReset691AfterQuietHours = true;
        }

        public YeLinkConfig Clone()
        {
            return (YeLinkConfig)MemberwiseClone();
        }

        public static string SanitizeHttpUrl(string candidate, string fallback)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return fallback;
            Uri parsed;
            if (Uri.TryCreate(candidate.Trim(), UriKind.Absolute, out parsed) &&
                (string.Equals(parsed.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
            {
                return parsed.AbsoluteUri;
            }
            return fallback;
        }

        public void Normalize()
        {
            if (ConnectionName == null) ConnectionName = "";
            ConnectionName = ConnectionName.Trim();
            if (PhysicalAdapterName == null) PhysicalAdapterName = "";
            PhysicalAdapterName = PhysicalAdapterName.Trim();
            if (CredentialSourceEntry == null) CredentialSourceEntry = "";
            CredentialSourceEntry = CredentialSourceEntry.Trim();
            if (ProxyClientPath == null) ProxyClientPath = "";
            ProxyClientPath = ProxyClientPath.Trim();
            DirectProbeUrl = SanitizeHttpUrl(DirectProbeUrl, AppMeta.DefaultDirectProbeUrl);
            ProxyProbeUrl = SanitizeHttpUrl(ProxyProbeUrl, AppMeta.DefaultProxyProbeUrl);
            QuietHoursStart = DialSchedulePolicy.NormalizeTimeString(QuietHoursStart, DefaultQuietHoursStart);
            QuietHoursEnd = DialSchedulePolicy.NormalizeTimeString(QuietHoursEnd, DefaultQuietHoursEnd);
            if (CheckIntervalSeconds < 3) CheckIntervalSeconds = 3;
            if (CheckIntervalSeconds > 300) CheckIntervalSeconds = 300;
            if (RetryBaseSeconds < 2) RetryBaseSeconds = 2;
            if (RetryBaseSeconds > 120) RetryBaseSeconds = 120;
            if (RetryMaxSeconds < 30) RetryMaxSeconds = 30;
            if (RetryMaxSeconds > 3600) RetryMaxSeconds = 3600;
            if (MaxAuthFailures < 1) MaxAuthFailures = 1;
            if (MaxAuthFailures > 10) MaxAuthFailures = 10;
            if (AutostartDelaySeconds < 0) AutostartDelaySeconds = 0;
            if (AutostartDelaySeconds > 120) AutostartDelaySeconds = 120;
            if (Theme != "dark") Theme = "light";
            if (BootMode != "daemon") BootMode = "oneshot";
        }
    }

    public static class FileSafe
    {
        public static bool TryRunWithNamedMutex(string mutexName, int timeoutMs, Action action)
        {
            if (action == null) return true;
            Mutex mtx = null;
            bool acquired = false;
            try
            {
                mtx = new Mutex(false, mutexName);
                try
                {
                    acquired = mtx.WaitOne(timeoutMs);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired) return false;
                action();
                return true;
            }
            finally
            {
                if (mtx != null)
                {
                    if (acquired)
                    {
                        try { mtx.ReleaseMutex(); } catch { }
                    }
                    try { mtx.Dispose(); } catch { }
                }
            }
        }

        public static void RunWithIoLock(Action action)
        {
            if (action == null) return;
            if (!TryRunWithNamedMutex(AppMeta.IoBusyMutex, 5000, action))
            {
                // 极端情况下等待超时仍继续执行，保持可用性
                action();
            }
        }

        internal static string BackupPath(string targetPath) { return targetPath + ".bak"; }

        public static void AtomicWriteAllText(string targetPath, string content, Encoding encoding, Action<string> prepareTempFile = null)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                throw new ArgumentException("目标文件路径不能为空。");

            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = targetPath + ".tmp." + Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N");
            string bakPath = BackupPath(targetPath);

            RunWithIoLock(delegate
            {
                try
                {
                    using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var sw = new StreamWriter(fs, encoding ?? new UTF8Encoding(false)))
                    {
                        sw.Write(content ?? "");
                        sw.Flush();
                        fs.Flush(true);
                    }

                    if (prepareTempFile != null)
                    {
                        prepareTempFile(tmpPath);
                    }

                    if (File.Exists(targetPath))
                    {
                        File.Replace(tmpPath, targetPath, bakPath, true);
                    }
                    else
                    {
                        File.Move(tmpPath, targetPath);
                    }
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            });
        }
    }

    public static class JsonHelper
    {
        public static string Serialize<T>(T obj)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream())
            {
                serializer.WriteObject(ms, obj);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T Deserialize<T>(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return (T)serializer.ReadObject(ms);
            }
        }
    }

    public static class ConfigStore
    {
        private static T WithLock<T>(string path, Func<string, T> action)
        {
            string target = Path.GetFullPath(path ?? AppMeta.ConfigPath);
            byte[] key;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                key = sha.ComputeHash(Encoding.UTF8.GetBytes(target.ToUpperInvariant()));
            string mutex = @"Local\YeLink_Config_" + BitConverter.ToString(key).Replace("-", "");
            T result = default(T);
            if (!FileSafe.TryRunWithNamedMutex(mutex, 5000, () => result = action(target)))
                throw new IOException("配置正在被其他 YeLink 进程更新，请稍后重试。");
            return result;
        }

        public static YeLinkConfig Load(string path = null)
        {
            return WithLock(path, target => ReadLocked(target, true));
        }

        internal static YeLinkConfig ReadForBackup()
        {
            return WithLock(null, target => ReadLocked(target, false));
        }

        public static YeLinkConfig Update(Action<YeLinkConfig> change, string path = null)
        {
            return UpdateIf(cfg => { change(cfg); return true; }, path);
        }

        public static YeLinkConfig UpdateIf(Func<YeLinkConfig, bool> change, string path = null)
        {
            return WithLock(path, target =>
            {
                var cfg = ReadLocked(target, false);
                if (change(cfg)) WriteLocked(target, cfg);
                return cfg;
            });
        }

        // Reset and restore deliberately replace all settings under the same lock.
        public static YeLinkConfig Replace(YeLinkConfig replacement, string path = null)
        {
            return WithLock(path, target =>
            {
                try { ReadLocked(target, false); } catch (IOException) { /* Explicit replacement can recover an invalid file. */ }
                var next = replacement.Clone();
                WriteLocked(target, next);
                return next;
            });
        }

        private static YeLinkConfig ReadLocked(string target, bool safeFallback)
        {
            if (!File.Exists(target)) return YeLinkConfig.CreateDefault();
            try
            {
                var cfg = JsonHelper.Deserialize<YeLinkConfig>(File.ReadAllText(target, Encoding.UTF8));
                if (cfg == null) throw new InvalidDataException("配置文件为空。");
                if (cfg.ConfigVersion < YeLinkConfig.CurrentConfigVersion)
                {
                    cfg.ConfigVersion = YeLinkConfig.CurrentConfigVersion;
                    if (safeFallback)
                    {
                        try { WriteLocked(target, cfg); }
                        catch (IOException ex) { AppLogger.Warn("配置升级暂未写回：" + ex.GetType().Name); }
                        catch (UnauthorizedAccessException ex) { AppLogger.Warn("配置升级暂未写回：" + ex.GetType().Name); }
                    }
                }
                cfg.Normalize();
                return cfg;
            }
            catch (Exception ex)
            {
                if (!safeFallback) throw new IOException("无法读取现有配置，已停止写入。", ex);
                AppLogger.Warn("读取配置失败，暂用内存默认配置：" + ex.Message);
                return YeLinkConfig.CreateDefault();
            }
        }

        private static void WriteLocked(string target, YeLinkConfig cfg)
        {
            cfg.Normalize();
            FileSafe.AtomicWriteAllText(target, JsonHelper.Serialize(cfg), new UTF8Encoding(false));
        }
    }

    [DataContract]
    public class PhonebookEntryInfo
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "hasNonAscii")] public bool HasNonAscii { get; set; }
        [DataMember(Name = "phonebookPath")] public string PhonebookPath { get; set; }
        [DataMember(Name = "isAllUsers")] public bool IsAllUsers { get; set; }
        [DataMember(Name = "entryType")] public int EntryType { get; set; } // 5 = PPPoE Broadband
        [DataMember(Name = "isPppoe")] public bool IsPppoe { get; set; }
        [DataMember(Name = "dialParamsUid")] public string DialParamsUid { get; set; }
        [DataMember(Name = "hasSavedCredential")] public bool HasSavedCredential { get; set; }
        [DataMember(Name = "savedUsername")] public string SavedUsername { get; set; }
        [DataMember(Name = "roleTag")] public string RoleTag { get; set; } // current | cred-source | safe-delete | normal
        [DataMember(Name = "canSafeDelete")] public bool CanSafeDelete { get; set; }
    }

    [DataContract]
    public class AdapterInfo
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "description")] public string Description { get; set; }
        [DataMember(Name = "status")] public string Status { get; set; }
        [DataMember(Name = "isPhysical")] public bool IsPhysical { get; set; }
        [DataMember(Name = "isVirtual")] public bool IsVirtual { get; set; }
        [DataMember(Name = "isWifi")] public bool IsWifi { get; set; }
    }

    [DataContract]
    public class RasStatusInfo
    {
        [DataMember(Name = "connected")] public bool Connected { get; set; }
        [DataMember(Name = "queryFailed")] public bool QueryFailed { get; set; }
        [DataMember(Name = "queryErrorCode")] public int QueryErrorCode { get; set; }
        internal int ConnectionErrorCode { get; set; }
        [DataMember(Name = "stateCode")] public int StateCode { get; set; }
        [DataMember(Name = "stateText")] public string StateText { get; set; }
        [DataMember(Name = "ipv4")] public string Ipv4 { get; set; }
        [DataMember(Name = "ipv6")] public string Ipv6 { get; set; }
        [DataMember(Name = "connectionName")] public string ConnectionName { get; set; }
        [DataMember(Name = "activeOtherPppoe")] public string ActiveOtherPppoe { get; set; }
    }

    [DataContract]
    public class ProbeResult
    {
        [DataMember(Name = "directOk")] public bool DirectOk { get; set; }
        [DataMember(Name = "directMs")] public int DirectMs { get; set; }
        [DataMember(Name = "directNote")] public string DirectNote { get; set; }
        [DataMember(Name = "proxyOk")] public bool ProxyOk { get; set; }
        [DataMember(Name = "proxyMs")] public int ProxyMs { get; set; }
        [DataMember(Name = "proxyNote")] public string ProxyNote { get; set; }
        [DataMember(Name = "proxySyncWarning")] public bool ProxySyncWarning { get; set; }
    }

    [DataContract]
    public class ConnectionProxyEntry
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "flags")] public int Flags { get; set; }
        [DataMember(Name = "proxyEnabled")] public bool ProxyEnabled { get; set; }
        [DataMember(Name = "proxyServer")] public string ProxyServer { get; set; }
        [DataMember(Name = "pacUrl")] public string PacUrl { get; set; }
        [DataMember(Name = "isMojibake")] public bool IsMojibake { get; set; }
        [DataMember(Name = "isOrphanNonAscii")] public bool IsOrphanNonAscii { get; set; }
    }

    [DataContract]
    public class ProxyDiagnosticInfo
    {
        [DataMember(Name = "systemProxyEnabled")] public bool SystemProxyEnabled { get; set; }
        [DataMember(Name = "systemProxyServer")] public string SystemProxyServer { get; set; }
        [DataMember(Name = "systemAutoConfigUrl")] public string SystemAutoConfigUrl { get; set; }
        [DataMember(Name = "hasEffectiveSystemProxy")] public bool HasEffectiveSystemProxy { get; set; }
        [DataMember(Name = "proxyPortListening")] public bool ProxyPortListening { get; set; }
        [DataMember(Name = "proxyAllRoutesFailed")] public bool ProxyAllRoutesFailed { get; set; }
        [DataMember(Name = "proxySomeRoutesFailed")] public bool ProxySomeRoutesFailed { get; set; }
        internal ProxyRepairService.ProxyOptions SystemOptions { get; set; }
        [DataMember(Name = "pppoeEntryExists")] public bool PppoeEntryExists { get; set; }
        [DataMember(Name = "pppoeProxyEnabled")] public bool PppoeProxyEnabled { get; set; }
        [DataMember(Name = "pppoeProxyServer")] public string PppoeProxyServer { get; set; }
        [DataMember(Name = "pppoePacUrl")] public string PppoePacUrl { get; set; }
        [DataMember(Name = "isSynced")] public bool IsSynced { get; set; }
        [DataMember(Name = "syncDetail")] public string SyncDetail { get; set; }
        [DataMember(Name = "phonebookReadFailed")] public bool PhonebookReadFailed { get; set; }
        [DataMember(Name = "mojibakeEntries")] public List<string> MojibakeEntries { get; set; }
        [DataMember(Name = "orphanNonAsciiEntries")] public List<string> OrphanNonAsciiEntries { get; set; }
        [DataMember(Name = "connectionEntries")] public List<ConnectionProxyEntry> ConnectionEntries { get; set; }
        [DataMember(Name = "hasBackup")] public bool HasBackup { get; set; }
        [DataMember(Name = "latestBackupTime")] public string LatestBackupTime { get; set; }
        [DataMember(Name = "hasPhonebookBackup")] public bool HasPhonebookBackup { get; set; }
        [DataMember(Name = "latestPhonebookBackupTime")] public string LatestPhonebookBackupTime { get; set; }
    }

    [DataContract]
    public class LogEntry
    {
        [DataMember(Name = "time")] public string Time { get; set; }
        [DataMember(Name = "level")] public string Level { get; set; }
        [DataMember(Name = "message")] public string Message { get; set; }
    }

    [DataContract]
    public class SessionStatsSnapshot
    {
        [DataMember(Name = "connectedSinceUtc")] public string ConnectedSinceUtc { get; set; }
        [DataMember(Name = "currentSessionSeconds")] public long CurrentSessionSeconds { get; set; }
        [DataMember(Name = "todayReconnects")] public int TodayReconnects { get; set; }
        [DataMember(Name = "totalReconnects")] public int TotalReconnects { get; set; }
        [DataMember(Name = "todayDrops")] public int TodayDrops { get; set; }
        [DataMember(Name = "lastDisconnectReason")] public string LastDisconnectReason { get; set; }
        [DataMember(Name = "lastDisconnectTime")] public string LastDisconnectTime { get; set; }
    }

    [DataContract]
    public class AppSnapshot
    {
        [DataMember(Name = "snapshotSeq")] public long SnapshotSeq { get; set; }
        [DataMember(Name = "version")] public string Version { get; set; }
        [DataMember(Name = "config")] public YeLinkConfig Config { get; set; }
        [DataMember(Name = "hasCredential")] public bool HasCredential { get; set; }
        [DataMember(Name = "savedUsername")] public string SavedUsername { get; set; }
        [DataMember(Name = "windowsHasSavedCred")] public bool WindowsHasSavedCred { get; set; }
        [DataMember(Name = "windowsSavedUsername")] public string WindowsSavedUsername { get; set; }
        [DataMember(Name = "credentialMode")] public string CredentialMode { get; set; } // dpapi | windows | none
        [DataMember(Name = "credentialIndependent")] public bool CredentialIndependent { get; set; }
        [DataMember(Name = "credentialSourceEntry")] public string CredentialSourceEntry { get; set; }
        [DataMember(Name = "credentialSourceMissing")] public bool CredentialSourceMissing { get; set; }
        [DataMember(Name = "credentialVaultCorrupted")] public bool CredentialVaultCorrupted { get; set; }
        [DataMember(Name = "credentialError")] public string CredentialError { get; set; }
        [DataMember(Name = "currentConnectionExists")] public bool CurrentConnectionExists { get; set; }
        [DataMember(Name = "rasStatus")] public RasStatusInfo RasStatus { get; set; }
        [DataMember(Name = "phonebookEntries")] public List<PhonebookEntryInfo> PhonebookEntries { get; set; }
        [DataMember(Name = "chineseEntries")] public List<string> ChineseEntries { get; set; }
        [DataMember(Name = "adapters")] public List<AdapterInfo> Adapters { get; set; }
        [DataMember(Name = "proxyDiag")] public ProxyDiagnosticInfo ProxyDiag { get; set; }
        [DataMember(Name = "autostartInstalled")] public bool AutostartInstalled { get; set; }
        [DataMember(Name = "autostartDetail")] public string AutostartDetail { get; set; }
        [DataMember(Name = "autostartPathMismatch")] public bool AutostartPathMismatch { get; set; }
        [DataMember(Name = "autostartCommandPath")] public string AutostartCommandPath { get; set; }
        [DataMember(Name = "conflictingDialer")] public string ConflictingDialer { get; set; }
        [DataMember(Name = "daemonState")] public string DaemonState { get; set; }
        [DataMember(Name = "isDialing")] public bool IsDialing { get; set; }
        [DataMember(Name = "authFailures")] public int AuthFailures { get; set; }
        [DataMember(Name = "boundAdapterMissing")] public bool BoundAdapterMissing { get; set; }
        [DataMember(Name = "boundAdapterStatus")] public string BoundAdapterStatus { get; set; }
        [DataMember(Name = "quietHoursActive")] public bool QuietHoursActive { get; set; }
        [DataMember(Name = "quietHoursSummary")] public string QuietHoursSummary { get; set; }
        [DataMember(Name = "manualPauseActive")] public bool ManualPauseActive { get; set; }
        [DataMember(Name = "authLockoutPaused")] public bool AuthLockoutPaused { get; set; }
        [DataMember(Name = "autoRepairedNotice")] public string AutoRepairedNotice { get; set; }
        [DataMember(Name = "sessionStats")] public SessionStatsSnapshot SessionStats { get; set; }
        [DataMember(Name = "logs")] public List<LogEntry> Logs { get; set; }
    }

    [DataContract]
    public class RpcRequest
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "action")] public string Action { get; set; }
        [DataMember(Name = "operationId", EmitDefaultValue = false)] public string OperationId { get; set; }
        [DataMember(Name = "payload")] public RpcPayload Payload { get; set; }
    }

    [DataContract]
    public class RpcPayload
    {
        [DataMember(Name = "operationId", EmitDefaultValue = false)] public string OperationId { get; set; }
        [DataMember(Name = "credentialConnectionName", EmitDefaultValue = false)] public string CredentialConnectionName { get; set; }
        [DataMember(Name = "connectionName")] public string ConnectionName { get; set; }
        [DataMember(Name = "username")] public string Username { get; set; }
        [DataMember(Name = "password")] public string Password { get; set; }
        [DataMember(Name = "autoDialEnabled")] public bool? AutoDialEnabled { get; set; }
        [DataMember(Name = "proxySyncEnabled")] public bool? ProxySyncEnabled { get; set; }
        [DataMember(Name = "physicalAdapterName")] public string PhysicalAdapterName { get; set; }
        [DataMember(Name = "skipWhenOtherPhysicalInternet")] public bool? SkipWhenOtherPhysicalInternet { get; set; }
        [DataMember(Name = "autostartDelaySeconds")] public int? AutostartDelaySeconds { get; set; }
        [DataMember(Name = "autostartEnabled")] public bool? AutostartEnabled { get; set; }
        [DataMember(Name = "sourceConnection")] public string SourceConnection { get; set; }
        [DataMember(Name = "targetConnection")] public string TargetConnection { get; set; }
        [DataMember(Name = "theme")] public string Theme { get; set; }
        [DataMember(Name = "bootMode")] public string BootMode { get; set; }
        [DataMember(Name = "minimizeToTray")] public bool? MinimizeToTray { get; set; }
        [DataMember(Name = "autoRescueDeadProxy")] public bool? AutoRescueDeadProxy { get; set; }
        [DataMember(Name = "proxyClientPath")] public string ProxyClientPath { get; set; }
        [DataMember(Name = "clearProxyClient")] public bool? ClearProxyClient { get; set; }
        [DataMember(Name = "restoreKind")] public string RestoreKind { get; set; }
        [DataMember(Name = "includeOrphanNonAscii")] public bool? IncludeOrphanNonAscii { get; set; }
        [DataMember(Name = "quietHoursEnabled")] public bool? QuietHoursEnabled { get; set; }
        [DataMember(Name = "quietHoursStart")] public string QuietHoursStart { get; set; }
        [DataMember(Name = "quietHoursEnd")] public string QuietHoursEnd { get; set; }
        [DataMember(Name = "autoReset691AfterQuietHours")] public bool? AutoReset691AfterQuietHours { get; set; }
        [DataMember(Name = "backupId")] public string BackupId { get; set; }
        [DataMember(Name = "paused")] public bool? Paused { get; set; }
    }

    [DataContract]
    public class RpcResponse
    {
        [DataMember(Name = "backups", EmitDefaultValue = false)] public List<BackupEntryInfo> Backups { get; set; }
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "operationId", EmitDefaultValue = false)] public string OperationId { get; set; }
        [DataMember(Name = "outcome", EmitDefaultValue = false)] public string Outcome { get; set; }
        [DataMember(Name = "operationStatus", EmitDefaultValue = false)] public string OperationStatus { get; set; }
        [DataMember(Name = "blockingOperationId", EmitDefaultValue = false)] public string BlockingOperationId { get; set; }
        [DataMember(Name = "blockingOperationAction", EmitDefaultValue = false)] public string BlockingOperationAction { get; set; }
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "message")] public string Message { get; set; }
        [DataMember(Name = "snapshot")] public AppSnapshot Snapshot { get; set; }
        [DataMember(Name = "probe")] public ProbeResult Probe { get; set; }
        [DataMember(Name = "text")] public string Text { get; set; }
        [DataMember(Name = "needPasswordUser")] public string NeedPasswordUser { get; set; }
    }
}
