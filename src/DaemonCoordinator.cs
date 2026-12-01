using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using Microsoft.Win32;

namespace YeLink
{
    public class DaemonCoordinator : IDisposable
    {
        private readonly object _lock = new object();
        private readonly object _dialLock = new object();
        private YeLinkConfig _config;
        private Thread _worker;
        private FileSystemWatcher _pbkWatcher;
        private DateTime _lastPbkEvent = DateTime.MinValue;
        private volatile bool _running;
        private volatile bool _forceCheckNow;
        private volatile bool _manualDisconnectPause;
        private DateTime _nextDialAllowed = DateTime.MinValue;
        private int _authFailures;
        private int _transientFailures;
        private int _deadProxyStrikes;
        private string _daemonState = "待机中";

        public event Action StateChanged;
        public event Action<string, string, bool> NotifyBalloon;

        public DaemonCoordinator()
        {
            _config = ConfigStore.Load();
            AutoDetectFirstRunDefaults();
        }

        private void AutoDetectFirstRunDefaults()
        {
            bool changed = false;
            var entries = RasEngine.ListPhonebookEntries();
            var pppoeOnly = entries.Where(e => e.IsPppoe).ToList();
            bool currentIsValidPppoe = pppoeOnly.Any(e =>
                string.Equals(e.Name, _config.ConnectionName, StringComparison.OrdinalIgnoreCase));

            // 仅在首次运行（未连过网且配置文件尚不存在）时自动填充默认连接，避免用户删连接后静默乱切目标
            bool isFreshConfig = !File.Exists(AppMeta.ConfigPath);
            if (isFreshConfig && pppoeOnly.Count > 0 && !currentIsValidPppoe)
            {
                var asciiFirst = pppoeOnly.FirstOrDefault(e => !e.HasNonAscii);
                _config.ConnectionName = (asciiFirst ?? pppoeOnly[0]).Name;
                changed = true;
            }
            if (changed) ConfigStore.Save(_config);
        }

        public static int RunBootOnceSilent()
        {
            var cfg = ConfigStore.Load();
            AppLogger.Info("=== YeLink 开机单次直连模式启动（--boot-once，拨完即退不挂托盘） ===");
            if (string.IsNullOrWhiteSpace(cfg.ConnectionName))
            {
                AppLogger.Warn("未配置宽带连接名称，单次模式退出。");
                return 0;
            }

            var status = RasEngine.GetStatus(cfg.ConnectionName);
            if (status.Connected)
            {
                string policyMsg;
                ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                AppLogger.Info("宽带「" + cfg.ConnectionName + "」已在线（" + policyMsg + "），单次模式退出。");
                return 0;
            }

            if (!string.IsNullOrEmpty(status.ActiveOtherPppoe))
            {
                AppLogger.Warn("检测到旧宽带「" + status.ActiveOtherPppoe + "」已在线，为避免冲突已跳过开机强拨。");
                return 0;
            }

            // 等待有线物理网卡就绪（最多 45 秒）
            string activeAdp = "";
            for (int w = 0; w < 15; w++)
            {
                if (!cfg.RequirePhysicalAdapter || NetworkService.IsPhysicalAdapterReady(cfg, out activeAdp)) break;
                Thread.Sleep(3000);
            }

            if (cfg.RequirePhysicalAdapter && !NetworkService.IsPhysicalAdapterReady(cfg, out activeAdp))
            {
                AppLogger.Warn("开机等待 45 秒后有线网卡仍未就绪，单次模式自动退出。");
                return 0;
            }

            string otherNet;
            if (cfg.SkipWhenOtherPhysicalInternet && NetworkService.HasOtherPhysicalInternet(cfg.ConnectionName, out otherNet))
            {
                AppLogger.Info("检测到其他物理网络（" + otherNet + "）已可上网，跳过拨号并退出。");
                return 0;
            }

            // 第一性原理凭据优先级：DPAPI 独立主凭据 > 当前连接自身的 Windows 托管凭据
            CredentialRecord dpapiCred = null;
            try { dpapiCred = CredentialService.LoadForConnection(cfg.ConnectionName); } catch { }

            string winUser;
            bool winHasPwd;
            bool canUseWin = dpapiCred == null &&
                cfg.UseWindowsSavedCredential &&
                RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd) &&
                winHasPwd && !string.IsNullOrEmpty(winUser);

            if (dpapiCred == null && !canUseWin)
            {
                AppLogger.Error("开机自动拨号跳过：找不到宽带「" + cfg.ConnectionName + "」的可用凭据（可能是原中文宽带已删除或尚未补录密码）。");
                return 1;
            }

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                AppLogger.Info("开机单次拨号第 " + attempt + " 次尝试：" + cfg.ConnectionName + (dpapiCred != null ? "（DPAPI 独立凭据）" : "（系统托管凭据）"));
                var outcome = dpapiCred != null
                    ? RasEngine.Dial(cfg.ConnectionName, dpapiCred.Username, dpapiCred.Password)
                    : RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName);
                if (outcome.ErrorCode == 0)
                {
                    if (!cfg.HasEverConnected) { cfg.HasEverConnected = true; ConfigStore.Save(cfg); }
                    string policyMsg;
                    ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                    AppLogger.Info("开机自动拨号成功（" + policyMsg + "），进程已干净退出（不常驻托盘）。");
                    return 0;
                }
                AppLogger.Error("开机单次拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
                if (outcome.IsMissingCredential || outcome.IsFatal || (outcome.IsAuthError && !cfg.HasEverConnected)) break;
                Thread.Sleep(attempt * 8000);
            }
            return 1;
        }

        public static int RunSyncOnceSilent()
        {
            var cfg = ConfigStore.Load();
            if (string.IsNullOrWhiteSpace(cfg.ConnectionName)) return 1;
            var diag = ProxyRepairService.Diagnose(cfg.ConnectionName);
            if (diag.HasEffectiveSystemProxy && !diag.ProxyPortListening)
            {
                ProxyRepairService.ResetToDirectRescue(cfg.ConnectionName);
                return 0;
            }
            string msg;
            bool cfgChanged;
            bool ok = ProxyRepairService.SyncProxyIntent(cfg, true, out msg, out cfgChanged);
            return ok ? 0 : 1;
        }

        public string BuildMaskedDiagnosticReport(string currentExePath = null)
        {
            var snap = BuildSnapshot(currentExePath, true);
            string maskedUser = string.IsNullOrEmpty(snap.SavedUsername)
                ? "未配置"
                : (snap.SavedUsername.Length <= 4 ? "***" : snap.SavedUsername.Substring(0, 2) + "***" + snap.SavedUsername.Substring(snap.SavedUsername.Length - 2));
            string maskedIp = "无";
            if (!string.IsNullOrEmpty(snap.RasStatus.Ipv4))
            {
                var parts = snap.RasStatus.Ipv4.Split('.');
                maskedIp = parts.Length == 4 ? (parts[0] + "." + parts[1] + ".*.*") : "***";
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("【YeLink 脱敏网络诊断卡】");
            sb.AppendLine("版本: v" + snap.Version + " | 系统: " + Environment.OSVersion.VersionString);
            sb.AppendLine("宽带: " + snap.Config.ConnectionName + " (" + (RasEngine.HasNonAscii(snap.Config.ConnectionName) ? "中文名!" : "英文规范") + ", 存在: " + (snap.CurrentConnectionExists ? "是" : "否!") + ") | 状态: " + snap.RasStatus.StateText + " | IPv4: " + maskedIp + " | IPv6: " + (string.IsNullOrEmpty(snap.RasStatus.Ipv6) ? "无" : "已分配"));
            sb.AppendLine("凭据: " + snap.CredentialMode + " (" + maskedUser + ", 独立: " + (snap.CredentialIndependent ? "是" : "否") + (string.IsNullOrEmpty(snap.CredentialSourceEntry) ? "" : ", 依赖=" + snap.CredentialSourceEntry) + ") | 开机模式: " + snap.Config.BootMode + " | 自启: " + (snap.AutostartInstalled ? (snap.AutostartPathMismatch ? "路径已失效" : "已开") : "未开"));
            sb.AppendLine("出口模式: " + (snap.Config.ProxySyncEnabled ? "跟随系统代理" : "本地宽带直连（默认）") + " | 死代理自愈: " + (snap.Config.AutoRescueDeadProxy ? "开" : "关"));
            string sysPxDesc = snap.ProxyDiag.SystemProxyEnabled
                ? snap.ProxyDiag.SystemProxyServer
                : (!string.IsNullOrEmpty(snap.ProxyDiag.SystemAutoConfigUrl) ? ("PAC " + snap.ProxyDiag.SystemAutoConfigUrl) : "直连");
            sb.AppendLine("系统代理: " + sysPxDesc + " (端口监听: " + (snap.ProxyDiag.ProxyPortListening ? "是" : "否") + ")");
            sb.AppendLine("宽带代理同步: " + (snap.ProxyDiag.IsSynced ? "一致" : "不一致") + " | 详情: " + snap.ProxyDiag.SyncDetail);
            sb.AppendLine("注册表乱码项: " + (snap.ProxyDiag.MojibakeEntries.Count == 0 ? "0" : string.Join(", ", snap.ProxyDiag.MojibakeEntries)));
            if (snap.Logs != null && snap.Logs.Count > 0)
            {
                sb.AppendLine("最近日志: [" + snap.Logs[0].Time + "] " + snap.Logs[0].Message);
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// 返回配置的深拷贝，杜绝调用方在验证失败前意外污染内存里的权威状态。
        /// </summary>
        public YeLinkConfig GetConfig()
        {
            lock (_lock) { return _config.Clone(); }
        }

        public void ReloadConfigFromDisk()
        {
            var fresh = ConfigStore.Load();
            lock (_lock)
            {
                _config = fresh;
                _authFailures = 0;
                _transientFailures = 0;
                _nextDialAllowed = DateTime.MinValue;
            }
            NotifyChanged();
        }

        public void UpdateConfig(YeLinkConfig updated)
        {
            var next = updated.Clone();
            next.Normalize();
            lock (_lock)
            {
                bool connChanged = !string.Equals(_config.ConnectionName, next.ConnectionName, StringComparison.OrdinalIgnoreCase);
                bool reenabledAutoDial = !_config.AutoDialEnabled && next.AutoDialEnabled;
                if (connChanged || reenabledAutoDial)
                {
                    _manualDisconnectPause = false;
                }
                _config = next;
                _authFailures = 0;
                _transientFailures = 0;
                _nextDialAllowed = DateTime.MinValue;
            }
            ConfigStore.Save(next);
            NotifyChanged();
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            SetupPhonebookWatcher();
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "YeLink-Daemon" };
            _worker.Start();
            AppLogger.Info("YeLink 守护引擎已启动（v" + AppMeta.Version + "）。");
        }

        public void Stop()
        {
            _running = false;
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged; } catch { }
            try
            {
                if (_pbkWatcher != null)
                {
                    _pbkWatcher.EnableRaisingEvents = false;
                    _pbkWatcher.Dispose();
                    _pbkWatcher = null;
                }
            }
            catch { }
        }

        private void SetupPhonebookWatcher()
        {
            try
            {
                string dir = Path.GetDirectoryName(RasEngine.UserPhonebookPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                _pbkWatcher = new FileSystemWatcher(dir, "rasphone.pbk")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
                };
                _pbkWatcher.Changed += OnPhonebookChanged;
                _pbkWatcher.Deleted += OnPhonebookChanged;
                _pbkWatcher.Renamed += OnPhonebookChanged;
                _pbkWatcher.EnableRaisingEvents = true;
            }
            catch
            {
            }
        }

        private void OnPhonebookChanged(object sender, FileSystemEventArgs e)
        {
            // 防抖 600ms
            if ((DateTime.Now - _lastPbkEvent).TotalMilliseconds < 600) return;
            _lastPbkEvent = DateTime.Now;

            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(350);
                try
                {
                    var cfg = GetConfig();
                    var entries = RasEngine.ListPhonebookEntries();
                    bool curExists = entries.Any(x => string.Equals(x.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase));
                    if (!curExists && !string.IsNullOrWhiteSpace(cfg.ConnectionName))
                    {
                        AppLogger.Warn("检测到系统电话簿变更：当前目标宽带「" + cfg.ConnectionName + "」已被删除。");
                        RaiseBalloon("宽带连接已被移除", "系统设置中删除了「" + cfg.ConnectionName + "」，请打开 YeLink 重新选择或新建宽带。", true);
                    }
                    else if (!string.IsNullOrWhiteSpace(cfg.CredentialSourceEntry))
                    {
                        bool srcExists = entries.Any(x => string.Equals(x.Name, cfg.CredentialSourceEntry, StringComparison.OrdinalIgnoreCase));
                        var dpapi = CredentialService.LoadForConnection(cfg.ConnectionName);
                        if (!srcExists && dpapi == null)
                        {
                            AppLogger.Warn("检测到凭据来源旧连接「" + cfg.CredentialSourceEntry + "」已被删除，当前连接需补输一次宽带密码。");
                            RaiseBalloon("旧宽带已删除，请补录密码", "原凭据来源「" + cfg.CredentialSourceEntry + "」已被删除，请打开 YeLink 补输一次宽带密码。", true);
                        }
                    }
                    NotifyChanged();
                }
                catch
                {
                }
            });
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                // 第一性原理：尊重用户主动「断开宽带」的意图，休眠唤醒不再悄悄推翻手动断开
                if (_manualDisconnectPause)
                {
                    AppLogger.Info("系统已从休眠唤醒，因当前处于用户手动断开状态，保持断开不自动重拨。");
                    return;
                }
                _nextDialAllowed = DateTime.MinValue;
                _transientFailures = 0;
                _forceCheckNow = true;
                AppLogger.Info("检测到系统从睡眠/休眠唤醒，已立即触发重连检测。");
            }
        }

        private void OnNetworkChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            if (e.IsAvailable && !_manualDisconnectPause)
            {
                _nextDialAllowed = DateTime.MinValue;
                _forceCheckNow = true;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void WorkerLoop()
        {
            int tick = 0;
            while (_running)
            {
                try
                {
                    YeLinkConfig cfg = GetConfig();

                    // 1. Direct-First Protection & Optional Proxy Sync Watchdog (runs every ~3 seconds)
                    if (!string.IsNullOrWhiteSpace(cfg.ConnectionName))
                    {
                        var entries = RasEngine.ListPhonebookEntries();
                        bool exists = entries.Any(e => string.Equals(e.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase));
                        var diag = ProxyRepairService.Diagnose(cfg.ConnectionName, entries);

                        if (diag.HasEffectiveSystemProxy && !diag.ProxyPortListening)
                        {
                            if (cfg.AutoRescueDeadProxy)
                            {
                                _deadProxyStrikes++;
                                // 连续 5 次检测（约 15 秒）仍未监听，给足 Clash/v2rayN 重启、切内核与重载配置窗口
                                if (_deadProxyStrikes >= 5)
                                {
                                    _deadProxyStrikes = 0;
                                    ProxyRepairService.ResetToDirectRescue(cfg.ConnectionName);
                                    RaiseBalloon("YeLink 已自动恢复直连", "检测到失效系统代理端口连续 15 秒未监听，已自动切回直连防断网。", false);
                                    NotifyChanged();
                                }
                            }
                            else if (diag.PppoeProxyEnabled && exists)
                            {
                                string dMsg;
                                if (ProxyRepairService.EnsureDirectForConnection(cfg.ConnectionName, out dMsg))
                                {
                                    NotifyChanged();
                                }
                            }
                        }
                        else
                        {
                            _deadProxyStrikes = 0;
                            if (!cfg.ProxySyncEnabled)
                            {
                                if (diag.PppoeProxyEnabled && exists)
                                {
                                    string dMsg;
                                    if (ProxyRepairService.EnsureDirectForConnection(cfg.ConnectionName, out dMsg))
                                    {
                                        NotifyChanged();
                                    }
                                }
                            }
                            else if (!diag.IsSynced && exists)
                            {
                                string msg;
                                if (ProxyRepairService.SyncSystemProxyToPppoe(cfg.ConnectionName, out msg))
                                {
                                    NotifyChanged();
                                }
                            }
                        }
                    }

                    // 2. Auto-Dial Loop
                    bool wakeNow = _forceCheckNow;
                    if (wakeNow) _forceCheckNow = false;
                    if (cfg.AutoDialEnabled && (wakeNow || (tick > 0 && (tick % Math.Max(1, cfg.CheckIntervalSeconds / 3) == 0))))
                    {
                        RunAutoDialTick(cfg);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("后台守护循环异常：" + ex.Message);
                }

                tick++;
                for (int i = 0; i < 30 && _running; i++)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private void RunAutoDialTick(YeLinkConfig cfg)
        {
            if (_manualDisconnectPause)
            {
                _daemonState = "已手动断开（点立即拨号恢复）";
                return;
            }

            if (string.IsNullOrWhiteSpace(cfg.ConnectionName))
            {
                _daemonState = "未选择宽带连接";
                return;
            }

            if (!Monitor.TryEnter(_dialLock))
            {
                return;
            }

            try
            {
                var entries = RasEngine.ListPhonebookEntries();
                if (!entries.Any(e => string.Equals(e.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase)))
                {
                    _daemonState = "目标宽带不存在（请重新选择或新建）";
                    return;
                }

                var status = RasEngine.GetStatus(cfg.ConnectionName, entries);
                if (status.Connected)
                {
                    if (_authFailures > 0 || _transientFailures > 0)
                    {
                        _authFailures = 0;
                        _transientFailures = 0;
                    }
                    _daemonState = "在线守护中";
                    return;
                }

                // 第一性原理：旧中文/其他宽带正占用拨号线路时，礼让不强抢，避免触发 633/691 或踢断当前网络
                if (!string.IsNullOrEmpty(status.ActiveOtherPppoe))
                {
                    _daemonState = "旧宽带「" + status.ActiveOtherPppoe + "」在线（待手动切换）";
                    return;
                }

                if (DateTime.Now < _nextDialAllowed)
                {
                    int left = (int)Math.Ceiling((_nextDialAllowed - DateTime.Now).TotalSeconds);
                    _daemonState = "退避等待中（" + left + "s 后重拨）";
                    return;
                }

                int authLimit = cfg.HasEverConnected ? Math.Max(cfg.MaxAuthFailures, 5) : cfg.MaxAuthFailures;
                if (_authFailures >= authLimit)
                {
                    _daemonState = "已暂停（连续 691 认证失败）";
                    return;
                }

                var adapters = NetworkService.GetAdapters();
                string adapterName;
                if (cfg.RequirePhysicalAdapter && !NetworkService.IsPhysicalAdapterReady(cfg, out adapterName, adapters))
                {
                    _daemonState = "等待有线网卡就绪";
                    return;
                }

                string otherNet;
                if (cfg.SkipWhenOtherPhysicalInternet && NetworkService.HasOtherPhysicalInternet(cfg.ConnectionName, out otherNet, adapters))
                {
                    _daemonState = "已跳过（" + otherNet + " 可上网）";
                    return;
                }

                // 凭据解析：DPAPI 独立主凭据优先，系统独立凭据兜底
                CredentialRecord dpapiCred = null;
                try { dpapiCred = CredentialService.LoadForConnection(cfg.ConnectionName); } catch { }

                string winUser;
                bool winHasPwd;
                bool canUseWinSaved = dpapiCred == null &&
                    cfg.UseWindowsSavedCredential &&
                    RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd, entries) &&
                    winHasPwd && !string.IsNullOrEmpty(winUser);

                if (dpapiCred == null && !canUseWinSaved)
                {
                    _daemonState = !string.IsNullOrWhiteSpace(cfg.CredentialSourceEntry)
                        ? "凭据已失效（请补输宽带密码）"
                        : "未保存宽带账号密码";
                    return;
                }

                _daemonState = "正在拨号…";
                NotifyChanged();
                AppLogger.Info("检测到宽带断开，开始自动拨号：" + cfg.ConnectionName + (dpapiCred != null ? "（DPAPI 独立凭据）" : "（系统托管凭据）"));

                var outcome = dpapiCred != null
                    ? RasEngine.Dial(cfg.ConnectionName, dpapiCred.Username, dpapiCred.Password)
                    : RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName);

                if (outcome.ErrorCode == 0)
                {
                    _authFailures = 0;
                    _transientFailures = 0;
                    if (!cfg.HasEverConnected)
                    {
                        var latestCfg = GetConfig();
                        latestCfg.HasEverConnected = true;
                        UpdateConfig(latestCfg);
                    }
                    _daemonState = "在线守护中";
                    AppLogger.Info("自动拨号成功：" + cfg.ConnectionName);
                    string policyMsg;
                    ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                    NotifyChanged();
                    return;
                }

                AppLogger.Error("自动拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
                if (outcome.IsMissingCredential)
                {
                    _daemonState = "找不到已保存凭据（请补录密码）";
                    _nextDialAllowed = DateTime.Now.AddMinutes(5);
                    RaiseBalloon("宽带凭据已丢失", "找不到「" + cfg.ConnectionName + "」的密码（可能因旧中文连接被删除），请打开 YeLink 重新保存密码。", true);
                }
                else if (outcome.IsAuthError)
                {
                    _authFailures++;
                    int limit = cfg.HasEverConnected ? Math.Max(cfg.MaxAuthFailures, 5) : cfg.MaxAuthFailures;
                    if (_authFailures >= limit)
                    {
                        _daemonState = "已暂停（连续 691 认证失败，防锁号）";
                        AppLogger.Error("连续 " + _authFailures + " 次 691 认证失败，已停止自动重拨。");
                        RaiseBalloon("宽带认证多次失败", "连续 691 认证失败，已暂停自动重拨以防锁号，请核对宽带密码。", true);
                        NotifyChanged();
                        return;
                    }
                    int wait = cfg.HasEverConnected
                        ? Math.Min(20 * _authFailures, 90)
                        : ComputeBackoff(_authFailures, cfg.RetryBaseSeconds, cfg.RetryMaxSeconds);
                    _nextDialAllowed = DateTime.Now.AddSeconds(wait);
                    _daemonState = cfg.HasEverConnected
                        ? "校园网会话冷却中（691），" + wait + "s 后重试"
                        : "认证失败，等待 " + wait + "s 后重试";
                }
                else if (outcome.IsFatal)
                {
                    _daemonState = "已停止（配置错误 " + outcome.ErrorCode + "）";
                    _nextDialAllowed = DateTime.Now.AddMinutes(5);
                }
                else
                {
                    _transientFailures++;
                    int wait = ComputeBackoff(_transientFailures, cfg.RetryBaseSeconds, cfg.RetryMaxSeconds);
                    _nextDialAllowed = DateTime.Now.AddSeconds(wait);
                    _daemonState = "线路波动，" + wait + "s 后重拨";
                }
                NotifyChanged();
            }
            finally
            {
                Monitor.Exit(_dialLock);
            }
        }

        private static int ComputeBackoff(int attempt, int baseSec, int maxSec)
        {
            int exp = Math.Min(Math.Max(attempt - 1, 0), 8);
            double delay = baseSec * Math.Pow(2, exp);
            return (int)Math.Min(delay, maxSec);
        }

        /// <summary>
        /// 仅读取系统凭据，绝不悄悄篡改当前选中的拨号连接（cfg.ConnectionName）。
        /// </summary>
        public string ImportWindowsSavedCredential(string sourceConnectionName, out string needPasswordUser)
        {
            needPasswordUser = "";
            YeLinkConfig cfg = GetConfig();
            string srcConn = string.IsNullOrWhiteSpace(sourceConnectionName) ? cfg.ConnectionName : sourceConnectionName.Trim();
            if (string.IsNullOrWhiteSpace(srcConn))
                throw new InvalidOperationException("请先选择一个宽带连接名称。");

            var entries = RasEngine.ListPhonebookEntries();
            string winUser;
            bool winHasPwd;
            if (!RasEngine.ProbeWindowsSavedCredential(srcConn, out winUser, out winHasPwd, entries) || string.IsNullOrEmpty(winUser))
            {
                throw new InvalidOperationException("在系统宽带「" + srcConn + "」中未读到已保存的账号。请先在 Windows 拨号中勾选“记住此密码”连过一次，或点「修改」手动输入账号密码。");
            }

            // 如果读取来源与当前拨号连接不同，只带入账号，绝不偷偷把拨号连接切回旧连接
            if (!string.Equals(srcConn, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
            {
                needPasswordUser = winUser;
                string crossMsg = "已从「" + srcConn + "」读出账号（" + winUser + "），当前拨号目标仍保持「" + cfg.ConnectionName + "」。请补输一次密码以独立保存。";
                AppLogger.Info(crossMsg);
                return crossMsg;
            }

            if (winHasPwd)
            {
                string sharedPeer = RasEngine.FindSharedDialUidPeer(cfg.ConnectionName, entries);
                cfg.UseWindowsSavedCredential = true;
                cfg.CredentialSourceEntry = sharedPeer;
                UpdateConfig(cfg);
                if (!string.IsNullOrEmpty(sharedPeer))
                {
                    string warnMsg = "已读取「" + srcConn + "」账号（" + winUser + "），但检测到与旧连接「" + sharedPeer + "」共用系统凭据，删除旧连接会导致密码丢失，建议点「修改」补输一次密码彻底独立。";
                    AppLogger.Warn(warnMsg);
                    return warnMsg;
                }
                string okMsg = "已从系统宽带「" + srcConn + "」绑定独立账号（" + winUser + "）与系统加密密码。";
                AppLogger.Info(okMsg);
                return okMsg;
            }
            else
            {
                cfg.UseWindowsSavedCredential = false;
                UpdateConfig(cfg);
                needPasswordUser = winUser;
                string partial = "已读出账号（" + winUser + "），但系统宽带未记住密码；请在下方补填一次密码后保存。";
                AppLogger.Warn(partial);
                return partial;
            }
        }

        public bool HasEffectiveCredential(YeLinkConfig cfg, List<PhonebookEntryInfo> preloaded = null)
        {
            if (cfg == null) return false;
            try
            {
                if (CredentialService.LoadForConnection(cfg.ConnectionName) != null) return true;
            }
            catch { }

            string winUser;
            bool winHasPwd;
            if (cfg.UseWindowsSavedCredential &&
                RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd, preloaded) &&
                winHasPwd && !string.IsNullOrEmpty(winUser))
            {
                return true;
            }
            return false;
        }

        public string DisconnectManual()
        {
            YeLinkConfig cfg = GetConfig();
            _manualDisconnectPause = true;
            _daemonState = "已手动断开（点立即拨号恢复）";
            bool ok = RasEngine.HangUp(cfg.ConnectionName);
            AppLogger.Info("用户手动断开宽带连接「" + cfg.ConnectionName + "」，已暂停自动重连。");
            NotifyChanged();
            return ok ? "已断开宽带连接（已暂停自动重连，点「立即拨号」即可恢复）。" : "断开请求已发出，请稍后刷新查看。";
        }

        public string DialNowManual()
        {
            if (!Monitor.TryEnter(_dialLock, 300))
            {
                throw new InvalidOperationException("当前正在执行拨号操作，请稍候片刻再试。");
            }
            try
            {
                YeLinkConfig cfg = GetConfig();
                _manualDisconnectPause = false;
                var entries = RasEngine.ListPhonebookEntries();
                var status = RasEngine.GetStatus(cfg.ConnectionName, entries);
                if (status.Connected) return "当前已连接，无需重复拨号。";

                CredentialRecord dpapiCred = null;
                try { dpapiCred = CredentialService.LoadForConnection(cfg.ConnectionName); } catch { }

                string winUser;
                bool winHasPwd;
                bool canUseWinSaved = dpapiCred == null &&
                    cfg.UseWindowsSavedCredential &&
                    RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd, entries) &&
                    winHasPwd && !string.IsNullOrEmpty(winUser);

                if (dpapiCred == null && !canUseWinSaved)
                    throw new InvalidOperationException("找不到宽带「" + cfg.ConnectionName + "」的可用凭据，请先在「设置」中点「修改」保存一次账号密码，或点「一键读取」。");

                _authFailures = 0;
                _transientFailures = 0;
                _nextDialAllowed = DateTime.MinValue;
                AppLogger.Info("用户手动发起拨号：" + cfg.ConnectionName + (dpapiCred != null ? "（DPAPI 独立凭据）" : "（系统托管凭据）"));

                var outcome = dpapiCred != null
                    ? RasEngine.Dial(cfg.ConnectionName, dpapiCred.Username, dpapiCred.Password)
                    : RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName);

                if (outcome.ErrorCode == 0)
                {
                    if (!cfg.HasEverConnected)
                    {
                        cfg.HasEverConnected = true;
                        UpdateConfig(cfg);
                    }
                    string policyMsg;
                    ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                    _daemonState = "在线守护中";
                    NotifyChanged();
                    return "拨号成功，" + policyMsg;
                }
                if (outcome.IsMissingCredential)
                {
                    throw new InvalidOperationException(outcome.Message);
                }
                throw new InvalidOperationException("拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
            }
            finally
            {
                Monitor.Exit(_dialLock);
            }
        }

        public string SwitchFromOldPppoeAndDial()
        {
            YeLinkConfig cfg = GetConfig();
            var status = RasEngine.GetStatus(cfg.ConnectionName);
            if (!string.IsNullOrEmpty(status.ActiveOtherPppoe))
            {
                AppLogger.Info("正在断开旧宽带连接「" + status.ActiveOtherPppoe + "」以切换到「" + cfg.ConnectionName + "」。");
                RasEngine.HangUp(status.ActiveOtherPppoe);
                Thread.Sleep(1500);
            }
            return DialNowManual();
        }

        public string SafeDeleteConnection(string targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName))
                throw new InvalidOperationException("未指定要删除的宽带名称。");
            string clean = targetName.Trim();
            YeLinkConfig cfg = GetConfig();
            if (string.Equals(clean, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不能删除当前正在使用的宽带「" + clean + "」，请先切换到其他宽带。");

            var entries = RasEngine.ListPhonebookEntries();
            if (!entries.Any(e => string.Equals(e.Name, clean, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("电话簿中已不存在连接「" + clean + "」。");

            // 第一性原理安全门禁：如果当前宽带仍依赖该连接的凭据且没有 DPAPI 独立副本，严禁删除！
            CredentialRecord curDpapi = null;
            try { curDpapi = CredentialService.LoadForConnection(cfg.ConnectionName); } catch { }
            string sharedPeer = RasEngine.FindSharedDialUidPeer(cfg.ConnectionName, entries);
            bool isCredSource = curDpapi == null && (
                string.Equals(cfg.CredentialSourceEntry, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sharedPeer, clean, StringComparison.OrdinalIgnoreCase));
            if (isCredSource)
            {
                throw new InvalidOperationException("当前宽带「" + cfg.ConnectionName + "」的密码仍依赖「" + clean + "」，请先在「设置」中补输一次宽带密码完成独立，再安全删除旧连接。");
            }

            string bakDir = ProxyRepairService.CreateBackupFolder();
            ProxyRepairService.BackupConnectionsRegistry(bakDir);
            RasEngine.DeleteEntry(clean, bakDir);
            CredentialService.DeleteForConnection(clean);

            if (string.Equals(cfg.CredentialSourceEntry, clean, StringComparison.OrdinalIgnoreCase))
            {
                cfg.CredentialSourceEntry = "";
                UpdateConfig(cfg);
            }
            NotifyChanged();
            return "已备份并安全删除旧宽带「" + clean + "」。";
        }

        public AppSnapshot BuildSnapshot(string currentExePath = null, bool forceRefreshAutostart = false)
        {
            YeLinkConfig cfg = GetConfig();
            var pbkEntries = RasEngine.ListPhonebookEntries();
            var adapters = NetworkService.GetAdapters();

            bool curExists = pbkEntries.Any(e => string.Equals(e.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase));

            CredentialRecord dpapiCred = null;
            try { dpapiCred = CredentialService.LoadForConnection(cfg.ConnectionName); } catch { }

            string winUser;
            bool winHasPwd;
            bool winHasCred = RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd, pbkEntries)
                && winHasPwd && !string.IsNullOrEmpty(winUser);

            // 自动探测旧版遗留的共享 DialParamsUID
            string sharedPeer = RasEngine.FindSharedDialUidPeer(cfg.ConnectionName, pbkEntries);
            string effectiveSourceEntry = !string.IsNullOrEmpty(sharedPeer) ? sharedPeer : (cfg.CredentialSourceEntry ?? "");

            // 优先级：DPAPI 独立主凭据 > 系统托管凭据
            string credMode;
            if (dpapiCred != null && !string.IsNullOrEmpty(dpapiCred.Username) && !string.IsNullOrEmpty(dpapiCred.Password))
            {
                credMode = "dpapi";
            }
            else if (cfg.UseWindowsSavedCredential && winHasCred)
            {
                credMode = "windows";
            }
            else
            {
                credMode = "none";
            }

            bool effectiveHasCred = credMode != "none";
            bool credIndependent = (credMode == "dpapi") || (credMode == "windows" && string.IsNullOrEmpty(sharedPeer) && string.IsNullOrEmpty(cfg.CredentialSourceEntry));
            if (credMode == "dpapi") effectiveSourceEntry = "";

            bool sourceMissing = false;
            if (!credIndependent && !string.IsNullOrEmpty(effectiveSourceEntry))
            {
                bool srcStillExists = pbkEntries.Any(e => string.Equals(e.Name, effectiveSourceEntry, StringComparison.OrdinalIgnoreCase));
                if (!srcStillExists && credMode == "none") sourceMissing = true;
            }
            else if (cfg.UseWindowsSavedCredential && !winHasCred && dpapiCred == null && curExists)
            {
                sourceMissing = true;
            }

            string displayUser = credMode == "dpapi"
                ? dpapiCred.Username
                : (credMode == "windows" ? winUser : winUser);

            // 为每个 PPPoE 条目计算清晰的防误删角色标签
            foreach (var entry in pbkEntries)
            {
                if (!entry.IsPppoe)
                {
                    entry.RoleTag = "normal";
                    entry.CanSafeDelete = false;
                    continue;
                }
                string eu;
                bool ep;
                if (RasEngine.ProbeWindowsSavedCredential(entry.Name, out eu, out ep, pbkEntries))
                {
                    entry.SavedUsername = eu ?? "";
                    entry.HasSavedCredential = ep && !string.IsNullOrEmpty(eu);
                }

                if (string.Equals(entry.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                {
                    entry.RoleTag = "current";
                    entry.CanSafeDelete = false;
                }
                else if (!credIndependent && string.Equals(entry.Name, effectiveSourceEntry, StringComparison.OrdinalIgnoreCase))
                {
                    entry.RoleTag = "cred-source";
                    entry.CanSafeDelete = false;
                }
                else if (entry.HasNonAscii && curExists && !RasEngine.HasNonAscii(cfg.ConnectionName) && credIndependent)
                {
                    entry.RoleTag = "safe-delete";
                    entry.CanSafeDelete = true;
                }
                else
                {
                    entry.RoleTag = "normal";
                    entry.CanSafeDelete = true;
                }
            }

            var ras = RasEngine.GetStatus(cfg.ConnectionName, pbkEntries);
            var chineseEntries = pbkEntries.Where(e => e.IsPppoe && e.HasNonAscii).Select(e => e.Name).ToList();
            var proxyDiag = ProxyRepairService.Diagnose(cfg.ConnectionName, pbkEntries);
            var autoSt = AutostartService.GetStatusCached(currentExePath, forceRefreshAutostart);

            return new AppSnapshot
            {
                Version = AppMeta.Version,
                Config = cfg,
                HasCredential = effectiveHasCred,
                SavedUsername = displayUser ?? "",
                WindowsHasSavedCred = winHasCred,
                WindowsSavedUsername = winUser ?? "",
                CredentialMode = credMode,
                CredentialIndependent = credIndependent,
                CredentialSourceEntry = effectiveSourceEntry,
                CredentialSourceMissing = sourceMissing,
                CurrentConnectionExists = curExists,
                RasStatus = ras,
                PhonebookEntries = pbkEntries,
                ChineseEntries = chineseEntries,
                Adapters = adapters,
                ProxyDiag = proxyDiag,
                AutostartInstalled = autoSt.Installed,
                AutostartDetail = autoSt.Detail,
                AutostartPathMismatch = autoSt.PathMismatch,
                AutostartCommandPath = autoSt.CommandPath ?? "",
                ConflictingDialer = autoSt.ConflictingDialer ?? "",
                DaemonState = _daemonState,
                AuthFailures = _authFailures,
                Logs = AppLogger.GetRecent(80)
            };
        }

        private void RaiseBalloon(string title, string message, bool isError)
        {
            var handler = NotifyBalloon;
            if (handler != null)
            {
                try { handler(title, message, isError); } catch { }
            }
        }

        private void NotifyChanged()
        {
            var handler = StateChanged;
            if (handler != null)
            {
                try { handler(); } catch { }
            }
        }
    }
}
