using System;
using System.IO;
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
        [DataMember(Name = "username")] public string Username { get; set; }
        [DataMember(Name = "password")] public string Password { get; set; }
        [DataMember(Name = "updatedAt")] public string UpdatedAt { get; set; }
    }

    public static class CredentialService
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("YeLink.PPPoE.Credential.v1|c94e2d1a-8f03-4c76-9a51-2e4d8a7b310f");

        public static CredentialRecord Load(string path = null)
        {
            string target = path ?? AppMeta.SecretPath;
            if (!File.Exists(target)) return null;

            string b64 = File.ReadAllText(target, Encoding.UTF8).Trim();
            if (string.IsNullOrEmpty(b64)) return null;

            byte[] cipher = Convert.FromBase64String(b64);
            byte[] plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                string json = Encoding.UTF8.GetString(plain);
                return JsonHelper.Deserialize<CredentialRecord>(json);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        public static void Save(string username, string password, string path = null)
        {
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("宽带账号不能为空。");
            if (string.IsNullOrEmpty(password)) throw new ArgumentException("宽带密码不能为空。");

            string target = path ?? AppMeta.SecretPath;
            string dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var rec = new CredentialRecord
            {
                Version = 1,
                Username = username.Trim(),
                Password = password,
                UpdatedAt = DateTime.Now.ToString("o")
            };

            byte[] plain = Encoding.UTF8.GetBytes(JsonHelper.Serialize(rec));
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
            string testPath = Path.Combine(tempDir, "cred_selftest.dat");
            Save("campus_user_01", "P@ssw0rd!中文", testPath);
            CredentialRecord loaded = Load(testPath);
            return loaded != null && loaded.Username == "campus_user_01" && loaded.Password == "P@ssw0rd!中文";
        }
    }
}
