using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using Microsoft.Win32;

namespace YeLink
{
    public class DaemonCoordinator : IDisposable
    {
        private readonly object _lock = new object();
        private YeLinkConfig _config;
        private Thread _worker;
        private volatile bool _running;
        private volatile bool _forceCheckNow;
        private volatile bool _manualDisconnectPause;
        private DateTime _nextDialAllowed = DateTime.MinValue;
        private int _authFailures;
        private int _transientFailures;
        private int _deadProxyStrikes;
        private string _daemonState = "待机中";

        public event Action StateChanged;

        public DaemonCoordinator()
        {
            _config = ConfigStore.Load();
            AutoDetectFirstRunDefaults();
        }

        private void AutoDetectFirstRunDefaults()
        {
            bool changed = false;
            var entries = RasEngine.ListPhonebookEntries();
            // 严格只从 PPPoE 宽带条目中选择，绝不回退选中 Windows VPN 条目
            var pppoeOnly = entries.Where(e => e.IsPppoe).ToList();
            bool currentIsValidPppoe = pppoeOnly.Any(e =>
                string.Equals(e.Name, _config.ConnectionName, StringComparison.OrdinalIgnoreCase));
            if (pppoeOnly.Count > 0 && !currentIsValidPppoe)
            {
                var asciiFirst = pppoeOnly.FirstOrDefault(e => !e.HasNonAscii);
                _config.ConnectionName = (asciiFirst ?? pppoeOnly[0]).Name;
                changed = true;
            }
            // 不再写死 PhysicalAdapterName，保持默认“自动选择在线有线网卡”，兼容 USB-C 拓展坞与换口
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

            if (RasEngine.GetStatus(cfg.ConnectionName).Connected)
            {
                string policyMsg;
                ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                AppLogger.Info("宽带「" + cfg.ConnectionName + "」已在线（" + policyMsg + "），单次模式退出。");
                return 0;
            }

            // Wait up to 45s for physical wired adapter to come Up after login
            string activeAdp = "";
            for (int w = 0; w < 15; w++)
            {
                if (!cfg.RequirePhysicalAdapter || NetworkService.IsPhysicalAdapterReady(cfg, out activeAdp)) break;
                Thread.Sleep(3000);
            }

            if (cfg.RequirePhysicalAdapter && !NetworkService.IsPhysicalAdapterReady(cfg, out activeAdp))
            {
                AppLogger.Warn("开机等待 45 秒后物理网卡仍未就绪，单次模式自动退出。");
                return 0;
            }

            string otherNet;
            if (cfg.SkipWhenOtherPhysicalInternet && NetworkService.HasOtherPhysicalInternet(cfg.ConnectionName, out otherNet))
            {
                AppLogger.Info("检测到其他物理网络（" + otherNet + "）已可上网，跳过拨号并退出。");
                return 0;
            }

            string winUser;
            bool winHasPwd;
            bool useWin = cfg.UseWindowsSavedCredential &&
                RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd) &&
                winHasPwd && !string.IsNullOrEmpty(winUser);
            CredentialRecord cred = null;
            try { cred = CredentialService.Load(); } catch { }

            if (!useWin && cred == null)
            {
                AppLogger.Warn("未配置宽带凭据，单次模式退出。");
                return 0;
            }

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                AppLogger.Info("开机单次拨号第 " + attempt + " 次尝试：" + cfg.ConnectionName);
                var outcome = useWin
                    ? RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName)
                    : RasEngine.Dial(cfg.ConnectionName, cred.Username, cred.Password);
                if (outcome.ErrorCode == 0)
                {
                    if (!cfg.HasEverConnected) { cfg.HasEverConnected = true; ConfigStore.Save(cfg); }
                    string policyMsg;
                    ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                    AppLogger.Info("开机自动拨号成功（" + policyMsg + "），进程已干净退出（不常驻托盘）。");
                    return 0;
                }
                AppLogger.Error("开机单次拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
                if (outcome.IsFatal || (outcome.IsAuthError && !cfg.HasEverConnected)) break;
                Thread.Sleep(attempt * 8000);
            }
            return 1;
        }

        public static int RunSyncOnceSilent()
        {
            var cfg = ConfigStore.Load();
            if (string.IsNullOrWhiteSpace(cfg.ConnectionName)) return 1;
            var diag = ProxyRepairService.Diagnose(cfg.ConnectionName);
            if (diag.SystemProxyEnabled && !diag.ProxyPortListening)
            {
                ProxyRepairService.ResetToDirectRescue(cfg.ConnectionName);
                return 0;
            }
            string msg;
            bool ok = ProxyRepairService.SyncSystemProxyToPppoe(cfg.ConnectionName, out msg);
            return ok ? 0 : 1;
        }

        public string BuildMaskedDiagnosticReport()
        {
            var snap = BuildSnapshot();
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
            sb.AppendLine("宽带: " + snap.Config.ConnectionName + " (" + (RasEngine.HasNonAscii(snap.Config.ConnectionName) ? "中文名!" : "英文规范") + ") | 状态: " + snap.RasStatus.StateText + " | IPv4: " + maskedIp + " | IPv6: " + (string.IsNullOrEmpty(snap.RasStatus.Ipv6) ? "无" : "已分配"));
            sb.AppendLine("凭据: " + snap.CredentialMode + " (" + maskedUser + ") | 开机模式: " + snap.Config.BootMode + " | 自启: " + (snap.AutostartInstalled ? "已开" : "未开"));
            sb.AppendLine("出口模式: " + (snap.Config.ProxySyncEnabled ? "跟随系统代理" : "本地宽带直连（默认）") + " | 死代理自愈: " + (snap.Config.AutoRescueDeadProxy ? "开" : "关"));
            sb.AppendLine("系统代理: " + (snap.ProxyDiag.SystemProxyEnabled ? snap.ProxyDiag.SystemProxyServer : "直连") + " (端口监听: " + (snap.ProxyDiag.ProxyPortListening ? "是" : "否") + ")");
            sb.AppendLine("宽带代理同步: " + (snap.ProxyDiag.IsSynced ? "一致" : "不一致") + " | 详情: " + snap.ProxyDiag.SyncDetail);
            sb.AppendLine("注册表乱码项: " + (snap.ProxyDiag.MojibakeEntries.Count == 0 ? "0" : string.Join(", ", snap.ProxyDiag.MojibakeEntries)));
            if (snap.Logs != null && snap.Logs.Count > 0)
            {
                sb.AppendLine("最近日志: [" + snap.Logs[0].Time + "] " + snap.Logs[0].Message);
            }
            return sb.ToString().TrimEnd();
        }

        public YeLinkConfig GetConfig()
        {
            lock (_lock) { return _config; }
        }

        public void UpdateConfig(YeLinkConfig updated)
        {
            updated.Normalize();
            lock (_lock)
            {
                _config = updated;
                _authFailures = 0;
                _transientFailures = 0;
                _nextDialAllowed = DateTime.MinValue;
            }
            ConfigStore.Save(updated);
            NotifyChanged();
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "YeLink-Daemon" };
            _worker.Start();
            AppLogger.Info("YeLink 守护引擎已启动（v" + AppMeta.Version + "）。");
        }

        public void Stop()
        {
            _running = false;
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged; } catch { }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                _manualDisconnectPause = false;
                _nextDialAllowed = DateTime.MinValue;
                _transientFailures = 0;
                _forceCheckNow = true;
                AppLogger.Info("检测到系统从睡眠/休眠唤醒，已立即触发重连检测。");
            }
        }

        private void OnNetworkChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            if (e.IsAvailable)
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
                        var diag = ProxyRepairService.Diagnose(cfg.ConnectionName);

                        if (diag.SystemProxyEnabled && !diag.ProxyPortListening)
                        {
                            if (cfg.AutoRescueDeadProxy)
                            {
                                _deadProxyStrikes++;
                                // 连续两次检测（约 6 秒）仍未监听，避免代理重启瞬间误判
                                if (_deadProxyStrikes >= 2)
                                {
                                    _deadProxyStrikes = 0;
                                    ProxyRepairService.ResetToDirectRescue(cfg.ConnectionName);
                                    NotifyChanged();
                                }
                            }
                            else if (diag.PppoeProxyEnabled && RasEngine.ResolvePhonebookPath(cfg.ConnectionName) != null)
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
                                // 本地宽带直连模式（默认）：如果宽带本身残留着代理设置，自动清回直连
                                if (diag.PppoeProxyEnabled && RasEngine.ResolvePhonebookPath(cfg.ConnectionName) != null)
                                {
                                    string dMsg;
                                    if (ProxyRepairService.EnsureDirectForConnection(cfg.ConnectionName, out dMsg))
                                    {
                                        NotifyChanged();
                                    }
                                }
                            }
                            else if (!diag.IsSynced && RasEngine.ResolvePhonebookPath(cfg.ConnectionName) != null)
                            {
                                string msg;
                                if (ProxyRepairService.SyncSystemProxyToPppoe(cfg.ConnectionName, out msg))
                                {
                                    NotifyChanged();
                                }
                            }
                        }
                    }

                    // 2. Auto-Dial Loop (runs every CheckIntervalSeconds, or immediately on wake/cable plug)
                    bool wakeNow = _forceCheckNow;
                    if (wakeNow) _forceCheckNow = false;
                    if (cfg.AutoDialEnabled && (wakeNow || (tick % Math.Max(1, cfg.CheckIntervalSeconds / 3) == 0)))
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

            var status = RasEngine.GetStatus(cfg.ConnectionName);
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

            string adapterName;
            if (cfg.RequirePhysicalAdapter && !NetworkService.IsPhysicalAdapterReady(cfg, out adapterName))
            {
                _daemonState = "等待物理网卡就绪";
                return;
            }

            string otherNet;
            if (cfg.SkipWhenOtherPhysicalInternet && NetworkService.HasOtherPhysicalInternet(cfg.ConnectionName, out otherNet))
            {
                _daemonState = "已跳过（" + otherNet + " 可上网）";
                return;
            }

            CredentialRecord cred = null;
            try { cred = CredentialService.Load(); } catch { }

            string winUser;
            bool winHasPwd;
            bool canUseWinSaved = cfg.UseWindowsSavedCredential &&
                RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd) &&
                winHasPwd && !string.IsNullOrEmpty(winUser);

            if (!canUseWinSaved && cred == null)
            {
                _daemonState = "未保存宽带账号密码";
                return;
            }

            _daemonState = "正在拨号…";
            NotifyChanged();
            AppLogger.Info("检测到宽带断开，开始自动拨号：" + cfg.ConnectionName + (canUseWinSaved ? "（使用系统托管凭据）" : ""));

            var outcome = canUseWinSaved
                ? RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName)
                : RasEngine.Dial(cfg.ConnectionName, cred.Username, cred.Password);
            if (outcome.ErrorCode == 0)
            {
                _authFailures = 0;
                _transientFailures = 0;
                if (!cfg.HasEverConnected)
                {
                    cfg.HasEverConnected = true;
                    ConfigStore.Save(cfg);
                }
                _daemonState = "在线守护中";
                AppLogger.Info("自动拨号成功：" + cfg.ConnectionName);
                string policyMsg;
                ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                NotifyChanged();
                return;
            }

            AppLogger.Error("自动拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
            if (outcome.IsAuthError)
            {
                _authFailures++;
                int limit = cfg.HasEverConnected ? Math.Max(cfg.MaxAuthFailures, 5) : cfg.MaxAuthFailures;
                if (_authFailures >= limit)
                {
                    _daemonState = "已暂停（连续 691 认证失败，防锁号）";
                    AppLogger.Error("连续 " + _authFailures + " 次 691 认证失败，已停止自动重拨。");
                    NotifyChanged();
                    return;
                }
                // 高校 BRAS 踢线冷却期防误判：如果历史曾经成功连接过，691 退避拉长到 20s/40s/60s，等待校园网会话释放。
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

        private static int ComputeBackoff(int attempt, int baseSec, int maxSec)
        {
            int exp = Math.Min(Math.Max(attempt - 1, 0), 8);
            double delay = baseSec * Math.Pow(2, exp);
            return (int)Math.Min(delay, maxSec);
        }

        public string ImportWindowsSavedCredential(string targetConnectionName)
        {
            YeLinkConfig cfg = GetConfig();
            string conn = string.IsNullOrWhiteSpace(targetConnectionName) ? cfg.ConnectionName : targetConnectionName.Trim();
            if (string.IsNullOrWhiteSpace(conn))
                throw new InvalidOperationException("请先选择一个宽带连接名称。");

            string winUser;
            bool winHasPwd;
            if (!RasEngine.ProbeWindowsSavedCredential(conn, out winUser, out winHasPwd) || string.IsNullOrEmpty(winUser))
            {
                throw new InvalidOperationException("在系统宽带「" + conn + "」中未读到已保存的账号。请先在 Windows 拨号设置中勾选“记住此密码”连接一次，或直接在此手动输入账号密码。");
            }

            cfg.ConnectionName = conn;
            if (winHasPwd)
            {
                cfg.UseWindowsSavedCredential = true;
                UpdateConfig(cfg);
                string okMsg = "已从系统宽带「" + conn + "」读取账号（" + winUser + "）并绑定系统托管加密密码，无需重输密码即可直接自动拨号。";
                AppLogger.Info(okMsg);
                return okMsg;
            }
            else
            {
                cfg.UseWindowsSavedCredential = false;
                UpdateConfig(cfg);
                string partial = "已读出账号（" + winUser + "），但系统宽带中未勾选记住密码；请在下方补填一次密码后点击保存。";
                AppLogger.Warn(partial);
                return partial;
            }
        }

        public bool HasEffectiveCredential(YeLinkConfig cfg)
        {
            if (cfg == null) return false;
            string winUser;
            bool winHasPwd;
            if (cfg.UseWindowsSavedCredential &&
                RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd) &&
                winHasPwd && !string.IsNullOrEmpty(winUser))
            {
                return true;
            }
            try { return CredentialService.Load() != null; } catch { return false; }
        }

        public string DisconnectManual()
        {
            YeLinkConfig cfg = GetConfig();
            _manualDisconnectPause = true;
            _daemonState = "已手动断开（点立即拨号恢复）";
            bool ok = RasEngine.HangUp(cfg.ConnectionName);
            AppLogger.Info("用户手动断开宽带连接「" + cfg.ConnectionName + "」，已暂停自动重连。");
            NotifyChanged();
            return ok ? "已断开宽带连接（已暂停自动重连，点「立即拨号」即可重连）。" : "断开请求已发出，请稍后刷新查看。";
        }

        public string DialNowManual()
        {
            YeLinkConfig cfg = GetConfig();
            _manualDisconnectPause = false;
            var status = RasEngine.GetStatus(cfg.ConnectionName);
            if (status.Connected) return "当前已连接，无需重复拨号。";

            string winUser;
            bool winHasPwd;
            bool canUseWinSaved = cfg.UseWindowsSavedCredential &&
                RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd) &&
                winHasPwd && !string.IsNullOrEmpty(winUser);

            var cred = CredentialService.Load();
            if (!canUseWinSaved && cred == null) throw new InvalidOperationException("请先点击「一键读取系统凭据」，或手动填写并保存宽带账号密码。");

            _authFailures = 0;
            _transientFailures = 0;
            _nextDialAllowed = DateTime.MinValue;
            AppLogger.Info("用户手动发起拨号：" + cfg.ConnectionName + (canUseWinSaved ? "（使用系统托管凭据）" : ""));

            var outcome = canUseWinSaved
                ? RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName)
                : RasEngine.Dial(cfg.ConnectionName, cred.Username, cred.Password);
            if (outcome.ErrorCode == 0)
            {
                if (!cfg.HasEverConnected) { cfg.HasEverConnected = true; ConfigStore.Save(cfg); }
                string policyMsg;
                ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                _daemonState = "在线守护中";
                NotifyChanged();
                return "拨号成功，" + policyMsg;
            }
            throw new InvalidOperationException("拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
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

        public AppSnapshot BuildSnapshot()
        {
            YeLinkConfig cfg = GetConfig();
            CredentialRecord cred = null;
            try { cred = CredentialService.Load(); } catch { }

            string winUser;
            bool winHasPwd;
            bool winHasCred = RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd) && winHasPwd && !string.IsNullOrEmpty(winUser);

            string credMode = (cfg.UseWindowsSavedCredential && winHasCred)
                ? "windows"
                : (cred != null ? "dpapi" : "none");
            bool effectiveHasCred = credMode != "none";
            string displayUser = credMode == "windows"
                ? winUser
                : (cred != null ? cred.Username : winUser);

            var ras = RasEngine.GetStatus(cfg.ConnectionName);
            var pbkEntries = RasEngine.ListPhonebookEntries();
            var chineseEntries = pbkEntries.Where(e => e.HasNonAscii).Select(e => e.Name).ToList();
            var adapters = NetworkService.GetAdapters();
            var proxyDiag = ProxyRepairService.Diagnose(cfg.ConnectionName);
            string autoDetail;
            bool autoInstalled = AutostartService.IsInstalled(out autoDetail);
            string conflict = AutostartService.DetectConflictingDialer();

            var checks = BuildHealthChecks(cfg, effectiveHasCred, credMode, winHasCred, ras, chineseEntries, adapters, proxyDiag, conflict);

            return new AppSnapshot
            {
                Version = AppMeta.Version,
                Config = cfg,
                HasCredential = effectiveHasCred,
                SavedUsername = displayUser ?? "",
                WindowsHasSavedCred = winHasCred,
                WindowsSavedUsername = winUser ?? "",
                CredentialMode = credMode,
                RasStatus = ras,
                PhonebookEntries = pbkEntries,
                ChineseEntries = chineseEntries,
                Adapters = adapters,
                ProxyDiag = proxyDiag,
                AutostartInstalled = autoInstalled,
                AutostartDetail = autoDetail,
                ConflictingDialer = conflict,
                DaemonState = _daemonState,
                AuthFailures = _authFailures,
                HealthChecks = checks,
                Logs = AppLogger.GetRecent(80)
            };
        }

        private List<HealthCheckItem> BuildHealthChecks(
            YeLinkConfig cfg,
            bool hasCred,
            string credMode,
            bool winHasCred,
            RasStatusInfo ras,
            List<string> chineseEntries,
            List<AdapterInfo> adapters,
            ProxyDiagnosticInfo proxyDiag,
            string conflict)
        {
            var items = new List<HealthCheckItem>();

            // 0. Dead proxy emergency rescue check!
            if (proxyDiag.SystemProxyEnabled && !proxyDiag.ProxyPortListening)
            {
                items.Add(new HealthCheckItem
                {
                    Id = "dead-proxy",
                    Title = "检测到死代理（端口未监听，可能导致断网假象）",
                    Status = "error",
                    Detail = "系统代理仍指向 " + proxyDiag.SystemProxyServer + "，但本机代理软件未运行。若浏览器打不开网页，点右侧按钮一键恢复直连救网。",
                    ActionId = "rescueDeadProxy",
                    ActionLabel = "一键恢复直连救网"
                });
            }

            // 0b. Active old Chinese PPPoE occupying line
            if (!string.IsNullOrEmpty(ras.ActiveOtherPppoe) && !ras.Connected)
            {
                items.Add(new HealthCheckItem
                {
                    Id = "other-pppoe",
                    Title = "旧宽带「" + ras.ActiveOtherPppoe + "」正占用拨号线路",
                    Status = "warn",
                    Detail = "当前目标连接是「" + cfg.ConnectionName + "」，但旧连接尚未断开；点右侧按钮可自动断开旧连接并无缝切换。",
                    ActionId = "switchPppoeNow",
                    ActionLabel = "断开旧连接并切换"
                });
            }

            // 1. PPPoE Connection Name ASCII check
            bool currentIsChinese = RasEngine.HasNonAscii(cfg.ConnectionName);
            if (currentIsChinese)
            {
                items.Add(new HealthCheckItem
                {
                    Id = "ascii-name",
                    Title = "宽带连接名含中文（高发代理失效根因）",
                    Status = "error",
                    Detail = "当前连接「" + cfg.ConnectionName + "」是中文名，绝大多数代理软件写入系统代理时会乱码或漏写。",
                    ActionId = "migrateToEnglish",
                    ActionLabel = "一键迁移为 Broadband"
                });
            }
            else
            {
                items.Add(new HealthCheckItem
                {
                    Id = "ascii-name",
                    Title = "宽带连接名规范（纯英文）",
                    Status = "ok",
                    Detail = "当前使用纯英文连接名「" + cfg.ConnectionName + "」，不存在中文编码错位风险。"
                });
            }

            // 2. Proxy Sync check
            if (!proxyDiag.IsSynced)
            {
                items.Add(new HealthCheckItem
                {
                    Id = "proxy-sync",
                    Title = "宽带代理与系统代理未同步",
                    Status = "warn",
                    Detail = proxyDiag.SyncDetail,
                    ActionId = "syncProxyNow",
                    ActionLabel = "立即同步代理"
                });
            }
            else
            {
                items.Add(new HealthCheckItem
                {
                    Id = "proxy-sync",
                    Title = "宽带与系统代理已同步",
                    Status = "ok",
                    Detail = proxyDiag.SyncDetail
                });
            }

            // 3. Mojibake registry check
            if (proxyDiag.MojibakeEntries.Count > 0)
            {
                items.Add(new HealthCheckItem
                {
                    Id = "mojibake",
                    Title = "发现 " + proxyDiag.MojibakeEntries.Count + " 条代理注册表乱码残留",
                    Status = "warn",
                    Detail = "残留项：" + string.Join("、", proxyDiag.MojibakeEntries) + "。清理前会自动备份注册表。",
                    ActionId = "cleanMojibake",
                    ActionLabel = "备份并一键清理"
                });
            }
            else
            {
                items.Add(new HealthCheckItem
                {
                    Id = "mojibake",
                    Title = "代理注册表干净无乱码",
                    Status = "ok",
                    Detail = "Connections 注册表下未检测到乱码或孤立的中文宽带条目。"
                });
            }

            // 4. Physical adapter & TUN check
            string activeAdapter;
            bool adapterReady = NetworkService.IsPhysicalAdapterReady(cfg, out activeAdapter);
            var virtualUp = adapters.Where(a => a.IsVirtual && a.Status == "Up").Select(a => a.Name).ToList();
            string tunNote = virtualUp.Count > 0 ? "（已自动过滤虚拟网卡 " + string.Join("/", virtualUp) + "）" : "";
            items.Add(new HealthCheckItem
            {
                Id = "adapter",
                Title = adapterReady ? "物理网卡就绪：" + activeAdapter : "未检测到就绪的物理网卡",
                Status = adapterReady ? "ok" : "warn",
                Detail = adapterReady
                    ? "绑定网卡正常在线" + tunNote + "。"
                    : "请检查网线是否插紧，或在「宽带与自动拨号」页重新选择物理网卡。"
            });

            // 5. Credentials check
            if (credMode == "windows")
            {
                items.Add(new HealthCheckItem
                {
                    Id = "credential",
                    Title = "已绑定 Windows 系统宽带托管凭据",
                    Status = "ok",
                    Detail = "直接复用系统原宽带保存的加密凭据拨号，无需在本地额外存储密码。"
                });
            }
            else if (credMode == "dpapi")
            {
                items.Add(new HealthCheckItem
                {
                    Id = "credential",
                    Title = "宽带凭据已加密保存（DPAPI）",
                    Status = "ok",
                    Detail = "采用 Windows DPAPI 本机当前用户加密，不写入配置文件和日志。"
                });
            }
            else if (winHasCred)
            {
                items.Add(new HealthCheckItem
                {
                    Id = "credential",
                    Title = "检测到系统宽带已有保存凭据，可一键导入",
                    Status = "warn",
                    Detail = "系统原宽带「" + cfg.ConnectionName + "」已记住账号密码，点右侧按钮即可直接绑定使用，免重输。",
                    ActionId = "importSystemCredential",
                    ActionLabel = "一键读取系统凭据"
                });
            }
            else
            {
                items.Add(new HealthCheckItem
                {
                    Id = "credential",
                    Title = "尚未保存宽带账号密码",
                    Status = "warn",
                    Detail = "请前往「宽带与自动拨号」页面填写一次账号密码即可启用自动拨号。",
                    ActionId = "gotoDial",
                    ActionLabel = "去填写账号"
                });
            }

            // 6. Conflicting dialer notice
            if (!string.IsNullOrEmpty(conflict))
            {
                items.Add(new HealthCheckItem
                {
                    Id = "conflict",
                    Title = "检测到旧版拨号自启任务",
                    Status = "warn",
                    Detail = conflict
                });
            }

            return items;
        }

        private void NotifyChanged()
        {
            var handler = StateChanged;
            if (handler != null) handler();
        }
    }
}
