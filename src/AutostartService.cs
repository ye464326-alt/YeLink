using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml;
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

            TaskDefinition definition;
            string error;
            var status = QueryTask(AppMeta.TaskName, out definition, out error);
            if (status == TaskQueryResult.Missing) return;
            if (status == TaskQueryResult.Failed)
            {
                detail = "无法查询开机计划任务：" + error;
                return;
            }

            commandPath = definition.Command;
            if (!definition.Enabled)
            {
                detail = "计划任务或登录触发器已禁用";
                return;
            }
            string delay = definition.Delay;
            string args = definition.Arguments;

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
            TaskDefinition definition;
            string error;
            if (QueryTask("AutoDialer-Broadband", out definition, out error) == TaskQueryResult.Found && definition.Enabled)
                return "检测到本机仍在启用旧版拨号计划任务（AutoDialer-Broadband），启用 YeLink 开机自启前建议先停掉旧任务，避免双程序同时抢拨。";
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

            TaskDefinition definition;
            string queryError;
            var status = code == 0 ? TaskQueryResult.Missing : QueryTask(AppMeta.TaskName, out definition, out queryError);
            if (status == TaskQueryResult.Missing)
            {
                AppLogger.Info("已取消开机自启任务 " + AppMeta.TaskName + "。");
                return true;
            }
            string failMsg = "取消开机自启任务失败（退出码 " + code + "）：" +
                (status == TaskQueryResult.Failed ? "无法确认任务是否已删除" : "计划任务仍存在") +
                (string.IsNullOrWhiteSpace(err) ? "" : "。详情：" + err.Trim());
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

        internal sealed class TaskDefinition
        {
            public bool Enabled;
            public string Delay;
            public string Arguments;
            public string Command;
        }

        private enum TaskQueryResult { Found, Missing, Failed }

        private static TaskQueryResult QueryTask(string name, out TaskDefinition definition, out string error)
        {
            definition = null;
            error = "";
            object service = null, folder = null, task = null;
            bool lookingUpTask = false;
            try
            {
                var schedulerType = Type.GetTypeFromProgID("Schedule.Service", true);
                service = Activator.CreateInstance(schedulerType);
                schedulerType.InvokeMember("Connect", BindingFlags.InvokeMethod | BindingFlags.OptionalParamBinding, null, service,
                    new object[] { Type.Missing, Type.Missing, Type.Missing, Type.Missing });
                folder = schedulerType.InvokeMember("GetFolder", BindingFlags.InvokeMethod, null, service, new object[] { @"\" });
                lookingUpTask = true;
                task = folder.GetType().InvokeMember("GetTask", BindingFlags.InvokeMethod, null, folder, new object[] { name });
                lookingUpTask = false;
                string xml = (string)task.GetType().InvokeMember("Xml", BindingFlags.GetProperty, null, task, null);
                definition = ParseTaskDefinition(xml);
                return TaskQueryResult.Found;
            }
            catch (Exception ex)
            {
                int code = Marshal.GetHRForException(ex.GetBaseException());
                if (lookingUpTask && code == unchecked((int)0x80070002)) return TaskQueryResult.Missing;
                error = "错误 0x" + code.ToString("X8");
                return TaskQueryResult.Failed;
            }
            finally
            {
                foreach (object item in new[] { task, folder, service })
                    if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
            }
        }

        internal static TaskDefinition ParseTaskDefinition(string xml)
        {
            var document = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                document.Load(reader);
            var namespaces = new XmlNamespaceManager(document.NameTable);
            namespaces.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
            var task = document.SelectSingleNode("/t:Task", namespaces);
            if (task == null) throw new InvalidDataException("计划任务 XML 格式无效。");
            var triggers = task.SelectNodes("t:Triggers/t:LogonTrigger", namespaces).Cast<XmlNode>();
            var trigger = triggers.FirstOrDefault(n => IsEnabled(n.SelectSingleNode("t:Enabled", namespaces)));
            return new TaskDefinition
            {
                Enabled = IsEnabled(task.SelectSingleNode("t:Settings/t:Enabled", namespaces)) && trigger != null,
                Delay = trigger == null ? "" : NodeText(trigger.SelectSingleNode("t:Delay", namespaces)),
                Arguments = NodeText(task.SelectSingleNode("t:Actions/t:Exec/t:Arguments", namespaces)),
                Command = NodeText(task.SelectSingleNode("t:Actions/t:Exec/t:Command", namespaces)).Trim('"')
            };
        }

        private static bool IsEnabled(XmlNode node)
        {
            return node == null || XmlConvert.ToBoolean(NodeText(node));
        }

        private static string NodeText(XmlNode node)
        {
            return node == null ? "" : node.InnerText.Trim();
        }

        private static string EscapeXml(string s)
        {
            return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }
    }
}
