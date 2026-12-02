using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace YeLink
{
    public class AutostartStatus
    {
        public bool Installed { get; set; }
        public string Detail { get; set; }
        public bool PathMismatch { get; set; }
        public string CommandPath { get; set; }
        public string ConflictingDialer { get; set; }
    }

    public static class AutostartService
    {
        private static readonly object CacheLock = new object();
        private static DateTime _cacheExpires = DateTime.MinValue;
        private static AutostartStatus _cachedStatus;

        public static void InvalidateCache()
        {
            lock (CacheLock)
            {
                _cacheExpires = DateTime.MinValue;
                _cachedStatus = null;
            }
        }

        /// <summary>
        /// 带 30 秒短期缓存的状态查询，避免前端每 5 秒刷新时反复拉起 schtasks.exe 子进程。
        /// </summary>
        public static AutostartStatus GetStatusCached(string currentExePath, bool forceRefresh = false)
        {
            lock (CacheLock)
            {
                if (!forceRefresh && _cachedStatus != null && DateTime.Now < _cacheExpires)
                {
                    return _cachedStatus;
                }
            }

            bool installed;
            string detail;
            bool pathMismatch;
            string cmdPath;
            Inspect(currentExePath, out installed, out detail, out pathMismatch, out cmdPath);
            string conflict = DetectConflictingDialer();

            var st = new AutostartStatus
            {
                Installed = installed,
                Detail = detail,
                PathMismatch = pathMismatch,
                CommandPath = cmdPath,
                ConflictingDialer = conflict
            };

            lock (CacheLock)
            {
                _cachedStatus = st;
                _cacheExpires = DateTime.Now.AddSeconds(30);
            }
            return st;
        }

        public static bool IsInstalled(out string detail)
        {
            bool installed;
            bool mismatch;
            string cmd;
            Inspect(null, out installed, out detail, out mismatch, out cmd);
            return installed;
        }

        public static void Inspect(string currentExePath, out bool installed, out string detail, out bool pathMismatch, out string commandPath)
        {
            installed = false;
            detail = "未开启开机自启";
            pathMismatch = false;
            commandPath = "";

            string xml = RunSchtasks("/Query /TN \"" + AppMeta.TaskName + "\" /XML");
            if (string.IsNullOrEmpty(xml)) return;

            string delay = ExtractTag(xml, "Delay");
            string enabled = ExtractTag(xml, "Enabled");
            string args = ExtractTag(xml, "Arguments");
            string rawCmd = ExtractTag(xml, "Command");
            commandPath = (rawCmd ?? "").Trim().Trim('"');

            if (string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase))
            {
                detail = "计划任务已禁用";
                return;
            }

            installed = true;
            if (!string.IsNullOrWhiteSpace(currentExePath))
            {
                try
                {
                    string curFull = Path.GetFullPath(currentExePath);
                    bool exists = !string.IsNullOrEmpty(commandPath) && File.Exists(commandPath);
                    string cmdFull = !string.IsNullOrEmpty(commandPath) ? Path.GetFullPath(commandPath) : "";
                    if (!exists || !string.Equals(cmdFull, curFull, StringComparison.OrdinalIgnoreCase))
                    {
                        pathMismatch = true;
                    }
                }
                catch
                {
                    pathMismatch = true;
                }
            }

            string modeLabel = (args ?? "").IndexOf("--boot-once", StringComparison.OrdinalIgnoreCase) >= 0
                ? "开机拨完即退（不挂托盘）"
                : "开机进托盘常驻守护";
            if (pathMismatch)
            {
                detail = "程序路径已变动，开机自启需更新";
            }
            else
            {
                detail = modeLabel + "（延迟 " + (string.IsNullOrEmpty(delay) ? "0s" : delay) + "）";
            }
        }

        public static string DetectConflictingDialer()
        {
            string xml = RunSchtasks("/Query /TN \"AutoDialer-Broadband\" /XML");
            if (!string.IsNullOrEmpty(xml))
            {
                string enabled = ExtractTag(xml, "Enabled");
                if (!string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return "检测到本机仍在启用旧版拨号计划任务（AutoDialer-Broadband），启用 YeLink 开机自启前建议先停掉旧任务，避免双程序同时抢拨。";
                }
            }
            return "";
        }

        public static void Install(string exePath, int delaySeconds, string bootMode)
        {
            string user = WindowsIdentity.GetCurrent().Name;
            string workDir = Path.GetDirectoryName(exePath);
            string bootArg = (bootMode == "daemon") ? "--background" : "--boot-once";
            string delayXml = delaySeconds > 0
                ? string.Format("      <Delay>PT{0}S</Delay>\r\n", delaySeconds)
                : "";

            string taskXml = string.Format(@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>YeLink 登录后自动连接校园宽带（支持拨完即退或托盘守护）。</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{0}</UserId>
{1}    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{0}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Hidden>true</Hidden>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{2}</Command>
      <Arguments>{4}</Arguments>
      <WorkingDirectory>{3}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>", EscapeXml(user), delayXml, EscapeXml(exePath), EscapeXml(workDir), EscapeXml(bootArg));

            string tmpXml = Path.Combine(AppMeta.DataDir, "task_install.xml");
            File.WriteAllText(tmpXml, taskXml, Encoding.Unicode);
            try
            {
                string err;
                int code = RunSchtasksFull("/Create /TN \"" + AppMeta.TaskName + "\" /XML \"" + tmpXml + "\" /F", out err);
                if (code != 0) throw new InvalidOperationException("创建开机自启任务失败：" + err);
                InvalidateCache();
                AppLogger.Info("已配置开机自启任务 " + AppMeta.TaskName + "（模式=" + bootArg + "，延迟 " + delaySeconds + " 秒）。");
            }
            finally
            {
                try { File.Delete(tmpXml); } catch { }
            }
        }

        public static bool Uninstall()
        {
            string err;
            int code = RunSchtasksFull("/Delete /TN \"" + AppMeta.TaskName + "\" /F", out err);
            InvalidateCache();

            bool stillInstalled;
            string detail;
            bool mismatch;
            string cmdPath;
            Inspect(null, out stillInstalled, out detail, out mismatch, out cmdPath);

            if (code == 0 || !stillInstalled)
            {
                AppLogger.Info("已取消开机自启任务 " + AppMeta.TaskName + "。");
                return true;
            }

            string failMsg = "取消开机自启任务失败（退出码 " + code + "）：" + (string.IsNullOrWhiteSpace(err) ? "计划任务仍存在" : err.Trim());
            AppLogger.Error(failMsg);
            throw new InvalidOperationException(failMsg);
        }

        /// <summary>
        /// 新版启动时自动修复指向旧目录/已删目录的开机计划任务与桌面快捷方式，防止多版本并存时旧版在后台偷偷拉起。
        /// </summary>
        public static bool AutoRepairStaleBindings(string currentExePath, YeLinkConfig cfg)
        {
            bool repairedAny = false;
            if (string.IsNullOrWhiteSpace(currentExePath) || cfg == null) return false;

            try
            {
                bool installed;
                string detail;
                bool pathMismatch;
                string cmdPath;
                Inspect(currentExePath, out installed, out detail, out pathMismatch, out cmdPath);
                if (installed && pathMismatch)
                {
                    Install(currentExePath, cfg.AutostartDelaySeconds, cfg.BootMode);
                    AppLogger.Info("检测到开机自启仍指向旧路径（" + cmdPath + "），已自动更新为当前程序路径。");
                    repairedAny = true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("自动更新开机自启旧路径失败：" + ex.Message);
            }

            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnkPath = Path.Combine(desktop, "YeLink 同步代理.lnk");
                if (File.Exists(lnkPath))
                {
                    Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                    object shell = Activator.CreateInstance(shellType);
                    object shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                    Type scType = shortcut.GetType();
                    string oldTarget = scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null) as string;
                    string curFull = Path.GetFullPath(currentExePath);
                    string oldFull = string.IsNullOrWhiteSpace(oldTarget) ? "" : Path.GetFullPath(oldTarget);
                    if (!string.Equals(curFull, oldFull, StringComparison.OrdinalIgnoreCase))
                    {
                        // 修改快捷方式前先备份旧目标记录与原 .lnk 文件，保留可追溯恢复路径
                        try
                        {
                            string recPath = Path.Combine(AppMeta.DataDir, "shortcut_previous_target.txt");
                            FileSafe.AtomicWriteAllText(recPath, DateTime.Now.ToString("o") + "|" + (oldTarget ?? ""), new UTF8Encoding(false));
                            string bakLnk = Path.Combine(AppMeta.DataDir, "YeLink 同步代理.lnk.bak");
                            File.Copy(lnkPath, bakLnk, true);
                        }
                        catch (Exception bakEx)
                        {
                            AppLogger.Warn("备份旧桌面快捷方式失败（将继续校验后更新）：" + bakEx.Message);
                        }

                        scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { currentExePath });
                        scType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(currentExePath) });
                        scType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
                        AppLogger.Info("检测到桌面快捷方式「YeLink 同步代理」指向旧路径（" + oldTarget + "），已备份旧目标并更新为当前版本。");
                        repairedAny = true;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("检查或更新桌面快捷方式失败：" + ex.Message);
            }

            return repairedAny;
        }

        private static string RunSchtasks(string args)
        {
            string err;
            string outText;
            int code = RunSchtasksFull(args, out err, out outText);
            return code == 0 ? outText : "";
        }

        private static int RunSchtasksFull(string args, out string err)
        {
            string dummy;
            return RunSchtasksFull(args, out err, out dummy);
        }

        private static int RunSchtasksFull(string args, out string err, out string outText)
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\schtasks.exe"),
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (Process p = Process.Start(psi))
            {
                if (p == null)
                {
                    outText = "";
                    err = "无法启动 schtasks.exe";
                    return -1;
                }
                var tOut = System.Threading.Tasks.Task.Factory.StartNew(() => p.StandardOutput.ReadToEnd());
                var tErr = System.Threading.Tasks.Task.Factory.StartNew(() => p.StandardError.ReadToEnd());
                bool exited = p.WaitForExit(15000);
                if (!exited)
                {
                    try { p.Kill(); } catch { }
                    outText = "";
                    err = "schtasks.exe 执行超时（15s）";
                    return -1;
                }
                System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { tOut, tErr }, 3000);
                outText = tOut.IsCompleted && !tOut.IsFaulted ? tOut.Result : "";
                err = tErr.IsCompleted && !tErr.IsFaulted ? tErr.Result : "";
                return p.ExitCode;
            }
        }

        private static string ExtractTag(string xml, string tag)
        {
            string open = "<" + tag + ">";
            string close = "</" + tag + ">";
            int a = xml.IndexOf(open, StringComparison.OrdinalIgnoreCase);
            if (a < 0) return "";
            a += open.Length;
            int b = xml.IndexOf(close, a, StringComparison.OrdinalIgnoreCase);
            return b > a ? xml.Substring(a, b - a).Trim() : "";
        }

        private static string EscapeXml(string s)
        {
            return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }
    }
}
