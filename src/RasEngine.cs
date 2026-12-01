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
            string pbk = overridePbkPath ?? ResolvePhonebookPath(connectionName);
            if (string.IsNullOrEmpty(pbk))
            {
                rasError = 623;
                return false;
            }

            // 第一性原理防护：写入前先解除可能残留的共享 DialParamsUID，避免改写到原中文宽带的凭据槽
            try { EnsureUniqueDialParamsUid(connectionName, pbk); } catch { }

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
                rasError = RasSetEntryDialParamsW(pbk, ref p, false);
                return rasError == 0;
            }
            finally
            {
                p.szPassword = "";
                p.szUserName = "";
            }
        }

        public static RasDialOutcome DialWithWindowsSavedCredential(string connectionName)
        {
            string pbk = ResolvePhonebookPath(connectionName);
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

            HangUpStale(connectionName);

            IntPtr handle = IntPtr.Zero;
            int rc;
            try
            {
                rc = RasDialW(IntPtr.Zero, pbk, ref p, 0, IntPtr.Zero, out handle);
                if (rc != 0 && handle != IntPtr.Zero)
                {
                    RasHangUpW(handle);
                    Thread.Sleep(400);
                }
            }
            finally
            {
                p.szPassword = "";
                p.szUserName = "";
            }

            if (rc == 0) return new RasDialOutcome { ErrorCode = 0, Message = "拨号成功（使用系统独立凭据）" };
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
            detected = new UTF8Encoding(false);
            return Encoding.UTF8.GetString(bytes);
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
                        if (seen.Add(entry.Name)) list.Add(entry);
                    }
                }
                catch
                {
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
        public static bool EnsureUniqueDialParamsUid(string connectionName, string pbkPath)
        {
            if (string.IsNullOrWhiteSpace(connectionName) || string.IsNullOrWhiteSpace(pbkPath) || !File.Exists(pbkPath))
                return false;

            Encoding enc;
            string text = ReadTextDetectEncoding(pbkPath, out enc);
            var parsed = ParsePhonebookText(text, pbkPath, false);
            var self = parsed.FirstOrDefault(e => string.Equals(e.Name, connectionName, StringComparison.OrdinalIgnoreCase));
            if (self == null) return false;

            bool shared = !string.IsNullOrWhiteSpace(self.DialParamsUid) &&
                self.DialParamsUid != "0" &&
                parsed.Any(e => !string.Equals(e.Name, self.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.DialParamsUid, self.DialParamsUid, StringComparison.OrdinalIgnoreCase));
            if (!shared) return false;

            var usedUids = new HashSet<string>(parsed.Select(e => e.DialParamsUid ?? ""), StringComparer.OrdinalIgnoreCase);
            var rng = new Random(Guid.NewGuid().GetHashCode());
            string newUid = "0";
            for (int tries = 0; tries < 20; tries++)
            {
                string cand = rng.Next(100000, int.MaxValue).ToString();
                if (!usedUids.Contains(cand)) { newUid = cand; break; }
            }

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

            File.WriteAllText(pbkPath, string.Join("\r\n", output), enc);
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
            File.WriteAllText(dstPbk, content, enc);
            AppLogger.Info("已新建标准纯英文 PPPoE 宽带连接「" + cleanName + "」。");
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
        public static bool CloneEntryToAscii(string sourceName, string targetName, string backupDir, string overridePbkPath = null)
        {
            if (string.IsNullOrWhiteSpace(sourceName)) throw new ArgumentException("源宽带连接名不能为空。");
            if (!IsValidAsciiEntryName(targetName))
                throw new ArgumentException("目标连接名必须是纯英文/数字（例如 Broadband）。");

            string cleanTarget = targetName.Trim();
            string srcPbk = overridePbkPath ?? ResolvePhonebookPath(sourceName);
            if (string.IsNullOrEmpty(srcPbk) || !File.Exists(srcPbk))
                throw new FileNotFoundException("电话簿中找不到源宽带连接：" + sourceName);

            Directory.CreateDirectory(backupDir);
            File.Copy(srcPbk, Path.Combine(backupDir, "rasphone.pbk.bak"), true);
            File.WriteAllText(Path.Combine(backupDir, "rasphone_origin.txt"), srcPbk, Encoding.UTF8);

            Encoding enc;
            string text = ReadTextDetectEncoding(srcPbk, out enc);

            if (Regex.IsMatch(text, @"(?mi)^\[" + Regex.Escape(cleanTarget) + @"\]\s*$"))
            {
                // 若已存在且曾由旧版克隆共用过 DialParamsUID，顺手解除共享
                EnsureUniqueDialParamsUid(cleanTarget, srcPbk);
                AppLogger.Info("电话簿中已存在英文连接「" + cleanTarget + "」，直接复用并已核验独立 UID。");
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

            string dstPbk = overridePbkPath ?? UserPhonebookPath;
            Directory.CreateDirectory(Path.GetDirectoryName(dstPbk));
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
                    EnsureUniqueDialParamsUid(cleanTarget, dstPbk);
                    AppLogger.Info("当前用户电话簿中已存在英文连接「" + cleanTarget + "」，直接复用。");
                    return false;
                }
            }

            string newSection = string.Join("\r\n", sectionLines) + "\r\n";
            string appended = string.IsNullOrEmpty(dstBase) ? newSection : (dstBase + "\r\n\r\n" + newSection);
            File.WriteAllText(dstPbk, appended, dstEnc);
            AppLogger.Info("已将中文宽带「" + sourceName + "」克隆为独立英文连接「" + cleanTarget + "」（DialParamsUID 已重置）。");
            return true;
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
                File.WriteAllText(Path.Combine(backupDir, "rasphone_origin.txt"), pbk, Encoding.UTF8);
            }

            if (overridePbkPath == null)
            {
                HangUp(connectionName);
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
            File.WriteAllText(pbkPath, string.Join("\r\n", output).Trim() + "\r\n", enc);
        }

        private class ActiveRasConn
        {
            public string EntryName;
            public IntPtr Handle;
            public int State;
        }

        private static List<ActiveRasConn> EnumActiveConnections()
        {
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
                        if (count > 512) break;
                        continue;
                    }
                    if (rc != 0) break;

                    for (int i = 0; i < connCount; i++)
                    {
                        int baseOff = i * recordSize;
                        IntPtr handle = Marshal.ReadIntPtr(buffer, baseOff + 4);
                        string name = Marshal.PtrToStringUni(IntPtr.Add(buffer, baseOff + entryOffset)) ?? "";
                        int state = -1;
                        if (handle != IntPtr.Zero)
                        {
                            IntPtr statusBuf = Marshal.AllocHGlobal(512);
                            try
                            {
                                for (int z = 0; z < 512; z++) Marshal.WriteByte(statusBuf, z, 0);
                                Marshal.WriteInt32(statusBuf, 0, 304);
                                if (RasGetConnectStatusW(handle, statusBuf) == 0)
                                {
                                    state = Marshal.ReadInt32(statusBuf, 4);
                                }
                            }
                            finally
                            {
                                Marshal.FreeHGlobal(statusBuf);
                            }
                        }
                        result.Add(new ActiveRasConn { EntryName = name, Handle = handle, State = state });
                    }
                    break;
                }
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
            return result;
        }

        public static RasStatusInfo GetStatus(string connectionName, List<PhonebookEntryInfo> preloaded = null)
        {
            var conns = EnumActiveConnections();
            var entries = preloaded ?? ListPhonebookEntries();
            var pppoeNames = new HashSet<string>(
                entries.Where(e => e.IsPppoe).Select(e => e.Name),
                StringComparer.OrdinalIgnoreCase);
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
                    StateCode = other.State,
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
                StateCode = 8193,
                StateText = "未连接",
                Ipv4 = "",
                Ipv6 = "",
                ConnectionName = connectionName,
                ActiveOtherPppoe = activeOtherName
            };
        }

        public static int HangUpStale(string connectionName)
        {
            int cleaned = 0;
            foreach (var c in EnumActiveConnections())
            {
                if (string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase) &&
                    c.State != 8192 && c.Handle != IntPtr.Zero)
                {
                    if (RasHangUpW(c.Handle) == 0) cleaned++;
                }
            }
            if (cleaned > 0)
            {
                AppLogger.Warn("拨号前清理了 " + cleaned + " 个残留半开 RAS 句柄。");
                Thread.Sleep(500);
            }
            return cleaned;
        }

        public static bool HangUp(string connectionName)
        {
            int hung = 0;
            foreach (var c in EnumActiveConnections())
            {
                if (string.Equals(c.EntryName, connectionName, StringComparison.OrdinalIgnoreCase) && c.Handle != IntPtr.Zero)
                {
                    if (RasHangUpW(c.Handle) == 0) hung++;
                }
            }
            if (hung > 0) Thread.Sleep(800);
            return !GetStatus(connectionName).Connected;
        }

        public static RasDialOutcome Dial(string connectionName, string username, string password)
        {
            string pbk = ResolvePhonebookPath(connectionName);
            if (string.IsNullOrEmpty(pbk))
            {
                return new RasDialOutcome
                {
                    ErrorCode = 623,
                    Message = "电话簿中找不到连接「" + connectionName + "」。",
                    IsFatal = true
                };
            }

            HangUpStale(connectionName);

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
            try
            {
                rc = RasDialW(IntPtr.Zero, pbk, ref p, 0, IntPtr.Zero, out handle);
                if (rc != 0 && handle != IntPtr.Zero)
                {
                    RasHangUpW(handle);
                    Thread.Sleep(400);
                }
            }
            finally
            {
                p.szPassword = "";
                p.szUserName = "";
            }

            if (rc == 0)
            {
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
