using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace YeLink
{
    [DataContract]
    public class CredentialRecord
    {
        [DataMember(Name = "version")] public int Version { get; set; }
        [DataMember(Name = "connectionName")] public string ConnectionName { get; set; }
        [DataMember(Name = "username")] public string Username { get; set; }
        [DataMember(Name = "password")] public string Password { get; set; }
        [DataMember(Name = "updatedAt")] public string UpdatedAt { get; set; }
    }

    [DataContract]
    internal class CredentialVault
    {
        [DataMember(Name = "version")] public int Version { get; set; }
        [DataMember(Name = "username")] public string Username { get; set; }
        [DataMember(Name = "password")] public string Password { get; set; }
        [DataMember(Name = "updatedAt")] public string UpdatedAt { get; set; }
        [DataMember(Name = "entries")] public List<CredentialRecord> Entries { get; set; }
    }

    public static class CredentialService
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("YeLink.PPPoE.Credential.v1|c94e2d1a-8f03-4c76-9a51-2e4d8a7b310f");
        private static readonly object SyncLock = new object();

        private static CredentialVault ReadVaultUnlocked(string target)
        {
            if (string.IsNullOrEmpty(target) || !File.Exists(target)) return null;
            string b64 = File.ReadAllText(target, Encoding.UTF8).Trim();
            if (string.IsNullOrEmpty(b64)) return null;

            byte[] cipher = Convert.FromBase64String(b64);
            byte[] plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                string json = Encoding.UTF8.GetString(plain);
                return JsonHelper.Deserialize<CredentialVault>(json);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        private static void WriteEncryptedJsonUnlocked(string json, string target)
        {
            string dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            byte[] plain = Encoding.UTF8.GetBytes(json);
            byte[] cipher;
            try
            {
                cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }

            File.WriteAllText(target, Convert.ToBase64String(cipher), new UTF8Encoding(false));
            RestrictAcl(target);
        }

        private static void WriteVaultUnlocked(CredentialVault vault, string target)
        {
            WriteEncryptedJsonUnlocked(JsonHelper.Serialize(vault), target);
        }

        /// <summary>
        /// 按连接名读取 DPAPI 加密凭据：
        /// - v2 多连接凭据存放在独立的 credentials_v2.dat 中，严格按连接名精确匹配，杜绝新建连接误继承旧密码。
        /// - 若本机尚未生成 credentials_v2.dat（首次从旧版 v1.5 升级），自动平滑迁移旧版 credential.dat 并绑定到当前连接名。
        /// </summary>
        public static CredentialRecord LoadForConnection(string connectionName, string overrideV2Path = null, string overrideLegacyPath = null)
        {
            string v2Path = overrideV2Path ?? AppMeta.SecretPathV2;
            string legacyPath = overrideLegacyPath ?? (overrideV2Path == null ? AppMeta.SecretPath : null);
            string conn = (connectionName ?? "").Trim();

            lock (SyncLock)
            {
                CredentialVault v2 = null;
                try { v2 = ReadVaultUnlocked(v2Path); } catch { }

                if (v2 != null && v2.Entries != null)
                {
                    if (!string.IsNullOrEmpty(conn))
                    {
                        var exact = v2.Entries.FirstOrDefault(e =>
                            string.Equals(e.ConnectionName ?? "", conn, StringComparison.OrdinalIgnoreCase));
                        if (exact != null && !string.IsNullOrEmpty(exact.Username) && !string.IsNullOrEmpty(exact.Password))
                            return exact;
                        return null; // v2 文件已存在时严格隔离，不向其他连接泄露通配凭据
                    }
                    return v2.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Username) && !string.IsNullOrEmpty(e.Password));
                }

                // 兼容首次从 v1.5 及更早版本升级：仅在 credentials_v2.dat 尚不存在时读取旧版 credential.dat
                if (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                {
                    CredentialVault legacy = null;
                    try { legacy = ReadVaultUnlocked(legacyPath); } catch { }
                    if (legacy != null && !string.IsNullOrEmpty(legacy.Username) && !string.IsNullOrEmpty(legacy.Password))
                    {
                        var migrated = new CredentialRecord
                        {
                            Version = 2,
                            ConnectionName = conn,
                            Username = legacy.Username,
                            Password = legacy.Password,
                            UpdatedAt = legacy.UpdatedAt ?? DateTime.Now.ToString("o")
                        };
                        if (!string.IsNullOrEmpty(conn))
                        {
                            try
                            {
                                var newVault = new CredentialVault
                                {
                                    Version = 2,
                                    Entries = new List<CredentialRecord> { migrated }
                                };
                                WriteVaultUnlocked(newVault, v2Path);
                                AppLogger.Info("已将旧版宽带凭据平滑迁移至 v2 独立凭据库并绑定到「" + conn + "」。");
                            }
                            catch { }
                        }
                        return migrated;
                    }
                }
                return null;
            }
        }

        public static CredentialRecord Load(string path = null)
        {
            return LoadForConnection(null, path, path == null ? AppMeta.SecretPath : null);
        }

        /// <summary>
        /// 保存连接独立凭据到 credentials_v2.dat；在默认路径下同步写一份兼容旧版 v1 结构的 credential.dat，
        /// 防止多版本并存时旧版计划任务读到空凭据崩溃。
        /// </summary>
        public static void SaveForConnection(string connectionName, string username, string password, string overrideV2Path = null, string overrideLegacyPath = null)
        {
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("宽带账号不能为空。");
            if (string.IsNullOrEmpty(password)) throw new ArgumentException("宽带密码不能为空。");

            string v2Path = overrideV2Path ?? AppMeta.SecretPathV2;
            string legacyPath = overrideLegacyPath ?? (overrideV2Path == null ? AppMeta.SecretPath : null);
            string conn = (connectionName ?? "").Trim();
            string cleanUser = username.Trim();
            string now = DateTime.Now.ToString("o");

            lock (SyncLock)
            {
                CredentialVault vault = null;
                try { vault = ReadVaultUnlocked(v2Path); } catch { }
                if (vault == null || vault.Entries == null)
                {
                    vault = new CredentialVault { Version = 2, Entries = new List<CredentialRecord>() };
                }
                vault.Version = 2;

                var existing = vault.Entries.FirstOrDefault(e =>
                    string.Equals(e.ConnectionName ?? "", conn, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.Version = 2;
                    existing.Username = cleanUser;
                    existing.Password = password;
                    existing.UpdatedAt = now;
                }
                else
                {
                    vault.Entries.Add(new CredentialRecord
                    {
                        Version = 2,
                        ConnectionName = conn,
                        Username = cleanUser,
                        Password = password,
                        UpdatedAt = now
                    });
                }

                WriteVaultUnlocked(vault, v2Path);

                // 保持旧版 credential.dat 可读（单记录 v1 格式），避免残存旧版程序读取时报空
                if (!string.IsNullOrEmpty(legacyPath))
                {
                    try
                    {
                        var compat = new CredentialRecord
                        {
                            Version = 1,
                            ConnectionName = conn,
                            Username = cleanUser,
                            Password = password,
                            UpdatedAt = now
                        };
                        WriteEncryptedJsonUnlocked(JsonHelper.Serialize(compat), legacyPath);
                    }
                    catch { }
                }
            }
        }

        public static void Save(string username, string password, string path = null)
        {
            SaveForConnection("", username, password, path, null);
        }

        public static void DeleteForConnection(string connectionName, string overrideV2Path = null, string overrideLegacyPath = null)
        {
            string v2Path = overrideV2Path ?? AppMeta.SecretPathV2;
            string legacyPath = overrideLegacyPath ?? (overrideV2Path == null ? AppMeta.SecretPath : null);
            string conn = (connectionName ?? "").Trim();

            lock (SyncLock)
            {
                if (string.IsNullOrEmpty(conn))
                {
                    try { if (File.Exists(v2Path)) File.Delete(v2Path); } catch { }
                    try { if (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath)) File.Delete(legacyPath); } catch { }
                    return;
                }

                CredentialVault vault = null;
                try { vault = ReadVaultUnlocked(v2Path); } catch { }
                if (vault != null && vault.Entries != null)
                {
                    vault.Entries.RemoveAll(e =>
                        string.Equals(e.ConnectionName ?? "", conn, StringComparison.OrdinalIgnoreCase));
                    // 保留空列表的 v2 文件而不是直接删掉，防止被旧 legacy 文件重新通配接管
                    WriteVaultUnlocked(vault, v2Path);
                    if (vault.Entries.Count == 0 && !string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                    {
                        try { File.Delete(legacyPath); } catch { }
                    }
                }
                else if (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                {
                    try { File.Delete(legacyPath); } catch { }
                }
            }
        }

        public static void DeleteAll(string overrideV2Path = null, string overrideLegacyPath = null)
        {
            DeleteForConnection("", overrideV2Path, overrideLegacyPath);
        }

        private static void RestrictAcl(string path)
        {
            try
            {
                var sec = new FileSecurity();
                sec.SetAccessRuleProtection(true, false);
                sec.AddAccessRule(new FileSystemAccessRule(
                    WindowsIdentity.GetCurrent().Name,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(
                    "SYSTEM",
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
                File.SetAccessControl(path, sec);
            }
            catch
            {
            }
        }

        public static bool SelfTest(string tempDir)
        {
            string v2Path = Path.Combine(tempDir, "cred_v2_selftest.dat");
            string legacyPath = Path.Combine(tempDir, "cred_legacy_selftest.dat");

            // 1. 模拟旧版 v1.5 单凭据升级到 v1.6，验证只绑定当前连接且不污染新建连接
            var legacyRec = new CredentialRecord { Version = 1, Username = "old_user", Password = "old_password", UpdatedAt = "2026-01-01" };
            WriteEncryptedJsonUnlocked(JsonHelper.Serialize(legacyRec), legacyPath);
            var migrated = LoadForConnection("Broadband", v2Path, legacyPath);
            if (migrated == null || migrated.Username != "old_user" || migrated.Password != "old_password") return false;
            if (LoadForConnection("BrandNewConn", v2Path, legacyPath) != null) return false;

            // 2. 多连接隔离 + 兼容写回旧版格式（确保残存旧版读 credential.dat 不为空）
            SaveForConnection("Broadband", "campus_user_01", "P@ssw0rd!中文", v2Path, legacyPath);
            SaveForConnection("LabNet", "lab_user_02", "Lab#999", v2Path, legacyPath);

            CredentialRecord r1 = LoadForConnection("Broadband", v2Path, legacyPath);
            CredentialRecord r2 = LoadForConnection("LabNet", v2Path, legacyPath);
            CredentialRecord r3 = LoadForConnection("OtherConn", v2Path, legacyPath);
            if (r1 == null || r1.Username != "campus_user_01" || r1.Password != "P@ssw0rd!中文") return false;
            if (r2 == null || r2.Username != "lab_user_02" || r2.Password != "Lab#999") return false;
            if (r3 != null) return false;

            // 校验旧版文件依然可以被旧版按顶层 username/password 正常反序列化
            var compatRead = ReadVaultUnlocked(legacyPath);
            if (compatRead == null || compatRead.Username != "lab_user_02" || compatRead.Password != "Lab#999") return false;

            // 3. 删除 Broadband 后不回流旧文件，且 LabNet 完好
            DeleteForConnection("Broadband", v2Path, legacyPath);
            if (LoadForConnection("Broadband", v2Path, legacyPath) != null) return false;
            if (LoadForConnection("LabNet", v2Path, legacyPath) == null) return false;
            return true;
        }
    }
}
