using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace YeLink
{
    public static class AutostartService
    {
        public static bool IsInstalled(out string detail)
        {
            detail = "未开启开机自启";
            string xml = RunSchtasks("/Query /TN \"" + AppMeta.TaskName + "\" /XML");
            if (string.IsNullOrEmpty(xml)) return false;

            string delay = ExtractTag(xml, "Delay");
            string enabled = ExtractTag(xml, "Enabled");
            string args = ExtractTag(xml, "Arguments");
            if (string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase))
            {
                detail = "计划任务已禁用";
                return false;
            }
            string modeLabel = (args ?? "").IndexOf("--boot-once", StringComparison.OrdinalIgnoreCase) >= 0
                ? "开机拨完即退（不挂托盘）"
                : "开机进托盘常驻守护";
            detail = modeLabel + "（延迟 " + (string.IsNullOrEmpty(delay) ? "0s" : delay) + "）";
            return true;
        }

        public static string DetectConflictingDialer()
        {
            string xml = RunSchtasks("/Query /TN \"AutoDialer-Broadband\" /XML");
            if (!string.IsNullOrEmpty(xml))
            {
                string enabled = ExtractTag(xml, "Enabled");
                if (!string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return "检测到本机仍在启用宽途计划任务（AutoDialer-Broadband），启用 YeLink 开机自启前建议先停掉旧任务，避免双程序同时抢拨。";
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
                AppLogger.Info("已配置开机自启任务 " + AppMeta.TaskName + "（模式=" + bootArg + "，延迟 " + delaySeconds + " 秒）。");
            }
            finally
            {
                try { File.Delete(tmpXml); } catch { }
            }
        }

        public static void Uninstall()
        {
            string err;
            RunSchtasksFull("/Delete /TN \"" + AppMeta.TaskName + "\" /F", out err);
            AppLogger.Info("已取消开机自启任务 " + AppMeta.TaskName + "。");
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
                var tOut = System.Threading.Tasks.Task.Factory.StartNew(() => p.StandardOutput.ReadToEnd());
                var tErr = System.Threading.Tasks.Task.Factory.StartNew(() => p.StandardError.ReadToEnd());
                p.WaitForExit(15000);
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
