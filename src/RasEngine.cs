using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace YeLink
{
    public enum HangUpResult
    {
        Disconnected,
        StillConnected,
        Unknown
    }

    public class RasDialOutcome
    {
        public int ErrorCode { get; set; }
        public string Message { get; set; }
        public bool IsAuthError { get; set; }
        public bool IsMissingCredential { get; set; }
        public bool IsFatal { get; set; }
    }

    public static class RasEngine
    {
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
        private struct RASDIALPARAMS
        {
            public int dwSize;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string szEntryName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 129)] public string szPhoneNumber;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 129)] public string szCallbackNumber;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string szUserName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string szPassword;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string szDomain;
            public int dwSubEntry;
            public IntPtr dwCallbackId;
        }

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasDialW", SetLastError = true)]
        private static extern int RasDialW(
            IntPtr lpRasDialExtensions,
            string lpszPhonebook,
            ref RASDIALPARAMS lpRasDialParams,
            int dwNotifierType,
            IntPtr lpvNotifier,
            out IntPtr lphRasConn);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasEnumConnectionsW", SetLastError = true)]
        private static extern int RasEnumConnectionsW(
            IntPtr lprasconn,
            ref int lpcb,
            out int lpcConnections);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasGetConnectStatusW", SetLastError = true)]
        private static extern int RasGetConnectStatusW(
            IntPtr hrasconn,
            IntPtr lprasconnstatus);

        [DllImport("rasapi32.dll", EntryPoint = "RasHangUpW", SetLastError = true)]
        private static extern int RasHangUpW(IntPtr hrasconn);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasGetEntryDialParamsW", SetLastError = true)]
        private static extern int RasGetEntryDialParamsW(
            string lpszPhonebook,
            ref RASDIALPARAMS lprasdialparams,
            out bool lpfPassword);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasSetEntryDialParamsW", SetLastError = true)]
        private static extern int RasSetEntryDialParamsW(
            string lpszPhonebook,
            ref RASDIALPARAMS lprasdialparams,
            bool fRemovePassword);

        [DllImport("rasapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RasDeleteEntryW", SetLastError = true)]
        private static extern int RasDeleteEntryW(
            string lpszPhonebook,
            string lpszEntry);

        public static bool ProbeWindowsSavedCredential(string connectionName, out string username, out bool hasPassword, List<PhonebookEntryInfo> preloaded = null)
        {
            username = "";
            hasPassword = false;
            string pbk = ResolvePhonebookPath(connectionName, preloaded);
            if (string.IsNullOrEmpty(pbk)) return false;

            var p = new RASDIALPARAMS
            {
                dwSize = Marshal.SizeOf(typeof(RASDIALPARAMS)),
                szEntryName = connectionName
            };
            bool lpfPwd;
            int rc = RasGetEntryDialParamsW(pbk, ref p, out lpfPwd);
            if (rc != 0) return false;

            username = (p.szUserName ?? "").Trim();
            hasPassword = lpfPwd;
            return !string.IsNullOrEmpty(username) || lpfPwd;
        }

        /// <summary>
        /// 将独立的账号密码写入指定宽带条目自身的 Windows RAS 凭据槽；写入前先确保该条目未与其他条目共用 DialParamsUID。
        /// </summary>
        public static bool SetWindowsSavedCredential(string connectionName, string username, string password, out int rasError, string overridePbkPath = null)
        {
            rasError = 0;
            if (string.IsNullOrWhiteSpace(connectionName) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            {
                rasError = 87;
                return false;
            }
            string pbk = overridePbkPath ?? ResolveUniquePppoePath(connectionName);
            if (string.IsNullOrEmpty(pbk))
            {
                rasError = 623;
                return false;
            }

            var p = new RASDIALPARAMS
            {
                dwSize = Marshal.SizeOf(typeof(RASDIALPARAMS)),
                szEntryName = connectionName,
                szPhoneNumber = "",
                szCallbackNumber = "",
                szUserName = username.Trim(),
                szPassword = password,
                szDomain = "",
                dwSubEntry = 0,
                dwCallbackId = IntPtr.Zero
            };
            try
            {
                return TryWriteIndependentCredentials(
                    () => VerifyIndependentCredentialSlot(connectionName, pbk, overridePbkPath != null),
                    () =>
                    {
                        EnsurePhonebookWritableOrThrow(pbk, "同步 Windows 拨号凭据");
                        int error = RasSetEntryDialParamsW(pbk, ref p, false);
                        if (error == 5) throw PhonebookAccessDenied(pbk, "同步 Windows 拨号凭据");
                        return error;
                    }, out rasError);
            }
            finally
            {
                p.szPassword = "";
                p.szUserName = "";
            }
        }

        internal static bool TryWriteIndependentCredentials(Func<bool> verify, Func<int> write, out int error)
        {
            try
            {
                if (verify())
                {
                    error = write();
                    return error == 0;
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                AppLogger.Warn(ex.Message);
                error = 5;
                return false;
            }
            catch (Exception)
            {
                AppLogger.Warn("验证或同步 Windows 凭据失败。");
            }
            error = 13; // The credential destination could not be safely verified.
            return false;
        }

        public static string DescribeCredentialWriteError(int error)
        {
            return error == 5
                ? "电话簿不可写。请检查电话簿的只读属性及写入权限；所有用户共享电话簿（ProgramData）需要管理员权限。"
                : "错误 " + error;
        }

        internal static bool VerifyIndependentCredentialSlot(string name, string path, bool singlePhonebook)
        {
            var entries = ReadCredentialSlotEntries(path, singlePhonebook);
            var target = entries.SingleOrDefault(e => SameEntry(e, name, path));
            if (target == null || !target.IsPppoe) return false;
            if (ReadDialUid(target.DialParamsUid) == 0 || HasSharedCredentialSlot(target, entries))
                EnsureUniqueDialParamsUid(name, path, entries, true);
            entries = ReadCredentialSlotEntries(path, singlePhonebook);
            target = entries.SingleOrDefault(e => SameEntry(e, name, path));
            return target != null && target.IsPppoe && ReadDialUid(target.DialParamsUid) != 0 &&
                !HasSharedCredentialSlot(target, entries);
        }

        private static List<PhonebookEntryInfo> ReadCredentialSlotEntries(string path, bool singlePhonebook)
        {
            if (singlePhonebook)
            {
                Encoding encoding;
                return ParsePhonebookText(ReadTextDetectEncoding(path, out encoding), path, false);
            }
            bool failed;
            var entries = ListPhonebookEntries(out failed, true);
            if (failed) throw new IOException("无法验证所有电话簿的凭据槽。");
            return entries;
        }

        private static bool SameEntry(PhonebookEntryInfo entry, string name, string path)
        {
            return string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.PhonebookPath, path, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasSharedCredentialSlot(PhonebookEntryInfo entry, List<PhonebookEntryInfo> entries)
        {
            uint uid = ReadDialUid(entry.DialParamsUid);
            return uid != 0 && entries.Any(peer => !SameEntry(peer, entry.Name, entry.PhonebookPath) &&
                ReadDialUid(peer.DialParamsUid) == uid);
        }

        private static uint ReadDialUid(string text)
        {
            uint uid;
            return uint.TryParse(text, out uid) ? uid : 0;
        }

        public static RasDialOutcome DialWithWindowsSavedCredential(string connectionName)
        {
            string pbk = ResolveUniquePppoePath(connectionName);
            if (string.IsNullOrEmpty(pbk))
            {
                return new RasDialOutcome
                {
                    ErrorCode = 623,
                    Message = "电话簿中找不到连接「" + connectionName + "」。",
                    IsFatal = true
                };
            }

            var p = new RASDIALPARAMS
            {
                dwSize = Marshal.SizeOf(typeof(RASDIALPARAMS)),
                szEntryName = connectionName
            };
            bool hasPwd;
            int grc = RasGetEntryDialParamsW(pbk, ref p, out hasPwd);
            if (grc != 0 || !hasPwd || string.IsNullOrWhiteSpace(p.szUserName))
            {
                return new RasDialOutcome
                {
                    ErrorCode = -1,
                    Message = "找不到宽带「" + connectionName + "」的已保存凭据（可能是原中文宽带已删除或尚未补录密码），请在设置中重新输入一次账号密码。",
                    IsMissingCredential = true,
                    IsAuthError = false
                };
            }

            RasDialOutcome staleFail;
            if (!TryHangUpStaleForDial(connectionName, out staleFail))
            {
                p.szPassword = "";
                p.szUserName = "";
                return staleFail;
            }

            IntPtr handle = IntPtr.Zero;
            int rc;
            bool confirmedConnected = false;
            try
            {
                rc = RasDialW(IntPtr.Zero, pbk, ref p, 0, IntPtr.Zero, out handle);
                if (rc != 0 && handle != IntPtr.Zero)
                {
                    RasHangUpW(handle);
                    WaitForHandleDisconnected(handle, connectionName, 4000);
                }
                else if (rc == 0)
                {
                    confirmedConnected = VerifyConnectedAfterDial(handle, connectionName, 1500);
                    if (!confirmedConnected && handle != IntPtr.Zero)
                    {
                        RasHangUpW(handle);
                        WaitForHandleDisconnected(handle, connectionName, 3000);
                    }
                }
            }
            finally
            {
                p.szPassword = "";
                p.szUserName = "";
            }

            if (rc == 0)
            {
                if (!confirmedConnected)
                {
                    return new RasDialOutcome
                    {
                        ErrorCode = -2,
                        Message = "拨号返回成功，但二次状态核验未确认在线，已中止以免状态失真。"
                    };
                }
                return new RasDialOutcome { ErrorCode = 0, Message = "拨号成功（使用系统独立凭据）" };
            }
            return new RasDialOutcome
            {
                ErrorCode = rc,
                Message = DescribeRasError(rc),
                IsAuthError = (rc == 691),
                IsFatal = (rc == 623 || rc == 797 || rc == 5)
            };
        }

        public static string UserPhonebookPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Network\Connections\Pbk\rasphone.pbk");
            }
        }

        public static string AllUsersPhonebookPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    @"Microsoft\Network\Connections\Pbk\rasphone.pbk");
            }
        }

        public static bool HasNonAscii(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char c in text)
            {
                if (c > 127) return true;
            }
            return false;
        }

        public static bool IsValidAsciiEntryName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string t = name.Trim();
            if (t.Length > 64) return false;
            foreach (char c in t)
            {
                if (c > 127 || c < 32 || c == '[' || c == ']' || c == '\\' || c == '/' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 探测电话簿编码并解码：
        /// 1. 有 UTF-16 LE/BE 或 UTF-8 BOM 时按 BOM 解码；
        /// 2. 无 BOM 时优先按严格 UTF-8（throwOnInvalidBytes=true）解码——与 Windows rasapi32.dll 的 Encoding=1（UTF-8 无 BOM）实测行为一致；
        /// 3. 若字节不是合法 UTF-8（如旧版 ANSI/GBK 电话簿或记事本以 ANSI 保存的文件），自动回退到系统 ANSI 代码页（Encoding.Default，zh-CN 即 GBK）并保留该编码写回，避免写坏成 U+FFFD/锟斤拷。
        /// </summary>
        public static string ReadTextDetectEncoding(string path, out Encoding detected)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                detected = new UnicodeEncoding(false, true);
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                detected = new UnicodeEncoding(true, true);
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                detected = new UTF8Encoding(true);
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }

            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                string utf8Text = strictUtf8.GetString(bytes);
                detected = new UTF8Encoding(false);
                if (utf8Text.IndexOf('\uFFFD') >= 0)
                {
                    AppLogger.Warn("电话簿文件内容本身包含 U+FFFD 替换符：" + path);
                }
                return utf8Text;
            }
            catch (DecoderFallbackException)
            {
                detected = Encoding.Default;
                string ansiText = detected.GetString(bytes);
                if (ansiText.IndexOf('\uFFFD') >= 0)
                {
                    AppLogger.Warn("电话簿按系统 ANSI 代码页解码仍含 U+FFFD 替换符：" + path);
                }
                return ansiText;
            }
        }

        internal static void WritePhonebookTextSafe(string pbkPath, string content, Encoding encoding)
        {
            if (content != null && content.IndexOf('\uFFFD') >= 0)
            {
                throw new InvalidOperationException("电话簿内容包含无法识别的替换字符（U+FFFD），已拒绝写入以保护原文件：" + pbkPath);
            }

            Encoding effectiveEnc = encoding ?? new UTF8Encoding(false);
            // 若原编码为 ANSI/GBK 等非 Unicode 编码，校验待写入文本是否能无损编码；含超出该代码页的字符时自动升级 UTF-8（无 BOM）避免静默变 '?'
            if (content != null && effectiveEnc.CodePage != 65001 && effectiveEnc.CodePage != 1200 && effectiveEnc.CodePage != 1201)
            {
                try
                {
                    Encoding strict = Encoding.GetEncoding(effectiveEnc.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                    strict.GetBytes(content);
                }
                catch (EncoderFallbackException)
                {
                    AppLogger.Warn("电话簿内容包含当前 ANSI 代码页（" + effectiveEnc.CodePage + "）无法表示的字符，已自动改用 UTF-8（无 BOM）无损写入：" + pbkPath);
                    effectiveEnc = new UTF8Encoding(false);
                    content = UseUtf8EncodingHeader(content);
                }
            }
            else if (content != null && effectiveEnc.CodePage == 65001 && HasNonAscii(content))
            {
                // ASCII-only ANSI phonebooks are also valid UTF-8 and can be detected as such on read.
                content = UseUtf8EncodingHeader(content);
            }

            try { FileSafe.AtomicWriteAllText(pbkPath, content, effectiveEnc); }
            catch (UnauthorizedAccessException ex) { throw PhonebookAccessDenied(pbkPath, "写入电话簿", ex); }
        }

        private static string UseUtf8EncodingHeader(string content)
        {
            return Regex.Replace(content, @"^([ \t]*Encoding[ \t]*=[ \t]*)0([ \t]*\r?)$", "${1}1$2",
                RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        public static List<PhonebookEntryInfo> ParsePhonebookText(string text, string phonebookPath, bool isAllUsers)
        {
            var list = new List<PhonebookEntryInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(text)) return list;

            var lines = text.Replace("\r\n", "\n").Split('\n');
            string curName = null;
            int curType = 0;
            int curVpnStrategy = 0;
            string curDialUid = "";
            bool curHasPppoeDevice = false;
            bool curHasVpnDevice = false;

            Action flush = () =>
            {
                if (!string.IsNullOrEmpty(curName) && seen.Add(curName))
                {
                    bool isVpn = (curType == 2) || (curVpnStrategy > 0) || curHasVpnDevice;
                    bool isPppoe = !isVpn && ((curType == 5) || curHasPppoeDevice);
                    list.Add(new PhonebookEntryInfo
                    {
                        Name = curName,
                        HasNonAscii = HasNonAscii(curName),
                        PhonebookPath = phonebookPath,
                        IsAllUsers = isAllUsers,
                        EntryType = curType,
                        IsPppoe = isPppoe,
                        DialParamsUid = curDialUid ?? ""
                    });
                }
            };

            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.StartsWith("[") && t.EndsWith("]"))
                {
                    flush();
                    curName = t.Substring(1, t.Length - 2).Trim();
                    curType = 0;
                    curVpnStrategy = 0;
                    curDialUid = "";
                    curHasPppoeDevice = false;
                    curHasVpnDevice = false;
                }
                else if (curName != null)
                {
                    if (t.StartsWith("Type=", StringComparison.OrdinalIgnoreCase))
                    {
                        int parsed;
                        if (int.TryParse(t.Substring(5).Trim(), out parsed)) curType = parsed;
                    }
                    else if (t.StartsWith("VpnStrategy=", StringComparison.OrdinalIgnoreCase))
                    {
                        int parsed;
                        if (int.TryParse(t.Substring(12).Trim(), out parsed)) curVpnStrategy = parsed;
                    }
                    else if (t.StartsWith("DialParamsUID=", StringComparison.OrdinalIgnoreCase))
                    {
                        curDialUid = t.Substring(14).Trim();
                    }
                    else if (t.StartsWith("Port=", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = t.Substring(5).Trim();
                        if (val.StartsWith("PPPoE", StringComparison.OrdinalIgnoreCase)) curHasPppoeDevice = true;
                        else if (val.StartsWith("VPN", StringComparison.OrdinalIgnoreCase)) curHasVpnDevice = true;
                    }
                    else if (t.StartsWith("Device=", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = t.Substring(7).Trim();
                        if (val.IndexOf("PPPoE", StringComparison.OrdinalIgnoreCase) >= 0) curHasPppoeDevice = true;
                        else if (val.IndexOf("VPN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 val.IndexOf("IKEv2", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 val.IndexOf("L2TP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 val.IndexOf("PPTP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 val.IndexOf("SSTP", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            curHasVpnDevice = true;
                        }
                    }
                }
            }
            flush();
            return list;
        }

        public static List<PhonebookEntryInfo> ListPhonebookEntries()
        {
            bool readFailed;
            return ListPhonebookEntries(out readFailed);
        }

        public static List<PhonebookEntryInfo> ListPhonebookEntries(out bool readFailed, bool preserveDuplicateNames = false)
        {
            readFailed = false;
            var list = new List<PhonebookEntryInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new[]
            {
                new { Path = UserPhonebookPath, IsAllUsers = false },
                new { Path = AllUsersPhonebookPath, IsAllUsers = true }
            };

            foreach (var item in paths)
            {
                if (!File.Exists(item.Path)) continue;
                try
                {
                    Encoding enc;
                    string text = ReadTextDetectEncoding(item.Path, out enc);
                    foreach (var entry in ParsePhonebookText(text, item.Path, item.IsAllUsers))
                    {
                        if (preserveDuplicateNames || seen.Add(entry.Name)) list.Add(entry);
                    }
                }
                catch (Exception ex)
                {
                    readFailed = true;
                    AppLogger.Error("读取电话簿失败（" + item.Path + "）：" + ex.Message);
                }
            }
            return list.OrderByDescending(e => e.IsPppoe).ThenBy(e => e.HasNonAscii).ThenBy(e => e.Name).ToList();
        }

        /// <summary>
        /// 检测目标连接是否与其他连接共用了同一个非零 DialParamsUID（典型于旧版克隆遗留）。
        /// </summary>
        public static string FindSharedDialUidPeer(string connectionName, List<PhonebookEntryInfo> entries = null)
        {
            if (string.IsNullOrWhiteSpace(connectionName)) return "";
            var list = entries ?? ListPhonebookEntries();
            var self = list.FirstOrDefault(e => string.Equals(e.Name, connectionName, StringComparison.OrdinalIgnoreCase));
            if (self == null || string.IsNullOrWhiteSpace(self.DialParamsUid) || self.DialParamsUid == "0")
                return "";

            var peer = list.FirstOrDefault(e =>
                !string.Equals(e.Name, self.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.DialParamsUid, self.DialParamsUid, StringComparison.OrdinalIgnoreCase));
            return peer != null ? peer.Name : "";
        }

        /// <summary>
        /// 若目标条目与其他条目共享了非零 DialParamsUID，将其替换为独立的随机正整数 UID，彻底断开凭据耦合。
        /// </summary>
        public static bool EnsureUniqueDialParamsUid(string connectionName, string pbkPath, List<PhonebookEntryInfo> knownEntries = null, bool assignMissing = false)
        {
            if (string.IsNullOrWhiteSpace(connectionName) || string.IsNullOrWhiteSpace(pbkPath) || !File.Exists(pbkPath))
                return false;

            Encoding enc;
            string text = ReadTextDetectEncoding(pbkPath, out enc);
            var parsed = ParsePhonebookText(text, pbkPath, false);
            var self = parsed.FirstOrDefault(e => string.Equals(e.Name, connectionName, StringComparison.OrdinalIgnoreCase));
            if (self == null) return false;

            var peers = knownEntries ?? parsed;
            if (!HasSharedCredentialSlot(self, peers) && !(assignMissing && ReadDialUid(self.DialParamsUid) == 0)) return false;

            var usedUids = new HashSet<uint>(peers.Select(e => ReadDialUid(e.DialParamsUid)));
            var rng = new Random(Guid.NewGuid().GetHashCode());
            uint newUid = 0;
            for (int tries = 0; tries < 20; tries++)
            {
                uint candidate = (uint)rng.Next(100000, int.MaxValue);
                if (!usedUids.Contains(candidate)) { newUid = candidate; break; }
            }
            if (newUid == 0) throw new InvalidOperationException("无法分配独立宽带凭据槽。");

            var lines = text.Replace("\r\n", "\n").Split('\n');
            var output = new List<string>(lines.Length);
            bool inTarget = false;
            bool replaced = false;
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.StartsWith("[") && t.EndsWith("]"))
                {
                    if (inTarget && !replaced)
                    {
                        output.Add("DialParamsUID=" + newUid);
                        replaced = true;
                    }
                    string sec = t.Substring(1, t.Length - 2).Trim();
                    inTarget = string.Equals(sec, connectionName, StringComparison.OrdinalIgnoreCase);
                    output.Add(raw);
                }
                else if (inTarget && t.StartsWith("DialParamsUID=", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add("DialParamsUID=" + newUid);
                    replaced = true;
                }
                else
                {
                    output.Add(raw);
                }
            }
            if (inTarget && !replaced) output.Add("DialParamsUID=" + newUid);

            EnsurePhonebookWritableOrThrow(pbkPath, "分配独立宽带凭据槽");
            WritePhonebookTextSafe(pbkPath, string.Join("\r\n", output), enc);
            AppLogger.Info("已为宽带「" + connectionName + "」分配独立的 DialParamsUID=" + newUid + "，解除与旧连接的凭据共用。");
            return true;
        }

        public static void CreateStandardBroadbandEntry(string entryName, string overridePbkPath = null)
        {
            if (!IsValidAsciiEntryName(entryName))
                throw new ArgumentException("新建连接名必须是纯英文/数字（不含特殊符号，例如 Broadband）。");

            string cleanName = entryName.Trim();
            if (overridePbkPath == null)
            {
                var all = ListPhonebookEntries();
                if (all.Any(e => string.Equals(e.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("电话簿中已存在连接「" + cleanName + "」，请换一个名称。");
            }

            string dstPbk = overridePbkPath ?? UserPhonebookPath;
            Directory.CreateDirectory(Path.GetDirectoryName(dstPbk));

            string existing = "";
            Encoding enc = new UTF8Encoding(false);
            if (File.Exists(dstPbk))
            {
                existing = ReadTextDetectEncoding(dstPbk, out enc);
                if (Regex.IsMatch(existing, @"(?mi)^\[" + Regex.Escape(cleanName) + @"\]\s*$"))
                {
                    throw new InvalidOperationException("电话簿中已存在连接「" + cleanName + "」。");
                }
            }

            string template = string.Format(
                "[{0}]\r\n" +
                "Encoding=1\r\n" +
                "Type=5\r\n" +
                "AutoLogon=0\r\n" +
                "UseRasCredentials=1\r\n" +
                "DialParamsUID=0\r\n" +
                "BaseProtocol=1\r\n" +
                "VpnStrategy=0\r\n" +
                "ExcludedProtocols=0\r\n" +
                "LcpExtensions=1\r\n" +
                "DataEncryption=8\r\n" +
                "SwCompression=0\r\n" +
                "NegotiateMultilinkAlways=0\r\n" +
                "SkipNwcWarning=0\r\n" +
                "SkipDownLevelDialog=0\r\n" +
                "SkipDoubleDialDialog=0\r\n" +
                "DialMode=0\r\n" +
                "OverridePref=15\r\n" +
                "RedialAttempts=3\r\n" +
                "RedialSeconds=60\r\n" +
                "IdleDisconnectSeconds=0\r\n" +
                "RedialOnLinkFailure=1\r\n" +
                "CallbackMode=0\r\n" +
                "IpPrioritizeRemote=1\r\n" +
                "IpHeaderCompression=0\r\n" +
                "IpAssign=1\r\n" +
                "IpDnsAssign=1\r\n" +
                "Ipv6Assign=1\r\n" +
                "Ipv6DnsAssign=1\r\n" +
                "Ipv6PrioritizeRemote=1\r\n" +
                "MEDIA=rastapi\r\n" +
                "Port=PPPoE\r\n" +
                "Device=WAN Miniport (PPPOE)\r\n" +
                "PhoneNumber=\r\n",
                cleanName);

            string content = string.IsNullOrWhiteSpace(existing) ? template : (existing.TrimEnd() + "\r\n\r\n" + template);
            WritePhonebookTextSafe(dstPbk, content, enc);
            AppLogger.Info("已新建标准纯英文 PPPoE 宽带连接「" + cleanName + "」。");
        }

        internal static string ResolveUniquePppoePath(string name)
        {
            bool failed;
            var entries = ListPhonebookEntries(out failed, true);
            var matches = entries.Where(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            return !failed && matches.Count == 1 && matches[0].IsPppoe ? matches[0].PhonebookPath : null;
        }

        public static string ResolvePhonebookPath(string connectionName, List<PhonebookEntryInfo> preloaded = null)
        {
            if (string.IsNullOrWhiteSpace(connectionName)) return null;
            var entries = preloaded ?? ListPhonebookEntries();
            var hit = entries.FirstOrDefault(e =>
                string.Equals(e.Name, connectionName, StringComparison.OrdinalIgnoreCase));
            return hit != null ? hit.PhonebookPath : null;
        }

        /// <summary>
        /// 将中文宽带克隆为纯英文连接。严格剥离 Guid 与 DialParamsUID（写入 DialParamsUID=0），确保不与源连接共用 Windows 凭据槽。
        /// </summary>
        internal static List<PhonebookEntryInfo> ValidateMigrationEntries(string sourceName, string targetName, string overridePbkPath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceName) || !IsValidAsciiEntryName(targetName) ||
                string.Equals(sourceName, targetName.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("请选择两个不同的宽带条目，目标名称须为英文或数字。");
            var entries = ReadCredentialSlotEntries(overridePbkPath, overridePbkPath != null);
            var sources = entries.Where(e => string.Equals(e.Name, sourceName, StringComparison.OrdinalIgnoreCase)).ToList();
            var targets = entries.Where(e => string.Equals(e.Name, targetName.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (sources.Count != 1 || !sources[0].IsPppoe)
                throw new InvalidOperationException("无法唯一确认迁移源为 PPPoE 宽带。");
            if (targets.Count > 1 || (targets.Count == 1 && !targets[0].IsPppoe))
                throw new InvalidOperationException("目标名称与现有 VPN、其他连接或同名宽带冲突。");
            return entries;
        }

        public static bool CloneEntryToAscii(string sourceName, string targetName, string backupDir, string overridePbkPath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceName)) throw new ArgumentException("源宽带连接名不能为空。");
            if (!IsValidAsciiEntryName(targetName))
                throw new ArgumentException("目标连接名必须是纯英文/数字（例如 Broadband）。");

            string cleanTarget = targetName.Trim();
            var known = ValidateMigrationEntries(sourceName, cleanTarget, overridePbkPath);
            string srcPbk = ResolvePhonebookPath(sourceName, known);
            string existingTargetPath = ResolvePhonebookPath(cleanTarget, known);
            if (string.IsNullOrEmpty(srcPbk) || !File.Exists(srcPbk))
                throw new FileNotFoundException("电话簿中找不到源宽带连接：" + sourceName);

            // 若源在 AllUsers 电话簿，先判断目录可写性；无管理员权限时安全落盘到当前用户电话簿并明确记录备份目标
            string dstPbk = existingTargetPath ?? srcPbk;
            if (existingTargetPath == null && overridePbkPath == null && string.Equals(srcPbk, AllUsersPhonebookPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsDirectoryWritable(Path.GetDirectoryName(srcPbk)))
                {
                    dstPbk = UserPhonebookPath;
                    AppLogger.Info("源连接位于所有用户电话簿且当前无写权限，克隆目标已切换至当前用户电话簿：" + dstPbk);
                }
            }

            Directory.CreateDirectory(backupDir);
            if (File.Exists(dstPbk))
            {
                File.Copy(dstPbk, Path.Combine(backupDir, "rasphone.pbk.bak"), true);
                FileSafe.AtomicWriteAllText(Path.Combine(backupDir, "rasphone_origin.txt"), dstPbk, new UTF8Encoding(false));
            }
            if (!string.Equals(srcPbk, dstPbk, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(srcPbk, Path.Combine(backupDir, "rasphone_src.pbk.bak"), true);
            }

            Encoding enc;
            string text = ReadTextDetectEncoding(srcPbk, out enc);

            if (existingTargetPath != null)
            {
                EnsureUniqueDialParamsUid(cleanTarget, existingTargetPath, known);
                return false;
            }

            var lines = text.Replace("\r\n", "\n").Split('\n');
            var sectionLines = new List<string>();
            bool capturing = false;
            bool wroteDialUid = false;
            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    string secName = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    if (capturing) break;
                    if (string.Equals(secName, sourceName, StringComparison.OrdinalIgnoreCase))
                    {
                        capturing = true;
                        sectionLines.Add("[" + cleanTarget + "]");
                        continue;
                    }
                }
                else if (capturing)
                {
                    // 剥离 Guid 与源连接的 DialParamsUID，彻底避免与中文连接共用 Windows 凭据槽
                    if (trimmed.StartsWith("Guid=", StringComparison.OrdinalIgnoreCase)) continue;
                    if (trimmed.StartsWith("DialParamsUID=", StringComparison.OrdinalIgnoreCase))
                    {
                        sectionLines.Add("DialParamsUID=0");
                        wroteDialUid = true;
                        continue;
                    }
                    sectionLines.Add(rawLine);
                }
            }

            if (sectionLines.Count == 0)
                throw new InvalidOperationException("无法从电话簿提取连接配置段：" + sourceName);
            if (!wroteDialUid)
                sectionLines.Insert(1, "DialParamsUID=0");

            string dstDir = Path.GetDirectoryName(dstPbk);
            if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
            string dstBase = "";
            Encoding dstEnc = enc;
            if (string.Equals(srcPbk, dstPbk, StringComparison.OrdinalIgnoreCase))
            {
                dstBase = text.TrimEnd();
            }
            else if (File.Exists(dstPbk))
            {
                dstBase = ReadTextDetectEncoding(dstPbk, out dstEnc).TrimEnd();
                if (Regex.IsMatch(dstBase, @"(?mi)^\[" + Regex.Escape(cleanTarget) + @"\]\s*$"))
                {
                    throw new InvalidOperationException("迁移期间出现同名电话簿条目，请刷新后重试。");
                }
            }

            string newSection = string.Join("\r\n", sectionLines) + "\r\n";
            string appended = string.IsNullOrEmpty(dstBase) ? newSection : (dstBase + "\r\n\r\n" + newSection);
            WritePhonebookTextSafe(dstPbk, appended, dstEnc);
            AppLogger.Info("已将中文宽带「" + sourceName + "」克隆为独立英文连接「" + cleanTarget + "」（DialParamsUID 已重置）。");
            return true;
        }

        private static bool IsDirectoryWritable(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            string probe = Path.Combine(dir, ".yelink_write_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(probe, "ok", new UTF8Encoding(false));
                File.Delete(probe);
                return true;
            }
            catch
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
                return false;
            }
        }

        internal static void EnsurePhonebookWritableOrThrow(string pbkPath, string actionLabel)
        {
            try
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(pbkPath));
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                if (!IsDirectoryWritable(directory))
                    throw new UnauthorizedAccessException();
                if (!File.Exists(pbkPath)) return;
                if ((File.GetAttributes(pbkPath) & FileAttributes.ReadOnly) != 0)
                    throw new UnauthorizedAccessException();
                using (File.Open(pbkPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
            }
            catch (UnauthorizedAccessException ex) { throw PhonebookAccessDenied(pbkPath, actionLabel, ex); }
        }

        private static UnauthorizedAccessException PhonebookAccessDenied(string pbkPath, string actionLabel, Exception inner = null)
        {
            string message = actionLabel + "失败：电话簿不可写。请检查文件是否只读及当前用户的写入权限。";
            if (string.Equals(Path.GetFullPath(pbkPath), AllUsersPhonebookPath, StringComparison.OrdinalIgnoreCase))
                message += "所有用户共享电话簿（ProgramData）需要管理员权限，请以管理员身份运行 YeLink 后重试。";
            return new UnauthorizedAccessException(message, inner);
        }

        /// <summary>
        /// 分段合并还原电话簿：
        /// 1. 覆盖前先把当前电话簿另存为 rasphone.pbk.before-restore；
        /// 2. 还原备份中的所有连接段，同时保留备份之后用户在当前电话簿中新创建的连接，避免整文件覆盖导致新连接消失。
        /// </summary>
        public static int MergeRestorePhonebook(string backupPbkPath, string targetPbkPath)
        {
            if (string.IsNullOrWhiteSpace(backupPbkPath) || !File.Exists(backupPbkPath))
                throw new FileNotFoundException("找不到备份电话簿文件：" + backupPbkPath);
            if (string.IsNullOrWhiteSpace(targetPbkPath))
                throw new ArgumentException("目标电话簿路径不能为空。");

            Encoding bakEnc;
            string bakText = ReadTextDetectEncoding(backupPbkPath, out bakEnc);
            var bakSections = SplitPhonebookSections(bakText);
            if (bakSections.Count == 0)
                throw new InvalidOperationException("备份电话簿内容为空或格式无效，已中止还原。");

            EnsurePhonebookWritableOrThrow(targetPbkPath, "合并还原电话簿");
            Encoding dstEnc = bakEnc;
            var curSections = new List<KeyValuePair<string, List<string>>>();
            if (File.Exists(targetPbkPath))
            {
                // 第三道防线：字节级拷贝当前电话簿作为 .before-restore 备份，不经任何解码重编码
                File.Copy(targetPbkPath, targetPbkPath + ".before-restore", true);
                string curText = ReadTextDetectEncoding(targetPbkPath, out dstEnc);
                curSections = SplitPhonebookSections(curText);
            }

            var bakNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mergedBlocks = new List<string>();
            foreach (var sec in bakSections)
            {
                bakNames.Add(sec.Key);
                mergedBlocks.Add(string.Join("\r\n", sec.Value).TrimEnd());
            }

            int preservedNew = 0;
            foreach (var sec in curSections)
            {
                if (!bakNames.Contains(sec.Key))
                {
                    mergedBlocks.Add(string.Join("\r\n", sec.Value).TrimEnd());
                    preservedNew++;
                }
            }

            string finalContent = string.Join("\r\n\r\n", mergedBlocks) + "\r\n";
            WritePhonebookTextSafe(targetPbkPath, finalContent, dstEnc);
            AppLogger.Info("已按分段合并方式还原电话簿（还原 " + bakSections.Count + " 项，保留新建连接 " + preservedNew + " 项）。");
            return preservedNew;
        }

        private static List<KeyValuePair<string, List<string>>> SplitPhonebookSections(string text)
        {
            var result = new List<KeyValuePair<string, List<string>>>();
            if (string.IsNullOrEmpty(text)) return result;

            var lines = text.Replace("\r\n", "\n").Split('\n');
            string curName = null;
            List<string> curLines = null;

            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.StartsWith("[") && t.EndsWith("]") && t.Length > 2)
                {
                    if (curName != null && curLines != null)
                    {
                        result.Add(new KeyValuePair<string, List<string>>(curName, curLines));
                    }
                    curName = t.Substring(1, t.Length - 2).Trim();
                    curLines = new List<string> { raw };
                }
                else if (curLines != null)
                {
                    curLines.Add(raw);
                }
            }

            if (curName != null && curLines != null)
            {
                result.Add(new KeyValuePair<string, List<string>>(curName, curLines));
            }
            return result;
        }

        /// <summary>
        /// 备份后安全删除电话簿中的宽带条目（优先调用 RasDeleteEntryW，离线测试文件时回退段落移除）。
        /// </summary>
        public static void DeleteEntry(string connectionName, string backupDir, string overridePbkPath = null)
        {
            if (string.IsNullOrWhiteSpace(connectionName))
                throw new ArgumentException("连接名不能为空。");

            string pbk = overridePbkPath ?? ResolvePhonebookPath(connectionName);
            if (string.IsNullOrEmpty(pbk) || !File.Exists(pbk))
                throw new FileNotFoundException("电话簿中找不到连接「" + connectionName + "」。");

            if (!string.IsNullOrEmpty(backupDir))
            {
                Directory.CreateDirectory(backupDir);
                File.Copy(pbk, Path.Combine(backupDir, "rasphone.pbk.bak"), true);
                FileSafe.AtomicWriteAllText(Path.Combine(backupDir, "rasphone_origin.txt"), pbk, new UTF8Encoding(false));
            }

            if (overridePbkPath == null)
            {
                var hu = HangUpDetailed(connectionName, 4000);
                RequireDisconnectedForDeletion(hu);
                int rc = RasDeleteEntryW(pbk, connectionName);
                if (rc != 0)
                    throw new InvalidOperationException("删除系统宽带「" + connectionName + "」失败（RAS 错误 " + rc + "）。若该连接为所有用户共享，请尝试以管理员身份或系统设置删除。");
            }
            else
            {
                RemoveSectionFromPhonebookFile(pbk, connectionName);
            }
            AppLogger.Info("已安全删除宽带连接「" + connectionName + "」。");
        }

        private static void RemoveSectionFromPhonebookFile(string pbkPath, string connectionName)
        {
            Encoding enc;
            string text = ReadTextDetectEncoding(pbkPath, out enc);
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var output = new List<string>(lines.Length);
            bool skipping = false;
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.StartsWith("[") && t.EndsWith("]"))
                {
                    string sec = t.Substring(1, t.Length - 2).Trim();
                    skipping = string.Equals(sec, connectionName, StringComparison.OrdinalIgnoreCase);
                    if (!skipping) output.Add(raw);
                }
                else if (!skipping)
                {
                    output.Add(raw);
                }
            }
            WritePhonebookTextSafe(pbkPath, string.Join("\r\n", output).Trim() + "\r\n", enc);
        }

        internal static void RequireDisconnectedForDeletion(HangUpResult result)
        {
            if (result == HangUpResult.Unknown)
                throw new InvalidOperationException("无法确认连接已断开，已取消删除。");
            if (result != HangUpResult.Disconnected)
                throw new InvalidOperationException("连接仍在线，已取消删除。");
        }

        internal sealed class ActiveRasConn
        {
            public string EntryName;
            public IntPtr Handle;
            public int State;
            public int QueryError;
            public int ConnectionError;
        }

        private static List<ActiveRasConn> EnumActiveConnections(out int errorCode)
        {
            errorCode = 0;
            var result = new List<ActiveRasConn>();
            int recordSize = IntPtr.Size == 8 ? 1372 : 1368;
            int entryOffset = IntPtr.Size == 8 ? 12 : 8;
            int count = 16;
            IntPtr buffer = IntPtr.Zero;

            try
            {
                while (true)
                {
                    int totalBytes = recordSize * count;
                    buffer = Marshal.AllocHGlobal(totalBytes);
                    for (int i = 0; i < count; i++)
                    {
                        Marshal.WriteInt32(buffer, i * recordSize, recordSize);
                    }
                    int cb = totalBytes;
                    int connCount = 0;
                    int rc = RasEnumConnectionsW(buffer, ref cb, out connCount);
                    if (rc == 603)
                    {
                        Marshal.FreeHGlobal(buffer);
                        buffer = IntPtr.Zero;
                        count = Math.Max(connCount + 2, (int)Math.Ceiling((double)cb / recordSize) + 2);
                        if (count > 512)
                        {
                            errorCode = 603;
                            AppLogger.Error("RasEnumConnectionsW 缓冲区扩容超过上限（512），枚举失败。");
                            break;
                        }
                        continue;
                    }
                    if (rc != 0)
                    {
                        errorCode = rc;
                        AppLogger.Warn("RasEnumConnectionsW 枚举活动连接失败（RAS 错误 " + rc + "）。");
                        break;
                    }

                    for (int i = 0; i < connCount; i++)
                    {
                        int baseOff = i * recordSize;
                        IntPtr handle = Marshal.ReadIntPtr(buffer, baseOff + 4);
                        string name = Marshal.PtrToStringUni(IntPtr.Add(buffer, baseOff + entryOffset)) ?? "";
                        int statusErr, connErr;
                        int state = QueryHandleState(handle, out statusErr, out connErr);
                        result.Add(new ActiveRasConn
                        {
                            EntryName = name, Handle = handle, State = state, QueryError = statusErr, ConnectionError = connErr
                        });
                    }
                    break;
                }
            }
            catch (Exception ex)
            {
                errorCode = -1;
                AppLogger.Error("枚举 RAS 活动连接时发生异常：" + ex.Message);
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
            return result;
        }

        private static int QueryHandleState(IntPtr handle, out int rasError)
        {
            int connectionError;
            return QueryHandleState(handle, out rasError, out connectionError);
        }

        private static int QueryHandleState(IntPtr handle, out int rasError, out int connectionError)
        {
            rasError = 0;
            connectionError = 0;
            if (handle == IntPtr.Zero)
            {
                rasError = 6;
                return -1;
            }
            IntPtr statusBuf = Marshal.AllocHGlobal(512);
            try
            {
                for (int z = 0; z < 512; z++) Marshal.WriteByte(statusBuf, z, 0);
                Marshal.WriteInt32(statusBuf, 0, 304);
                rasError = RasGetConnectStatusW(handle, statusBuf);
                if (rasError == 0)
                {
                    connectionError = Marshal.ReadInt32(statusBuf, 8);
                    return Marshal.ReadInt32(statusBuf, 4);
                }
                return -1;
            }
            finally
            {
                Marshal.FreeHGlobal(statusBuf);
            }
        }

        private static bool WaitForHandleDisconnected(IntPtr handle, string connectionName, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(300, timeoutMs));
            while (DateTime.UtcNow < deadline)
            {
                bool handleDone = (handle == IntPtr.Zero);
                if (!handleDone)
                {
                    int stErr;
                    int st = QueryHandleState(handle, out stErr);
                    if (stErr == 6 || (stErr == 0 && st == 8193))
                    {
                        handleDone = true;
                    }
                }

                if (handleDone)
                {
                    int enumErr;
                    var active = EnumActiveConnections(out enumErr);
                    if (enumErr == 0)
                    {
                        bool stillPresent = !string.IsNullOrWhiteSpace(connectionName) &&
                            active.Any(c => string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase) && c.State != 8193);
                        if (!stillPresent) return true;
                    }
                }
                Thread.Sleep(150);
            }
            AppLogger.Warn("等待 RAS 句柄拆链超时（" + timeoutMs + "ms）：" + connectionName);
            return false;
        }

        private static bool VerifyConnectedAfterDial(IntPtr handle, string connectionName, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(300, timeoutMs));
            while (DateTime.UtcNow < deadline)
            {
                if (handle != IntPtr.Zero)
                {
                    int stErr;
                    int st = QueryHandleState(handle, out stErr);
                    if (stErr == 0 && st == 8192) return true;
                    if (stErr == 6 || (stErr == 0 && st == 8193)) return false;
                }
                var stInfo = GetStatus(connectionName);
                if (!stInfo.QueryFailed && stInfo.Connected) return true;
                Thread.Sleep(150);
            }
            return false;
        }

        public static RasStatusInfo GetStatus(string connectionName, List<PhonebookEntryInfo> preloaded = null)
        {
            int enumErr;
            var conns = EnumActiveConnections(out enumErr);
            var entries = preloaded ?? ListPhonebookEntries();
            return BuildStatus(connectionName, entries, conns, enumErr);
        }

        internal static RasStatusInfo BuildStatus(string connectionName, List<PhonebookEntryInfo> entries,
            List<ActiveRasConn> conns, int enumErr)
        {
            var pppoeNames = new HashSet<string>(entries.Where(e => e.IsPppoe).Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            if (enumErr == 0)
            {
                var unknown = conns.FirstOrDefault(c => c.QueryError != 0 &&
                    (string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase) || pppoeNames.Contains(c.EntryName)));
                if (unknown != null) enumErr = unknown.QueryError;
            }
            if (enumErr != 0)
            {
                return new RasStatusInfo
                {
                    Connected = false,
                    QueryFailed = true,
                    QueryErrorCode = enumErr,
                    StateCode = -1,
                    StateText = "状态查询失败(" + enumErr + ")",
                    Ipv4 = "",
                    Ipv6 = "",
                    ConnectionName = connectionName,
                    ActiveOtherPppoe = ""
                };
            }

            var otherActive = conns.FirstOrDefault(c =>
                c.State == 8192 &&
                !string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase) &&
                pppoeNames.Contains(c.EntryName));
            string activeOtherName = otherActive != null ? otherActive.EntryName : "";

            var connected = conns.FirstOrDefault(c =>
                string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase) && c.State == 8192);
            if (connected != null)
            {
                return new RasStatusInfo
                {
                    Connected = true,
                    QueryFailed = false,
                    QueryErrorCode = 0,
                    StateCode = 8192,
                    StateText = "已连接",
                    Ipv4 = NetworkService.GetInterfaceIpv4(connectionName),
                    Ipv6 = NetworkService.GetInterfaceIpv6(connectionName),
                    ConnectionName = connectionName,
                    ActiveOtherPppoe = activeOtherName
                };
            }

            var other = conns.FirstOrDefault(c =>
                string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase));
            if (other != null)
            {
                return new RasStatusInfo
                {
                    Connected = false,
                    QueryFailed = false,
                    QueryErrorCode = 0,
                    StateCode = other.State,
                    ConnectionErrorCode = other.ConnectionError,
                    StateText = other.State == 8193 ? "已断开" : "拨号中(" + other.State + ")",
                    Ipv4 = "",
                    Ipv6 = "",
                    ConnectionName = connectionName,
                    ActiveOtherPppoe = activeOtherName
                };
            }

            return new RasStatusInfo
            {
                Connected = false,
                QueryFailed = false,
                QueryErrorCode = 0,
                StateCode = 8193,
                StateText = "未连接",
                Ipv4 = "",
                Ipv6 = "",
                ConnectionName = connectionName,
                ActiveOtherPppoe = activeOtherName
            };
        }

        private static bool TryHangUpStaleForDial(string connectionName, out RasDialOutcome failure)
        {
            failure = null;
            try
            {
                HangUpStale(connectionName);
                return true;
            }
            catch (InvalidOperationException ex)
            {
                AppLogger.Warn("拨号前清理残留句柄失败：" + ex.Message);
                failure = new RasDialOutcome
                {
                    ErrorCode = -3,
                    Message = ex.Message
                };
                return false;
            }
        }

        public static int HangUpStale(string connectionName)
        {
            int enumErr;
            var conns = EnumActiveConnections(out enumErr);
            if (enumErr != 0)
            {
                throw new InvalidOperationException("拨号前无法确认 RAS 状态（错误 " + enumErr + "）。");
            }

            int cleaned = 0;
            var handles = new List<IntPtr>();
            foreach (var c in SelectHangUpTargets(conns, connectionName))
            {
                if (c.State != 8192 && c.Handle != IntPtr.Zero)
                {
                    int result = RasHangUpW(c.Handle);
                    if (result != 0 && result != 6)
                        throw new InvalidOperationException("无法清理拨号句柄（RAS 错误 " + result + "）。");
                    handles.Add(c.Handle);
                    if (result == 0) cleaned++;
                }
            }
            if (handles.Count > 0)
            {
                AppLogger.Warn("拨号前清理了 " + cleaned + " 个残留半开 RAS 句柄，正在等待端口释放。");
                foreach (var h in handles)
                {
                    if (!WaitForHandleDisconnected(h, connectionName, 2500))
                        throw new InvalidOperationException("无法确认旧拨号句柄已释放，本次拨号已中止。");
                }
            }
            return cleaned;
        }

        public static HangUpResult HangUpDetailed(string connectionName, int timeoutMs = 4000)
        {
            int enumErr;
            var conns = EnumActiveConnections(out enumErr);
            if (enumErr != 0)
            {
                AppLogger.Error("执行断开前 RAS 枚举失败（错误 " + enumErr + "），无法确认连接状态。");
                return HangUpResult.Unknown;
            }

            List<ActiveRasConn> targets;
            try { targets = SelectHangUpTargets(conns, connectionName); }
            catch (InvalidOperationException) { return HangUpResult.Unknown; }

            if (targets.Count == 0)
            {
                return HangUpResult.Disconnected;
            }

            bool anyHangUpErr = false;
            foreach (var c in targets)
            {
                int hrc = RasHangUpW(c.Handle);
                if (hrc != 0 && hrc != 6)
                {
                    anyHangUpErr = true;
                    AppLogger.Warn("RasHangUpW 返回错误码 " + hrc + "（连接：" + connectionName + "）。");
                }
            }

            DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(500, timeoutMs));
            int lastPollErr = 0;
            while (DateTime.UtcNow < deadline)
            {
                var after = EnumActiveConnections(out lastPollErr);
                if (lastPollErr == 0)
                {
                    bool stillAlive = after.Any(c =>
                        string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase) &&
                        c.State != 8193);
                    if (!stillAlive && !after.Any(c => c.QueryError != 0 &&
                        string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase)))
                        return HangUpResult.Disconnected;
                    if (after.Any(c => c.QueryError != 0 &&
                        string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase))) lastPollErr = -1;
                }
                Thread.Sleep(150);
            }

            if (lastPollErr != 0)
            {
                AppLogger.Warn("断开后状态核验枚举失败（错误 " + lastPollErr + "），断开结果未知。");
                return HangUpResult.Unknown;
            }
            if (anyHangUpErr)
            {
                AppLogger.Warn("连接「" + connectionName + "」断开后仍在活动中。");
            }
            return HangUpResult.StillConnected;
        }

        internal static List<ActiveRasConn> SelectHangUpTargets(List<ActiveRasConn> connections, string name)
        {
            var targets = connections.Where(c => string.Equals(c.EntryName, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targets.Any(c => c.QueryError != 0 || c.Handle == IntPtr.Zero))
                throw new InvalidOperationException("无法确认目标 RAS 状态，已停止挂断。");
            return targets;
        }

        public static bool HangUp(string connectionName)
        {
            return HangUpDetailed(connectionName, 4000) == HangUpResult.Disconnected;
        }

        public static RasDialOutcome Dial(string connectionName, string username, string password)
        {
            string pbk = ResolveUniquePppoePath(connectionName);
            if (string.IsNullOrEmpty(pbk))
            {
                return new RasDialOutcome
                {
                    ErrorCode = 623,
                    Message = "电话簿中找不到连接「" + connectionName + "」。",
                    IsFatal = true
                };
            }

            RasDialOutcome staleFail;
            if (!TryHangUpStaleForDial(connectionName, out staleFail))
                return staleFail;

            var p = new RASDIALPARAMS
            {
                dwSize = Marshal.SizeOf(typeof(RASDIALPARAMS)),
                szEntryName = connectionName,
                szPhoneNumber = "",
                szCallbackNumber = "",
                szUserName = username,
                szPassword = password,
                szDomain = "",
                dwSubEntry = 0,
                dwCallbackId = IntPtr.Zero
            };

            IntPtr handle = IntPtr.Zero;
            int rc;
            bool confirmedConnected = false;
            try
            {
                rc = RasDialW(IntPtr.Zero, pbk, ref p, 0, IntPtr.Zero, out handle);
                if (rc != 0 && handle != IntPtr.Zero)
                {
                    RasHangUpW(handle);
                    WaitForHandleDisconnected(handle, connectionName, 4000);
                }
                else if (rc == 0)
                {
                    confirmedConnected = VerifyConnectedAfterDial(handle, connectionName, 1500);
                    if (!confirmedConnected && handle != IntPtr.Zero)
                    {
                        RasHangUpW(handle);
                        WaitForHandleDisconnected(handle, connectionName, 3000);
                    }
                }
            }
            finally
            {
                p.szPassword = "";
                p.szUserName = "";
            }

            if (rc == 0)
            {
                if (!confirmedConnected)
                {
                    return new RasDialOutcome
                    {
                        ErrorCode = -2,
                        Message = "拨号返回成功，但二次状态核验未确认在线，已中止以免状态失真。"
                    };
                }
                return new RasDialOutcome { ErrorCode = 0, Message = "拨号成功" };
            }

            bool isAuth = (rc == 691);
            bool isFatal = (rc == 623 || rc == 797 || rc == 5);
            return new RasDialOutcome
            {
                ErrorCode = rc,
                Message = DescribeRasError(rc),
                IsAuthError = isAuth,
                IsFatal = isFatal
            };
        }

        private static string DescribeRasError(int code)
        {
            switch (code)
            {
                case 619: return "无法建立到远程计算机的连接，请检查网线或校园网线路。";
                case 623: return "找不到指定的宽带连接条目。";
                case 633: return "拨号端口已被占用，请稍候或先断开旧连接。";
                case 651: return "调制解调器或线路返回错误（651），请检查网线接口。";
                case 678: return "远程服务器无响应（678）。";
                case 691: return "宽带账号或密码错误（691）。";
                case 720: return "PPP 控制协议协商失败（720）。";
                case 797: return "找不到宽带调制解调器设备（797）。";
                case 815: return "宽带网络连接失败（815）。";
                default: return "拨号失败，系统错误码 " + code + "。";
            }
        }
    }
}
