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
    public enum CredentialReadStatus
    {
        Ok,
        NotFound,
        Unreadable
    }

    public class CredentialLoadResult
    {
        public CredentialReadStatus Status { get; set; }
        public CredentialRecord Record { get; set; }
        public string ErrorMessage { get; set; }
    }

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

        private static CredentialReadStatus TryReadVaultUnlocked(string target, out CredentialVault vault, out string error)
        {
            vault = null;
            error = "";
            if (string.IsNullOrEmpty(target) || !File.Exists(target))
            {
                return CredentialReadStatus.NotFound;
            }

            try
            {
                string b64 = File.ReadAllText(target, Encoding.UTF8).Trim();
                if (string.IsNullOrEmpty(b64))
                {
                    error = "凭据文件内容为空（可能上次写入中断）。";
                    AppLogger.Error("读取凭据库失败（" + target + "）：" + error);
                    return CredentialReadStatus.Unreadable;
                }

                byte[] cipher = Convert.FromBase64String(b64);
                byte[] plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
                try
                {
                    string json = Encoding.UTF8.GetString(plain);
                    vault = JsonHelper.Deserialize<CredentialVault>(json);
                }
                finally
                {
                    Array.Clear(plain, 0, plain.Length);
                }

                if (vault == null)
                {
                    error = "凭据库反序列化为空。";
                    AppLogger.Error("读取凭据库失败（" + target + "）：" + error);
                    return CredentialReadStatus.Unreadable;
                }
                return CredentialReadStatus.Ok;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLogger.Error("读取或解密凭据库失败（" + target + "）：" + ex.Message);
                return CredentialReadStatus.Unreadable;
            }
        }

        private static void WriteEncryptedJsonUnlocked(string json, string target)
        {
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

            string encoded = Convert.ToBase64String(cipher);
            FileSafe.AtomicWriteAllText(target, encoded, new UTF8Encoding(false), RestrictAcl);
        }

        private static void WriteVaultUnlocked(CredentialVault vault, string target)
        {
            WriteEncryptedJsonUnlocked(JsonHelper.Serialize(vault), target);
        }

        /// <summary>
        /// 三态按连接名读取 DPAPI 加密凭据：
        /// - 严格区分 NotFound（文件不存在，允许首次升级迁移）与 Unreadable（文件存在但无法解密/已损坏，禁止回退旧凭据）。
        /// - 迁移旧版 credential.dat 时校验其记录的连接名，不得把属于连接 A 的旧账号套用到连接 B。
        /// </summary>
        public static CredentialLoadResult LoadForConnectionDetailed(string connectionName, string overrideV2Path = null, string overrideLegacyPath = null, bool promoteLegacy = true, bool allowUnboundLegacy = true)
        {
            string v2Path = overrideV2Path ?? AppMeta.SecretPathV2;
            string legacyPath = overrideLegacyPath ?? (overrideV2Path == null ? AppMeta.SecretPath : null);
            string conn = (connectionName ?? "").Trim();

            lock (SyncLock)
            {
                CredentialVault v2;
                string v2Err;
                CredentialReadStatus v2Status = TryReadVaultUnlocked(v2Path, out v2, out v2Err);

                if (v2Status == CredentialReadStatus.Unreadable)
                {
                    return new CredentialLoadResult
                    {
                        Status = CredentialReadStatus.Unreadable,
                        Record = null,
                        ErrorMessage = "加密凭据库（credentials_v2.dat）无法解密或已损坏，已拒绝回退旧凭据以避免误用旧密码：" + v2Err
                    };
                }

                if (v2Status == CredentialReadStatus.Ok)
                {
                    if (v2.Entries == null)
                    {
                        AppLogger.Error("凭据库结构异常（entries 为空），已拒绝回退旧凭据。");
                        return new CredentialLoadResult
                        {
                            Status = CredentialReadStatus.Unreadable,
                            Record = null,
                            ErrorMessage = "凭据库结构异常（缺少 entries 字段），请重新保存或重置凭据库。"
                        };
                    }

                    if (!string.IsNullOrEmpty(conn))
                    {
                        var exact = v2.Entries.FirstOrDefault(e =>
                            string.Equals(e.ConnectionName ?? "", conn, StringComparison.OrdinalIgnoreCase));
                        if (exact != null && !string.IsNullOrEmpty(exact.Username) && !string.IsNullOrEmpty(exact.Password))
                        {
                            return new CredentialLoadResult { Status = CredentialReadStatus.Ok, Record = exact, ErrorMessage = "" };
                        }
                        return new CredentialLoadResult { Status = CredentialReadStatus.NotFound, Record = null, ErrorMessage = "" };
                    }

                    var firstValid = v2.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Username) && !string.IsNullOrEmpty(e.Password));
                    return firstValid != null
                        ? new CredentialLoadResult { Status = CredentialReadStatus.Ok, Record = firstValid, ErrorMessage = "" }
                        : new CredentialLoadResult { Status = CredentialReadStatus.NotFound, Record = null, ErrorMessage = "" };
                }

                // 仅当 credentials_v2.dat 确实不存在（NotFound）时，才尝试迁移旧版 credential.dat
                if (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                {
                    CredentialVault legacy;
                    string legacyErr;
                    CredentialReadStatus legacyStatus = TryReadVaultUnlocked(legacyPath, out legacy, out legacyErr);
                    if (legacyStatus == CredentialReadStatus.Unreadable)
                    {
                        return new CredentialLoadResult
                        {
                            Status = CredentialReadStatus.Unreadable,
                            Record = null,
                            ErrorMessage = "旧版凭据文件（credential.dat）无法解密：" + legacyErr
                        };
                    }

                    if (legacyStatus == CredentialReadStatus.Ok &&
                        !string.IsNullOrEmpty(legacy.Username) &&
                        !string.IsNullOrEmpty(legacy.Password))
                    {
                        string legacyConn = "";
                        // v1 兼容记录可能带有 connectionName；用动态字段或单条记录反序列化核对
                        try
                        {
                            string b64 = File.ReadAllText(legacyPath, Encoding.UTF8).Trim();
                            byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.CurrentUser);
                            try
                            {
                                var rec = JsonHelper.Deserialize<CredentialRecord>(Encoding.UTF8.GetString(plain));
                                if (rec != null && !string.IsNullOrWhiteSpace(rec.ConnectionName))
                                {
                                    legacyConn = rec.ConnectionName.Trim();
                                }
                            }
                            finally
                            {
                                Array.Clear(plain, 0, plain.Length);
                            }
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("读取旧版凭据连接名元数据失败：" + ex.Message);
                        }

                        // 若旧凭据显式记录了连接名，绝不得强行绑定到另一个不同连接名
                        if (!allowUnboundLegacy && string.IsNullOrEmpty(legacyConn))
                            return new CredentialLoadResult { Status = CredentialReadStatus.NotFound, ErrorMessage = "" };
                        string targetBindConn = !string.IsNullOrEmpty(legacyConn) ? legacyConn : conn;
                        var migrated = new CredentialRecord
                        {
                            Version = 2,
                            ConnectionName = targetBindConn,
                            Username = legacy.Username,
                            Password = legacy.Password,
                            UpdatedAt = legacy.UpdatedAt ?? DateTime.Now.ToString("o")
                        };

                        if (promoteLegacy && !string.IsNullOrEmpty(targetBindConn))
                        {
                            try
                            {
                                var newVault = new CredentialVault
                                {
                                    Version = 2,
                                    Entries = new List<CredentialRecord> { migrated }
                                };
                                WriteVaultUnlocked(newVault, v2Path);
                                AppLogger.Info("已将旧版宽带凭据平滑迁移至 v2 独立凭据库并绑定到「" + targetBindConn + "」。");
                            }
                            catch (Exception ex)
                            {
                                AppLogger.Warn("写入迁移后的 v2 凭据库失败：" + ex.Message);
                            }
                        }

                        if (!string.IsNullOrEmpty(conn) &&
                            !string.IsNullOrEmpty(legacyConn) &&
                            !string.Equals(legacyConn, conn, StringComparison.OrdinalIgnoreCase))
                        {
                            AppLogger.Warn("旧版凭据归属于「" + legacyConn + "」，拒绝自动绑定到当前请求的连接「" + conn + "」。");
                            return new CredentialLoadResult { Status = CredentialReadStatus.NotFound, Record = null, ErrorMessage = "" };
                        }

                        return new CredentialLoadResult { Status = CredentialReadStatus.Ok, Record = migrated, ErrorMessage = "" };
                    }
                }

                return new CredentialLoadResult { Status = CredentialReadStatus.NotFound, Record = null, ErrorMessage = "" };
            }
        }

        public static CredentialRecord LoadForConnection(string connectionName, string overrideV2Path = null, string overrideLegacyPath = null)
        {
            var res = LoadForConnectionDetailed(connectionName, overrideV2Path, overrideLegacyPath);
            return res.Status == CredentialReadStatus.Ok ? res.Record : null;
        }

        public static CredentialRecord Load(string path = null)
        {
            return LoadForConnection(null, path, path == null ? AppMeta.SecretPath : null);
        }

        /// <summary>
        /// 保存连接独立凭据到 credentials_v2.dat（原子替换写盘）。
        /// 若已有 credentials_v2.dat 无法读取/解密，严禁以空库覆盖原文件，直接报错中止以保全其他连接凭据。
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
                CredentialVault vault;
                string readErr;
                CredentialReadStatus status = TryReadVaultUnlocked(v2Path, out vault, out readErr);

                if (status == CredentialReadStatus.Unreadable)
                {
                    throw new InvalidOperationException(
                        "现有加密凭据库（credentials_v2.dat）无法解密或已损坏，为防止覆盖丢失其他宽带密码，已中止保存（原文件已保留）。请先在设置中「清除全部凭据 / 重置软件配置」后再重新保存。详情：" + readErr);
                }

                if (status == CredentialReadStatus.NotFound)
                {
                    vault = new CredentialVault { Version = 2, Entries = new List<CredentialRecord>() };
                }
                else if (vault.Entries == null)
                {
                    throw new InvalidOperationException("现有加密凭据库格式异常（缺少 entries 字段），为防止误覆盖已中止保存。");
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

                // 保持旧版 credential.dat 可读（单记录 v1 格式，原子写入）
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
                    catch (Exception ex)
                    {
                        AppLogger.Warn("写入旧版兼容凭据文件（credential.dat）失败（不影响当前版本使用）：" + ex.Message);
                    }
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
                    var failures = new List<string>();
                    foreach (string path in new[] { v2Path, legacyPath }.Where(p => !string.IsNullOrWhiteSpace(p)))
                    {
                        foreach (string owned in new[] { path, FileSafe.BackupPath(path) })
                        {
                            try { File.Delete(owned); }
                            catch (DirectoryNotFoundException) { }
                            catch (Exception ex) { failures.Add(Path.GetFileName(owned) + "（" + ex.GetType().Name + "）"); }
                        }
                    }
                    if (failures.Count > 0)
                        throw new IOException("部分 YeLink 凭据文件未删除：" + string.Join("、", failures));
                    return;
                }

                CredentialVault vault;
                string readErr;
                CredentialReadStatus status = TryReadVaultUnlocked(v2Path, out vault, out readErr);
                if (status == CredentialReadStatus.Unreadable)
                {
                    throw new InvalidOperationException("凭据库无法读取，已拒绝单条删除以免误删其他连接凭据；若需清空损坏文件请使用「重置软件配置」。详情：" + readErr);
                }

                if (status == CredentialReadStatus.Ok && vault != null && vault.Entries != null)
                {
                    vault.Entries.RemoveAll(e =>
                        string.Equals(e.ConnectionName ?? "", conn, StringComparison.OrdinalIgnoreCase));
                    // 保留空列表的 v2 文件而不是直接删掉，防止被旧 legacy 文件重新通配接管
                    WriteVaultUnlocked(vault, v2Path);
                    if (vault.Entries.Count == 0 && !string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                    {
                        try { File.Delete(legacyPath); }
                        catch (Exception ex) { AppLogger.Warn("清理空库对应的旧版 credential.dat 失败：" + ex.Message); }
                    }
                }
                else if (status == CredentialReadStatus.NotFound && !string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                {
                    try { File.Delete(legacyPath); }
                    catch (Exception ex) { AppLogger.Warn("删除旧版 credential.dat 失败：" + ex.Message); }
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
            catch (Exception ex)
            {
                AppLogger.Warn("设置凭据文件访问权限（ACL）失败（文件仍受当前用户 DPAPI 加密保护）：" + ex.Message);
            }
        }

        public static bool SelfTest(string tempDir)
        {
            string v2Path = Path.Combine(tempDir, "cred_v2_selftest.dat");
            string legacyPath = Path.Combine(tempDir, "cred_legacy_selftest.dat");

            // 1. 模拟旧版 v1.5 单凭据（无 connectionName）升级到 v1.6，验证只绑定当前连接且不污染新建连接
            var legacyRec = new CredentialRecord { Version = 1, Username = "old_user", Password = "old_password", UpdatedAt = "2026-01-01" };
            WriteEncryptedJsonUnlocked(JsonHelper.Serialize(legacyRec), legacyPath);
            var migrated = LoadForConnection("Broadband", v2Path, legacyPath);
            if (migrated == null || migrated.Username != "old_user" || migrated.Password != "old_password") return false;
            if (LoadForConnection("BrandNewConn", v2Path, legacyPath) != null) return false;

            // 1b. F-02 回归：若旧版凭据带明确 ConnectionName="OldSchool"，请求 "NewConn" 严禁套用旧密码
            string v2BoundPath = Path.Combine(tempDir, "cred_v2_bound.dat");
            string legacyBoundPath = Path.Combine(tempDir, "cred_legacy_bound.dat");
            var boundLegacy = new CredentialRecord { Version = 1, ConnectionName = "OldSchool", Username = "old_u", Password = "old_p", UpdatedAt = "2026-01-01" };
            WriteEncryptedJsonUnlocked(JsonHelper.Serialize(boundLegacy), legacyBoundPath);
            if (LoadForConnection("NewConn", v2BoundPath, legacyBoundPath) != null) return false;
            var oldRec = LoadForConnection("OldSchool", v2BoundPath, legacyBoundPath);
            if (oldRec == null || oldRec.Username != "old_u") return false;

            // 2. 多连接隔离 + 兼容写回旧版格式
            SaveForConnection("Broadband", "campus_user_01", "P@ssw0rd!中文", v2Path, legacyPath);
            SaveForConnection("LabNet", "lab_user_02", "Lab#999", v2Path, legacyPath);

            CredentialRecord r1 = LoadForConnection("Broadband", v2Path, legacyPath);
            CredentialRecord r2 = LoadForConnection("LabNet", v2Path, legacyPath);
            CredentialRecord r3 = LoadForConnection("OtherConn", v2Path, legacyPath);
            if (r1 == null || r1.Username != "campus_user_01" || r1.Password != "P@ssw0rd!中文") return false;
            if (r2 == null || r2.Username != "lab_user_02" || r2.Password != "Lab#999") return false;
            if (r3 != null) return false;

            CredentialVault compatRead;
            string compatErr;
            if (TryReadVaultUnlocked(legacyPath, out compatRead, out compatErr) != CredentialReadStatus.Ok ||
                compatRead == null || compatRead.Username != "lab_user_02" || compatRead.Password != "Lab#999")
                return false;

            // 3. 删除 Broadband 后不回流旧文件，且 LabNet 完好
            DeleteForConnection("Broadband", v2Path, legacyPath);
            if (LoadForConnection("Broadband", v2Path, legacyPath) != null) return false;
            if (LoadForConnection("LabNet", v2Path, legacyPath) == null) return false;

            // 4. F-02 & F-03 回归：v2 文件损坏时，严禁静默回退 legacyPath，且 SaveForConnection 必须报错并保留原损坏文件
            string corruptV2 = Path.Combine(tempDir, "cred_v2_corrupt.dat");
            string corruptSentinel = "NOT_VALID_BASE64_OR_DPAPI!!!";
            File.WriteAllText(corruptV2, corruptSentinel, new UTF8Encoding(false));
            var corruptRes = LoadForConnectionDetailed("Broadband", corruptV2, legacyPath);
            if (corruptRes.Status != CredentialReadStatus.Unreadable || corruptRes.Record != null) return false;

            bool saveBlocked = false;
            try
            {
                SaveForConnection("Broadband", "new_user", "new_pass", corruptV2, legacyPath);
            }
            catch (InvalidOperationException)
            {
                saveBlocked = true;
            }
            if (!saveBlocked) return false;
            if (File.ReadAllText(corruptV2, Encoding.UTF8) != corruptSentinel) return false;

            return true;
        }
    }
}
