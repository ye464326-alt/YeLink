using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;

namespace YeLink
{
    [DataContract]
    public class BackupEntryInfo
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "displayTime")] public string DisplayTime { get; set; }
        [DataMember(Name = "hasConfig")] public bool HasConfig { get; set; }
        [DataMember(Name = "hasProxy")] public bool HasProxy { get; set; }
        [DataMember(Name = "hasPhonebook")] public bool HasPhonebook { get; set; }
        [DataMember(Name = "restorableLatest")] public bool RestorableLatest { get; set; }
        [DataMember(Name = "restorablePhonebook")] public bool RestorablePhonebook { get; set; }
        [DataMember(Name = "sizeBytes")] public long SizeBytes { get; set; }
        [DataMember(Name = "note")] public string Note { get; set; }
    }

    public static class BackupStore
    {
        private const string ConfigFile = "config.json.bak";
        private const string RegistryFile = "connections_backup.reg";
        private const string ProxyRootFile = "internet_settings_root.json";
        private const string PhonebookFile = "rasphone.pbk.bak";
        private const string PhonebookOriginFile = "rasphone_origin.txt";
        private const string NoteFile = "note.txt";
        private const int MaxNoteLength = 128;
        private const string TimestampFormat = "yyyyMMdd_HHmmss";
        private static readonly string[] PayloadFiles = { ConfigFile, RegistryFile, ProxyRootFile, PhonebookFile, PhonebookOriginFile };
        private static readonly string[] ProxyRootFields = { "hasProxyEnable", "hasProxyServer", "hasProxyOverride", "hasAutoConfigUrl", "hasAutoDetect" };
        private static readonly Regex SafeIdPattern = new Regex(@"\A[A-Za-z0-9_.-]{1,255}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ReservedIdPattern = new Regex(@"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool IsSafeBackupId(string backupId)
        {
            return HasSafeIdSyntax(backupId) && GetDirectChildPath(AppMeta.BackupDir, backupId) != null;
        }

        public static string ResolveBackupDirectory(string backupId, string backupRoot = null)
        {
            string directory = HasSafeIdSyntax(backupId) ? GetDirectChildPath(backupRoot ?? AppMeta.BackupDir, backupId) : null;
            if (directory == null)
                throw new InvalidOperationException("备份编号无效，请从备份列表中选择。");
            if (!IsLocalDirectory(directory))
                throw new InvalidOperationException("备份目录不存在或无法安全访问：" + backupId);
            return directory;
        }

        public static List<BackupEntryInfo> ListBackups(string backupRoot = null, int maxCount = 30)
        {
            var entries = new List<BackupEntryInfo>();
            if (maxCount <= 0) return entries;
            foreach (string directory in EnumerateNewestFirst(backupRoot ?? AppMeta.BackupDir))
            {
                try
                {
                    if (!PayloadFiles.Any(name => File.Exists(Path.Combine(directory, name)))) continue;
                    BackupEntryInfo entry = InspectBackup(directory);
                    entry.SizeBytes = Directory.GetFiles(directory).Where(IsLocalFile).Sum(file => new FileInfo(file).Length);
                    entry.Note = ReadBackupNote(directory);
                    entries.Add(entry);
                    if (entries.Count == maxCount) break;
                }
                catch (Exception ex)
                {
                    if (!IsExpectedReadFailure(ex)) throw;
                }
            }
            return entries;
        }

        public static string ResolveRestorableBackupDir(string backupId, bool requirePhonebook, string backupRoot = null)
        {
            string root = backupRoot ?? AppMeta.BackupDir;
            if (string.IsNullOrWhiteSpace(backupId))
            {
                string latest = SelectLatestRestorableBackup(root, requirePhonebook);
                if (latest != null) return latest;
                throw new InvalidOperationException(requirePhonebook ? "没有完整的电话簿回滚备份。" : "没有完整的代理回滚备份。");
            }

            string directory = ResolveBackupDirectory(backupId, root);
            BackupEntryInfo entry = InspectBackup(directory);
            if (!(requirePhonebook ? entry.RestorablePhonebook : entry.RestorableLatest))
            {
                string required = requirePhonebook || entry.HasConfig && entry.HasProxy ? "配置、代理和电话簿" : "配置和代理";
                throw new InvalidOperationException("备份「" + backupId + "」缺少有效的" + required + "备份文件，无法还原。");
            }
            return directory;
        }

        public static string FormatBackupDisplayTime(string dirName)
        {
            DateTime timestamp;
            return TryParseTimestamp(dirName, out timestamp)
                ? timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                : dirName ?? "";
        }

        public static void WriteBackupNote(string directory, string note)
        {
            if (string.IsNullOrWhiteSpace(note)) return;
            string label = note.Trim();
            FileSafe.AtomicWriteAllText(Path.Combine(directory, NoteFile), label.Substring(0, Math.Min(label.Length, MaxNoteLength)), new UTF8Encoding(false));
        }

        internal static string CreateConfigBackupFolder()
        {
            return CreateConfigBackupFolder(ConfigStore.ReadForBackup());
        }

        private static string CreateConfigBackupFolder(YeLinkConfig config)
        {
            string stamp = DateTime.Now.ToString(TimestampFormat + "_fff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string directory = Path.Combine(AppMeta.BackupDir, stamp);
            Directory.CreateDirectory(directory);
            FileSafe.AtomicWriteAllText(Path.Combine(directory, ConfigFile), JsonHelper.Serialize(config), new UTF8Encoding(false));
            return directory;
        }

        internal static string CreateSnapshot(bool includePhonebook, string note)
        {
            var config = ConfigStore.ReadForBackup();
            string phonebook = null;
            if (includePhonebook)
            {
                phonebook = RasEngine.ResolvePhonebookPath(config.ConnectionName);
                if (!IsAllowedPhonebookOrigin(phonebook) || !File.Exists(phonebook))
                    throw new InvalidOperationException("找不到当前宽带连接的电话簿，无法创建含电话簿的快照。");
            }

            string directory = CreateConfigBackupFolder(config);
            if (phonebook != null)
            {
                File.Copy(phonebook, Path.Combine(directory, PhonebookFile));
                FileSafe.AtomicWriteAllText(Path.Combine(directory, PhonebookOriginFile), phonebook, new UTF8Encoding(false));
            }
            WriteBackupNote(directory, note);
            string error;
            if (!ProxyRepairService.BackupProxyState(directory, out error))
                throw new InvalidOperationException("创建代理快照失败：" + error);
            return directory;
        }

        internal static string SelectLatestRestorableBackup(string root, bool requirePhonebook)
        {
            foreach (string directory in EnumerateNewestFirst(root))
            {
                BackupEntryInfo entry = InspectBackup(directory);
                if (requirePhonebook ? entry.RestorablePhonebook : entry.RestorableLatest) return directory;
            }
            return null;
        }

        internal static bool IsAllowedPhonebookOrigin(string origin)
        {
            return string.Equals(origin, RasEngine.UserPhonebookPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(origin, RasEngine.AllUsersPhonebookPath, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasSafeIdSyntax(string id)
        {
            return id != null && SafeIdPattern.IsMatch(id) && !id.EndsWith(".", StringComparison.Ordinal) &&
                !id.Contains("..") && !ReservedIdPattern.IsMatch(id);
        }

        private static string GetDirectChildPath(string root, string id)
        {
            try
            {
                string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string child = Path.GetFullPath(Path.Combine(fullRoot + Path.DirectorySeparatorChar, id));
                return string.Equals(fullRoot, Path.GetDirectoryName(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase) && string.Equals(id, Path.GetFileName(child), StringComparison.OrdinalIgnoreCase) ? child : null;
            }
            catch (Exception ex)
            {
                if (!IsExpectedReadFailure(ex) && !(ex is NotSupportedException)) throw;
                return null;
            }
        }

        private static IEnumerable<string> EnumerateNewestFirst(string root)
        {
            try
            {
                if (!Directory.Exists(root)) return new string[0];
                return Directory.GetDirectories(root)
                    .Where(dir => HasSafeIdSyntax(Path.GetFileName(dir)) && IsLocalDirectory(dir))
                    .OrderByDescending(GetSortTime)
                    .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex)
            {
                if (!IsExpectedReadFailure(ex)) throw;
                return new string[0];
            }
        }

        private static DateTime GetSortTime(string directory)
        {
            DateTime timestamp;
            if (TryParseTimestamp(Path.GetFileName(directory), out timestamp)) return timestamp;
            try { return Directory.GetLastWriteTime(directory); }
            catch (Exception ex)
            {
                if (!IsExpectedReadFailure(ex)) throw;
                return DateTime.MinValue;
            }
        }

        private static bool TryParseTimestamp(string id, out DateTime timestamp)
        {
            timestamp = DateTime.MinValue;
            return id != null && id.Length >= 15 && DateTime.TryParseExact(id.Substring(0, 15), TimestampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp);
        }

        private static BackupEntryInfo InspectBackup(string directory)
        {
            string id = Path.GetFileName(directory);
            string phonebook = Path.Combine(directory, PhonebookFile);
            string origin = Path.Combine(directory, PhonebookOriginFile);
            bool hasConfig = CanRead(() => HasValidJson<YeLinkConfig>(Path.Combine(directory, ConfigFile), "configVersion", "connectionName"));
            bool hasProxy = CanRead(() => HasValidProxyBackup(directory));
            bool hasPhonebook = CanRead(() => HasValidPhonebook(phonebook, origin));
            return new BackupEntryInfo
            {
                Id = id,
                DisplayTime = FormatBackupDisplayTime(id),
                HasConfig = hasConfig,
                HasProxy = hasProxy,
                HasPhonebook = hasPhonebook,
                RestorableLatest = hasConfig && hasProxy && (hasPhonebook || !File.Exists(phonebook) && !File.Exists(origin)),
                RestorablePhonebook = hasConfig && hasProxy && hasPhonebook,
                Note = ""
            };
        }

        private static bool HasValidJson<T>(string file, params string[] fields) where T : class
        {
            if (!IsLocalFile(file)) return false;
            string json = File.ReadAllText(file, Encoding.UTF8);
            return JsonHelper.Deserialize<T>(json) != null && fields.All(field => json.Contains("\"" + field + "\""));
        }

        private static bool HasValidProxyBackup(string directory)
        {
            string registryFile = Path.Combine(directory, RegistryFile);
            if (!IsLocalFile(registryFile) || !HasValidJson<InternetSettingsRootBackup>(Path.Combine(directory, ProxyRootFile), ProxyRootFields))
                return false;
            string registry = File.ReadAllText(registryFile);
            return registry.StartsWith("Windows Registry Editor Version 5.00", StringComparison.Ordinal) &&
                registry.IndexOf(@"[HKEY_CURRENT_USER\" + ProxyRepairService.ConnectionsKey + "]", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasValidPhonebook(string phonebook, string originFile)
        {
            if (!IsLocalFile(phonebook) || !IsLocalFile(originFile)) return false;
            string origin = File.ReadAllText(originFile, Encoding.UTF8).Trim();
            if (!IsAllowedPhonebookOrigin(origin)) return false;
            Encoding encoding;
            return RasEngine.ParsePhonebookText(RasEngine.ReadTextDetectEncoding(phonebook, out encoding), phonebook, false).Count > 0;
        }

        private static string ReadBackupNote(string directory)
        {
            string file = Path.Combine(directory, NoteFile);
            if (!IsLocalFile(file)) return "";
            try
            {
                using (var reader = new StreamReader(file, Encoding.UTF8))
                {
                    var buffer = new char[MaxNoteLength];
                    return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length)).Trim();
                }
            }
            catch (Exception ex)
            {
                if (!IsExpectedReadFailure(ex)) throw;
                return "";
            }
        }

        private static bool IsLocalDirectory(string path)
        {
            return CanRead(() => (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory);
        }

        private static bool IsLocalFile(string path)
        {
            return CanRead(() => (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
        }

        private static bool CanRead(Func<bool> read)
        {
            try { return read(); }
            catch (Exception ex)
            {
                if (!IsExpectedReadFailure(ex)) throw;
                return false;
            }
        }

        private static bool IsExpectedReadFailure(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException ||
                ex is ArgumentException || ex is System.Xml.XmlException || ex is System.Security.SecurityException;
        }
    }
}
