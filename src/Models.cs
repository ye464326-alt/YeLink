using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace YeLink
{
    public static class AppMeta
    {
        public const string AppName = "YeLink";
        public const string Version = "1.6.0";
        public const string TaskName = "YeLink-AutoDial";
        public const string SingleInstanceMutex = "Local\\YeLink_App_Mutex_v1";
        public const string ShowWindowEvent = "Local\\YeLink_ShowWindow_Event_v1";

        public static string DataDir
        {
            get
            {
                string dir = Path.Combine(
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

        [DataMember(Name = "configVersion")]
        public int ConfigVersion { get; set; }

        public const int CurrentConfigVersion = 2;

        public static YeLinkConfig CreateDefault()
        {
            return new YeLinkConfig
            {
                ConnectionName = "Broadband",
                AutoDialEnabled = true,
                ProxySyncEnabled = false,
                CheckIntervalSeconds = 8,
                RetryBaseSeconds = 5,
                RetryMaxSeconds = 300,
                MaxAuthFailures = 3,
                RequirePhysicalAdapter = true,
                PhysicalAdapterName = "",
                SkipWhenOtherPhysicalInternet = true,
                AutostartDelaySeconds = 5,
                MinimizeToTray = false,
                Theme = "light",
                UseWindowsSavedCredential = false,
                CredentialSourceEntry = "",
                BootMode = "oneshot",
                HasEverConnected = false,
                AutoRescueDeadProxy = true,
                ProxyClientPath = "",
                ConfigVersion = CurrentConfigVersion
            };
        }

        public YeLinkConfig Clone()
        {
            return new YeLinkConfig
            {
                ConnectionName = ConnectionName,
                AutoDialEnabled = AutoDialEnabled,
                ProxySyncEnabled = ProxySyncEnabled,
                CheckIntervalSeconds = CheckIntervalSeconds,
                RetryBaseSeconds = RetryBaseSeconds,
                RetryMaxSeconds = RetryMaxSeconds,
                MaxAuthFailures = MaxAuthFailures,
                RequirePhysicalAdapter = RequirePhysicalAdapter,
                PhysicalAdapterName = PhysicalAdapterName,
                SkipWhenOtherPhysicalInternet = SkipWhenOtherPhysicalInternet,
                AutostartDelaySeconds = AutostartDelaySeconds,
                MinimizeToTray = MinimizeToTray,
                Theme = Theme,
                UseWindowsSavedCredential = UseWindowsSavedCredential,
                CredentialSourceEntry = CredentialSourceEntry,
                BootMode = BootMode,
                HasEverConnected = HasEverConnected,
                AutoRescueDeadProxy = AutoRescueDeadProxy,
                ProxyClientPath = ProxyClientPath,
                ConfigVersion = ConfigVersion
            };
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
        private static readonly object SyncLock = new object();

        public static YeLinkConfig Load(string path = null)
        {
            string target = path ?? AppMeta.ConfigPath;
            lock (SyncLock)
            {
                if (!File.Exists(target))
                {
                    return YeLinkConfig.CreateDefault();
                }
                try
                {
                    string json = File.ReadAllText(target, Encoding.UTF8);
                    YeLinkConfig cfg = JsonHelper.Deserialize<YeLinkConfig>(json);
                    if (cfg == null) cfg = YeLinkConfig.CreateDefault();
                    bool migrated = false;
                    if (cfg.ConfigVersion < YeLinkConfig.CurrentConfigVersion)
                    {
                        // 从 v1.4 及更早版本升级：切回默认本地宽带直连并默认开启死代理自动自愈
                        cfg.ProxySyncEnabled = false;
                        cfg.AutoRescueDeadProxy = true;
                        cfg.ConfigVersion = YeLinkConfig.CurrentConfigVersion;
                        migrated = true;
                    }
                    cfg.Normalize();
                    if (migrated)
                    {
                        try
                        {
                            File.WriteAllText(target, JsonHelper.Serialize(cfg), new UTF8Encoding(false));
                            AppLogger.Info("已将旧版配置升级为默认本地宽带直连模式（死代理自愈已开启）。");
                        }
                        catch { }
                    }
                    return cfg;
                }
                catch
                {
                    return YeLinkConfig.CreateDefault();
                }
            }
        }

        public static void Save(YeLinkConfig config, string path = null)
        {
            string target = path ?? AppMeta.ConfigPath;
            config.Normalize();
            lock (SyncLock)
            {
                string dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonHelper.Serialize(config);
                File.WriteAllText(target, json, new UTF8Encoding(false));
            }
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
    }

    [DataContract]
    public class ProxyDiagnosticInfo
    {
        [DataMember(Name = "systemProxyEnabled")] public bool SystemProxyEnabled { get; set; }
        [DataMember(Name = "systemProxyServer")] public string SystemProxyServer { get; set; }
        [DataMember(Name = "systemAutoConfigUrl")] public string SystemAutoConfigUrl { get; set; }
        [DataMember(Name = "hasEffectiveSystemProxy")] public bool HasEffectiveSystemProxy { get; set; }
        [DataMember(Name = "proxyPortListening")] public bool ProxyPortListening { get; set; }
        [DataMember(Name = "pppoeEntryExists")] public bool PppoeEntryExists { get; set; }
        [DataMember(Name = "pppoeProxyEnabled")] public bool PppoeProxyEnabled { get; set; }
        [DataMember(Name = "pppoeProxyServer")] public string PppoeProxyServer { get; set; }
        [DataMember(Name = "pppoePacUrl")] public string PppoePacUrl { get; set; }
        [DataMember(Name = "isSynced")] public bool IsSynced { get; set; }
        [DataMember(Name = "syncDetail")] public string SyncDetail { get; set; }
        [DataMember(Name = "mojibakeEntries")] public List<string> MojibakeEntries { get; set; }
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
    public class AppSnapshot
    {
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
        [DataMember(Name = "authFailures")] public int AuthFailures { get; set; }
        [DataMember(Name = "logs")] public List<LogEntry> Logs { get; set; }
    }

    [DataContract]
    public class RpcRequest
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "action")] public string Action { get; set; }
        [DataMember(Name = "payload")] public RpcPayload Payload { get; set; }
    }

    [DataContract]
    public class RpcPayload
    {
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
    }

    [DataContract]
    public class RpcResponse
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "message")] public string Message { get; set; }
        [DataMember(Name = "snapshot")] public AppSnapshot Snapshot { get; set; }
        [DataMember(Name = "probe")] public ProbeResult Probe { get; set; }
        [DataMember(Name = "text")] public string Text { get; set; }
        [DataMember(Name = "needPasswordUser")] public string NeedPasswordUser { get; set; }
    }
}
