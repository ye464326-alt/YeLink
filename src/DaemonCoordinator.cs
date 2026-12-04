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
        private readonly object _dialLock = new object();
        private readonly object _wakeLock = new object();
        private readonly SessionStatsTracker _sessionStats = new SessionStatsTracker();
        private static long _snapshotSeq;
        private Thread _worker;
        private FileSystemWatcher _pbkWatcher;
        private DateTime _lastPbkEvent = DateTime.MinValue;
        private volatile bool _running;
        private bool _forceCheckNow;
        private bool _resumePending;
        private bool _networkRecoveryPending;
        private int _manualDisconnectRequests;
        private volatile bool _manualDisconnectPause;
        private volatile bool _manualAutoDialPause;
        private volatile bool _isDialing;
        private long _nextDialAllowedUtcTicks;
        private DateTime _nextAutoDialCheckUtc;
        private bool _wasInQuietHours;
        private DateTime? _lastAuthFailureUtc;
        private volatile int _authFailures;
        private int _transientFailures;
        private int _deadProxyStrikes;
        private ProxyRepairService.ProxyOptions _observedDeadProxy;
        private volatile string _daemonState = "待机中";
        private volatile string _autoRepairedNotice = "";
        private string _observedConnection;
        private bool? _observedConnected;

        private DateTime NextDialAllowedUtc
        {
            get { return new DateTime(Interlocked.Read(ref _nextDialAllowedUtcTicks), DateTimeKind.Utc); }
            set { Interlocked.Exchange(ref _nextDialAllowedUtcTicks, value.Ticks); }
        }

        public bool IsManualPaused { get { return _manualAutoDialPause || _manualDisconnectPause; } }

        public event Action StateChanged;
        public event Action<string, string, bool> NotifyBalloon;

        public DaemonCoordinator()
        {
            AutoDetectFirstRunDefaults();
        }

        private void AutoDetectFirstRunDefaults()
        {
            if (File.Exists(AppMeta.ConfigPath)) return;
            var entries = RasEngine.ListPhonebookEntries().Where(e => e.IsPppoe).ToList();
            if (entries.Count == 0) return;
            ConfigStore.UpdateIf(cfg =>
            {
                if (File.Exists(AppMeta.ConfigPath) || entries.Any(e =>
                    string.Equals(e.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))) return false;
                cfg.ConnectionName = (entries.FirstOrDefault(e => !e.HasNonAscii) ?? entries[0]).Name;
                return true;
            });
        }

        internal static void RecordConnected(string connectionName)
        {
            ConfigStore.UpdateIf(cfg =>
            {
                if (cfg.HasEverConnected || !string.Equals(cfg.ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase))
                    return false;
                cfg.HasEverConnected = true;
                return true;
            });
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

            var stats = new SessionStatsTracker();
            int exitCode = 0;
            bool entered = FileSafe.TryRunWithNamedMutex(AppMeta.DialMutex, 0, delegate
            {
                var status = RasEngine.GetStatus(cfg.ConnectionName);
                if (status.QueryFailed)
                {
                    AppLogger.Error("开机单次拨号中止：RAS 状态枚举失败（错误 " + status.QueryErrorCode + "），禁止把查询失败当成未连接。");
                    exitCode = 1;
                    return;
                }
                if (status.Connected)
                {
                    stats.RecordConnected(false, DateTime.UtcNow);
                    string policyMsg;
                    policyMsg = ApplyCurrentDialPolicy(cfg.ConnectionName);
                    AppLogger.Info("宽带「" + cfg.ConnectionName + "」已在线（" + policyMsg + "），单次模式退出。");
                    exitCode = 0;
                    return;
                }

                stats.RecordDisconnected(SessionStatsTracker.LineDrop, DateTime.UtcNow);
                string quietSummary = DialSchedulePolicy.FormatSummary(cfg, DateTime.Now);
                if (quietSummary.Length > 0)
                {
                    AppLogger.Info(quietSummary + "，已跳过本次开机拨号。");
                    return;
                }
                if (!string.IsNullOrEmpty(status.ActiveOtherPppoe))
                {
                    AppLogger.Warn("检测到旧宽带「" + status.ActiveOtherPppoe + "」已在线，为避免冲突已跳过开机强拨。");
                    exitCode = 0;
                    return;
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
                    exitCode = 0;
                    return;
                }

                string otherNet;
                if (cfg.SkipWhenOtherPhysicalInternet && NetworkService.HasOtherPhysicalInternet(cfg.ConnectionName, out otherNet))
                {
                    AppLogger.Info("检测到其他物理网络（" + otherNet + "）已可上网，跳过拨号并退出。");
                    exitCode = 0;
                    return;
                }

                // 第一性原理凭据优先级：DPAPI 独立主凭据 > 当前连接自身的 Windows 托管凭据
                var dpapiRes = CredentialService.LoadForConnectionDetailed(cfg.ConnectionName);
                if (dpapiRes.Status == CredentialReadStatus.Unreadable)
                {
                    AppLogger.Error("开机自动拨号中止：" + dpapiRes.ErrorMessage);
                    exitCode = 1;
                    return;
                }
                CredentialRecord dpapiCred = dpapiRes.Record;

                string winUser;
                bool winHasPwd;
                bool canUseWin = dpapiCred == null &&
                    cfg.UseWindowsSavedCredential &&
                    RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd) &&
                    winHasPwd && !string.IsNullOrEmpty(winUser);

                if (dpapiCred == null && !canUseWin)
                {
                    AppLogger.Error("开机自动拨号跳过：找不到宽带「" + cfg.ConnectionName + "」的可用凭据（可能是原中文宽带已删除或尚未补录密码）。");
                    exitCode = 1;
                    return;
                }

                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    var latest = ConfigStore.Load();
                    if (DialSchedulePolicy.IsInQuietHours(latest, DateTime.Now))
                    {
                        AppLogger.Info(DialSchedulePolicy.FormatSummary(latest, DateTime.Now));
                        return;
                    }
                    if (!string.Equals(latest.ConnectionName, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                    {
                        AppLogger.Warn("开机拨号期间已更换目标，停止本轮拨号。");
                        return;
                    }
                    var current = RasEngine.GetStatus(cfg.ConnectionName);
                    if (current.QueryFailed) { exitCode = 1; return; }
                    if (current.Connected || !string.IsNullOrEmpty(current.ActiveOtherPppoe)) return;
                    AppLogger.Info("开机单次拨号第 " + attempt + " 次尝试：" + cfg.ConnectionName + (dpapiCred != null ? "（DPAPI 独立凭据）" : "（系统托管凭据）"));
                    var outcome = dpapiCred != null
                        ? RasEngine.Dial(cfg.ConnectionName, dpapiCred.Username, dpapiCred.Password)
                        : RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName);
                    if (outcome.ErrorCode == 0)
                    {
                        stats.RecordConnected(latest.HasEverConnected, DateTime.UtcNow);
                        RecordConnected(cfg.ConnectionName);
                        string policyMsg;
                        policyMsg = ApplyCurrentDialPolicy(cfg.ConnectionName);
                        AppLogger.Info("开机自动拨号成功（" + policyMsg + "），进程已干净退出（不常驻托盘）。");
                        exitCode = 0;
                        return;
                    }
                    AppLogger.Error("开机单次拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
                    if (outcome.IsMissingCredential || outcome.IsFatal || (outcome.IsAuthError && !cfg.HasEverConnected)) break;
                    Thread.Sleep(attempt * 8000);
                }
                exitCode = 1;
            });

            if (!entered)
            {
                AppLogger.Info("检测到另一 YeLink 进程正在执行拨号操作，开机单次模式礼让退出（防并发撞锁号）。");
                return 0;
            }
            return exitCode;
        }

        private static string ApplyCurrentDialPolicy(string connectionName)
        {
            var current = ConfigStore.Load();
            if (!string.Equals(current.ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase))
                return "当前配置已更换宽带。";
            string detail;
            ProxyRepairService.ApplyPostDialNetworkPolicy(current, out detail);
            return detail;
        }

        public static int RunSyncOnceSilent()
        {
            var cfg = ConfigStore.Load();
            if (string.IsNullOrWhiteSpace(cfg.ConnectionName)) return 1;
            var diag = ProxyRepairService.Diagnose(cfg.ConnectionName);
            if (diag.ProxyAllRoutesFailed)
            {
                // 禁止零容差静默清空用户全局系统代理：仅保持宽带直连并记录日志
                string directMsg;
                if (!cfg.ProxySyncEnabled && !diag.PppoeProxyEnabled) return 0;
                bool directOk = ProxyRepairService.TryRepairAffectedConnection(cfg.ConnectionName, diag.SystemOptions, out directMsg);
                AppLogger.Warn(directOk ? "检测到宽带代理路径均失效，已将目标宽带切回直连。" : "无法确认目标宽带使用失效代理，已停止同步。");
                return directOk ? 0 : 1;
            }
            string msg;
            bool cfgChanged;
            bool ok = ProxyRepairService.SyncProxyIntent(cfg, true, out msg, out cfgChanged);
            return ok ? 0 : 1;
        }

        public string BuildMaskedDiagnosticReport(string currentExePath = null)
        {
            return FormatDiagnosticReport(BuildSnapshot(currentExePath, true, true));
        }

        internal static string FormatDiagnosticReport(AppSnapshot snap)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("【YeLink 脱敏网络诊断卡】");
            sb.AppendLine("版本 v" + snap.Version);
            sb.AppendLine("拨号：" + (snap.RasStatus.QueryFailed ? "状态未知" : snap.RasStatus.Connected ? "已连接" : "未连接"));
            sb.AppendLine("凭据：" + (snap.CredentialVaultCorrupted ? "凭据库不可读" : snap.HasCredential ? "已配置" : "待配置"));
            sb.AppendLine("开机直连：" + (snap.AutostartInstalled ? "已开" : "未开"));
            sb.AppendLine("出口模式：" + (snap.Config.ProxySyncEnabled ? "跟随系统代理" : "本地宽带直连"));
            sb.AppendLine("代理同步：" + (snap.ProxyDiag.IsSynced ? "一致" : "待核对"));
            if (snap.SessionStats != null)
                sb.AppendLine("本次连接时长：" + snap.SessionStats.CurrentSessionSeconds + " 秒，今日重连：" +
                    snap.SessionStats.TodayReconnects + " 次");
            sb.AppendLine("状态摘要：" + (snap.RasStatus.QueryFailed ? "系统拨号状态查询失败" :
                snap.CredentialVaultCorrupted ? "加密凭据读取失败" :
                !snap.CurrentConnectionExists ? "目标宽带条目缺失" :
                !snap.HasCredential ? "等待配置拨号凭据" : "已完成拨号状态检查"));
            return sb.ToString().TrimEnd();
        }

        internal static string CredentialImportEvent(bool sameTarget, bool hasPassword, bool shared)
        {
            if (!sameTarget) return "已从其他宽带读取账号，当前拨号目标未变（账号已隐藏）。";
            if (!hasPassword) return "已读取宽带账号，系统未保存密码（账号已隐藏）。";
            return shared ? "已读取共享的 Windows 宽带凭据（账号已隐藏）。" : "已读取独立 Windows 宽带凭据（账号已隐藏）。";
        }

        public YeLinkConfig GetConfig()
        {
            return ConfigStore.Load();
        }

        public void ReloadConfigFromDisk()
        {
            lock (_dialLock) ResetDialBackoff();
            WakeAutoDial();
            NotifyChanged();
        }

        public YeLinkConfig UpdateConfig(Action<YeLinkConfig> change)
        {
            bool resetManualPause = false;
            var next = ConfigStore.Update(cfg =>
            {
                string previousConnection = cfg.ConnectionName;
                bool previousAutoDial = cfg.AutoDialEnabled;
                change(cfg);
                resetManualPause = !string.Equals(previousConnection, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase)
                    || (!previousAutoDial && cfg.AutoDialEnabled);
                if (!string.Equals(previousConnection, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                    cfg.HasEverConnected = false;
            });
            lock (_dialLock)
            {
                if (resetManualPause) _manualDisconnectPause = false;
                ResetDialBackoff();
            }
            WakeAutoDial();
            NotifyChanged();
            return next;
        }

        public void ResetConfig(YeLinkConfig fresh)
        {
            ConfigStore.Replace(fresh);
            _manualDisconnectPause = false;
            _manualAutoDialPause = false;
            ReloadConfigFromDisk();
        }

        private void ResetDialBackoff()
        {
            _authFailures = 0;
            _lastAuthFailureUtc = null;
            _transientFailures = 0;
            NextDialAllowedUtc = DateTime.MinValue;
        }

        public void ResetAuthLockoutAndWake()
        {
            lock (_dialLock)
            {
                ResetDialBackoff();
                _manualDisconnectPause = false;
                _manualAutoDialPause = false;
            }
            AppLogger.Info("已手动重置宽带认证锁定和重拨等待。");
            WakeAutoDial();
            NotifyChanged();
        }

        public bool SetManualPause(bool paused)
        {
            _manualAutoDialPause = paused;
            if (paused)
                _daemonState = "已暂停自动重连";
            else
            {
                _manualDisconnectPause = false;
                NextDialAllowedUtc = DateTime.MinValue;
            }
            WakeAutoDial();
            NotifyChanged();
            return IsManualPaused;
        }

        public void SetAutoRepairedNotice(string notice)
        {
            _autoRepairedNotice = notice ?? "";
        }

        public void ClearAutoRepairedNotice()
        {
            SetAutoRepairedNotice("");
        }

        public void InvalidateSnapshotCaches()
        {
            NetworkService.InvalidateAdapterCache();
            AutostartService.InvalidateCache();
            ProxyRepairService.InvalidateDiagnoseCache();
        }

        private void WakeAutoDial()
        {
            lock (_wakeLock)
            {
                _forceCheckNow = true;
                Monitor.Pulse(_wakeLock);
            }
        }

        public void Start()
        {
            if (_running) return;
            _nextAutoDialCheckUtc = DateTime.MinValue;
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
            lock (_wakeLock) Monitor.Pulse(_wakeLock);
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
            catch (Exception ex)
            {
                AppLogger.Warn("初始化电话簿变更监听器失败（不影响定时轮询）：" + ex.Message);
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
                    bool pbkReadFailed;
                    var entries = RasEngine.ListPhonebookEntries(out pbkReadFailed);
                    if (pbkReadFailed)
                    {
                        AppLogger.Warn("电话簿变更监听读取失败，跳过本次缺失提醒。");
                        return;
                    }
                    bool curExists = entries.Any(x => string.Equals(x.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase));
                    if (!curExists && !string.IsNullOrWhiteSpace(cfg.ConnectionName))
                    {
                        AppLogger.Warn("检测到系统电话簿变更：当前目标宽带「" + cfg.ConnectionName + "」已被删除。");
                        RaiseBalloon("宽带连接已被移除", "系统设置中删除了「" + cfg.ConnectionName + "」，请打开 YeLink 重新选择或新建宽带。", true);
                    }
                    else if (!string.IsNullOrWhiteSpace(cfg.CredentialSourceEntry))
                    {
                        bool srcExists = entries.Any(x => string.Equals(x.Name, cfg.CredentialSourceEntry, StringComparison.OrdinalIgnoreCase));
                        var dpapiRes = CredentialService.LoadForConnectionDetailed(cfg.ConnectionName);
                        if (!srcExists && dpapiRes.Status == CredentialReadStatus.NotFound)
                        {
                            AppLogger.Warn("检测到凭据来源旧连接「" + cfg.CredentialSourceEntry + "」已被删除，当前连接需补输一次宽带密码。");
                            RaiseBalloon("旧宽带已删除，请补录密码", "原凭据来源「" + cfg.CredentialSourceEntry + "」已被删除，请打开 YeLink 补输一次宽带密码。", true);
                        }
                    }
                    NotifyChanged();
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("处理电话簿变更事件异常：" + ex.Message);
                }
            });
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume) return;
            NetworkService.InvalidateAdapterCache();
            lock (_wakeLock)
            {
                _resumePending = true;
                _forceCheckNow = true;
                Monitor.Pulse(_wakeLock);
            }
        }

        private void OnNetworkChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            NetworkService.InvalidateAdapterCache();
            lock (_wakeLock)
            {
                _networkRecoveryPending |= e.IsAvailable;
                _forceCheckNow = true;
                Monitor.Pulse(_wakeLock);
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void WorkerLoop()
        {
            DateTime nextWatchdogUtc = DateTime.MinValue;
            while (_running)
            {
                bool wakeNow, resumed, networkRecovered;
                lock (_wakeLock)
                {
                    DateTime due = nextWatchdogUtc < _nextAutoDialCheckUtc ? nextWatchdogUtc : _nextAutoDialCheckUtc;
                    while (_running && !_forceCheckNow && DateTime.UtcNow < due)
                    {
                        int wait = (int)Math.Min(3000, Math.Ceiling((due - DateTime.UtcNow).TotalMilliseconds));
                        if (wait > 0) Monitor.Wait(_wakeLock, wait);
                    }
                    if (!_running) return;
                    wakeNow = _forceCheckNow;
                    resumed = _resumePending;
                    networkRecovered = _networkRecoveryPending;
                    _forceCheckNow = _resumePending = _networkRecoveryPending = false;
                }

                try
                {
                    YeLinkConfig cfg = GetConfig();
                    DateTime utcNow = DateTime.UtcNow;
                    if (_nextAutoDialCheckUtc == DateTime.MinValue)
                        _nextAutoDialCheckUtc = utcNow.AddSeconds(cfg.CheckIntervalSeconds);
                    DateTime localNow = utcNow.ToLocalTime();
                    bool quiet = DialSchedulePolicy.IsInQuietHours(cfg, localNow);
                    bool quietChanged = quiet != _wasInQuietHours;
                    if (quietChanged || resumed || networkRecovered)
                    {
                        lock (_dialLock)
                        {
                            if (_authFailures > 0 && DialSchedulePolicy.ShouldAutoResetAuthLockout(cfg,
                                _wasInQuietHours, quiet, _lastAuthFailureUtc, utcNow, resumed))
                            {
                                ResetDialBackoff();
                                AppLogger.Info(!quiet && _wasInQuietHours ? "静默时段已结束，已重置 691 认证失败计数并恢复重拨检测。"
                                    : "系统唤醒，距上次 691 认证失败已满 15 分钟，已重置认证失败计数。");
                            }
                            // A network event must not bypass the current 691 retry delay.
                            if (!IsManualPaused && _authFailures == 0 && (resumed || networkRecovered))
                            {
                                NextDialAllowedUtc = DateTime.MinValue;
                                if (resumed) _transientFailures = 0;
                            }
                        }
                    }
                    _wasInQuietHours = quiet;

                    if (utcNow >= nextWatchdogUtc)
                    {
                        nextWatchdogUtc = utcNow.AddSeconds(3);
                        try { RunProxyWatchdog(cfg); }
                        catch (Exception ex) { AppLogger.Warn("后台代理与线路状态检查异常：" + ex.Message); }
                    }

                    if (wakeNow || quietChanged || DateTime.UtcNow >= _nextAutoDialCheckUtc)
                    {
                        _nextAutoDialCheckUtc = DateTime.UtcNow.AddSeconds(cfg.CheckIntervalSeconds);
                        if (quiet)
                        {
                            _daemonState = DialSchedulePolicy.FormatSummary(cfg, localNow);
                        }
                        else if (cfg.AutoDialEnabled)
                            RunAutoDialTick(cfg);
                        else
                        {
                            _daemonState = IsManualPaused ? ManualPauseState() : "自动重拨已关闭";
                        }
                        if (quietChanged || resumed) NotifyChanged();
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("后台守护循环异常：" + ex.Message);
                    lock (_wakeLock)
                    {
                        if (_running && !_forceCheckNow) Monitor.Wait(_wakeLock, 1000);
                    }
                }
            }
        }

        private void RunProxyWatchdog(YeLinkConfig cfg)
        {
            var entries = RasEngine.ListPhonebookEntries();
            if (Monitor.TryEnter(_dialLock))
            {
                try
                {
                    var latest = GetConfig();
                    if (string.Equals(latest.ConnectionName, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                    {
                        var status = string.IsNullOrWhiteSpace(latest.ConnectionName)
                            ? new RasStatusInfo { StateCode = 8193 }
                            : RasEngine.GetStatus(latest.ConnectionName, entries);
                        ObserveSession(latest, status);
                    }
                }
                finally { Monitor.Exit(_dialLock); }
            }
            if (string.IsNullOrWhiteSpace(cfg.ConnectionName)) return;

            bool exists = entries.Any(e => string.Equals(e.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase));
            var diag = ProxyRepairService.Diagnose(cfg.ConnectionName, entries);
            if (diag.ProxyAllRoutesFailed && cfg.AutoRescueDeadProxy && exists)
            {
                if (_observedDeadProxy == null || !_observedDeadProxy.SameAs(diag.SystemOptions))
                {
                    _observedDeadProxy = diag.SystemOptions;
                    _deadProxyStrikes = 0;
                }
                if (++_deadProxyStrikes >= 5)
                {
                    _deadProxyStrikes = 0;
                    var latest = GetConfig();
                    string detail;
                    if (latest.AutoRescueDeadProxy &&
                        string.Equals(latest.ConnectionName, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase) &&
                        ProxyRepairService.TryRepairAffectedConnection(cfg.ConnectionName, _observedDeadProxy, out detail))
                    {
                        RaiseBalloon("YeLink 已恢复宽带直连", "已确认当前宽带使用的代理全部失效，仅调整了该宽带。", false);
                        NotifyChanged();
                    }
                }
                return;
            }

            _deadProxyStrikes = 0;
            _observedDeadProxy = null;
            string policyDetail;
            if (exists && !cfg.ProxySyncEnabled && diag.PppoeProxyEnabled &&
                ProxyRepairService.EnsureDirectForConnection(cfg.ConnectionName, out policyDetail))
                NotifyChanged();
            else if (exists && cfg.ProxySyncEnabled && !diag.ProxySomeRoutesFailed && !diag.IsSynced &&
                ProxyRepairService.SyncSystemProxyToPppoe(cfg.ConnectionName, out policyDetail))
                NotifyChanged();
        }

        private string ManualPauseState()
        {
            return _manualDisconnectPause ? "已手动断开（点立即拨号恢复）" : "已暂停自动重连";
        }

        private static int AuthFailureLimit(YeLinkConfig cfg)
        {
            return cfg.HasEverConnected ? Math.Max(cfg.MaxAuthFailures, 5) : cfg.MaxAuthFailures;
        }

        // Called while holding _dialLock so an older poll cannot overwrite a dial or hangup result.
        private void ObserveSession(YeLinkConfig cfg, RasStatusInfo status)
        {
            if (status.QueryFailed || (!status.Connected && status.StateCode != 8193)) return;
            DateTime utcNow = DateTime.UtcNow;
            if (!string.Equals(_observedConnection, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
            {
                if (_observedConnection != null)
                    _sessionStats.RecordDisconnected(SessionStatsTracker.ConnectionSwitch, utcNow);
                _observedConnection = cfg.ConnectionName;
                _observedConnected = null;
            }
            if (_observedConnected == status.Connected) return;
            if (status.Connected)
            {
                _sessionStats.RecordConnected(_observedConnected.HasValue && cfg.HasEverConnected, utcNow);
                ResetDialBackoff();
            }
            else
            {
                string reason = _manualDisconnectPause ? SessionStatsTracker.ManualDisconnect :
                    status.ConnectionErrorCode != 0 ? SessionStatsTracker.RasError : SessionStatsTracker.LineDrop;
                _sessionStats.RecordDisconnected(reason, utcNow);
            }
            _observedConnected = status.Connected;
        }

        private void ConfirmDialSuccess(YeLinkConfig cfg)
        {
            DateTime utcNow = DateTime.UtcNow;
            bool reconnect = cfg.HasEverConnected ||
                !string.IsNullOrEmpty(_sessionStats.GetSnapshot(false, utcNow).LastDisconnectTime);
            _sessionStats.RecordConnected(reconnect, utcNow);
            _observedConnection = cfg.ConnectionName;
            _observedConnected = true;
            RecordConnected(cfg.ConnectionName);
        }

        private void RunAutoDialTick(YeLinkConfig cfg)
        {
            if (IsManualPaused)
            {
                _daemonState = ManualPauseState();
                return;
            }

            if (string.IsNullOrWhiteSpace(cfg.ConnectionName))
            {
                _daemonState = "未选择宽带连接";
                return;
            }

            // F-14：将耗时的电话簿读取、WMI 网卡检测与 DPAPI 凭据读取移出 _dialLock，缩小锁粒度
            bool pbkReadFailed;
            var entries = RasEngine.ListPhonebookEntries(out pbkReadFailed);
            if (pbkReadFailed)
            {
                _daemonState = "电话簿读取失败，跳过本轮检测";
                return;
            }
            if (!entries.Any(e => e.IsPppoe && string.Equals(e.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase)))
            {
                _daemonState = "目标宽带不存在（请重新选择或新建）";
                return;
            }

            var preStatus = RasEngine.GetStatus(cfg.ConnectionName, entries);
            if (preStatus.QueryFailed)
            {
                _daemonState = "RAS 状态查询失败(" + preStatus.QueryErrorCode + ")，跳过本轮拨号";
                NotifyChanged();
                return;
            }
            if (preStatus.Connected)
            {
                _daemonState = "在线守护中";
                return;
            }

            // 第一性原理：旧中文/其他宽带正占用拨号线路时，礼让不强抢，避免触发 633/691 或踢断当前网络
            if (!string.IsNullOrEmpty(preStatus.ActiveOtherPppoe))
            {
                _daemonState = "旧宽带「" + preStatus.ActiveOtherPppoe + "」在线（待手动切换）";
                return;
            }

            DateTime retryAt = NextDialAllowedUtc;
            DateTime utcNow = DateTime.UtcNow;
            if (utcNow < retryAt)
            {
                int left = (int)Math.Ceiling((retryAt - utcNow).TotalSeconds);
                _daemonState = "退避等待中（" + left + "s 后重拨）";
                return;
            }

            if (_authFailures >= AuthFailureLimit(cfg))
            {
                _daemonState = "已暂停（连续 691 认证失败）";
                return;
            }

            var adapters = NetworkService.GetAdapters();
            var readiness = NetworkService.CheckPhysicalAdapterReadiness(cfg, adapters);
            if (cfg.RequirePhysicalAdapter && readiness.State != AdapterReadinessState.Ready)
            {
                _daemonState = readiness.Detail;
                return;
            }

            string otherNet;
            if (cfg.SkipWhenOtherPhysicalInternet && NetworkService.HasOtherPhysicalInternet(cfg.ConnectionName, out otherNet, adapters))
            {
                _daemonState = "已跳过（" + otherNet + " 可上网）";
                return;
            }

            // 凭据解析：DPAPI 独立主凭据优先，系统独立凭据兜底；凭据库损坏时明确报错停拨
            var dpapiRes = CredentialService.LoadForConnectionDetailed(cfg.ConnectionName);
            if (dpapiRes.Status == CredentialReadStatus.Unreadable)
            {
                _daemonState = "凭据库损坏或无法解密（已暂停自动拨号）";
                NotifyChanged();
                return;
            }
            CredentialRecord dpapiCred = dpapiRes.Record;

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

            bool dialSucceeded = false;
            // P1-5：固定锁顺序：先跨进程 DialMutex，再进程内 _dialLock，防止 --boot-once 与 GUI 并发双拨撞锁号
            bool gotCrossLock = FileSafe.TryRunWithNamedMutex(AppMeta.DialMutex, 3000, delegate
            {
                if (!Monitor.TryEnter(_dialLock, 3000))
                {
                    _daemonState = "已有拨号或断开操作执行中，稍后复查";
                    NotifyChanged();
                    return;
                }

                try
                {
                    var latest = GetConfig();
                    if (!latest.AutoDialEnabled || !string.Equals(latest.ConnectionName, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                        return;
                    if (IsManualPaused)
                    {
                        _daemonState = ManualPauseState();
                        return;
                    }
                    string quietSummary = DialSchedulePolicy.FormatSummary(latest, DateTime.Now);
                    if (quietSummary.Length > 0)
                    {
                        _daemonState = quietSummary;
                        return;
                    }
                    if (DateTime.UtcNow < NextDialAllowedUtc || _authFailures >= AuthFailureLimit(latest))
                        return;

                    var lockedStatus = RasEngine.GetStatus(cfg.ConnectionName, entries);
                    ObserveSession(latest, lockedStatus);
                    if (lockedStatus.QueryFailed)
                    {
                        _daemonState = "RAS 状态查询失败(" + lockedStatus.QueryErrorCode + ")，跳过本轮拨号";
                        NotifyChanged();
                        return;
                    }
                    if (lockedStatus.Connected)
                    {
                        ResetDialBackoff();
                        _daemonState = "在线守护中";
                        return;
                    }
                    if (!string.IsNullOrEmpty(lockedStatus.ActiveOtherPppoe))
                    {
                        _daemonState = "旧宽带「" + lockedStatus.ActiveOtherPppoe + "」在线（待手动切换）";
                        return;
                    }

                    _isDialing = true;
                    _daemonState = "正在拨号…";
                    NotifyChanged();
                    AppLogger.Info("检测到宽带断开，开始自动拨号：" + cfg.ConnectionName + (dpapiCred != null ? "（DPAPI 独立凭据）" : "（系统托管凭据）"));

                    RasDialOutcome outcome;
                    try
                    {
                        outcome = dpapiCred != null
                            ? RasEngine.Dial(cfg.ConnectionName, dpapiCred.Username, dpapiCred.Password)
                            : RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName);
                    }
                    finally
                    {
                        _isDialing = false;
                    }

                    if (outcome.ErrorCode == 0)
                    {
                        // F-05 拨号期间若用户点了手动断开，立即拆链并尊重暂停状态
                        if (_manualDisconnectPause)
                        {
                            AppLogger.Info("自动拨号完成瞬间检测到用户已手动断开，立即断开以尊重用户意图。");
                            RasEngine.HangUpDetailed(cfg.ConnectionName, 4000);
                            _daemonState = "已手动断开（点立即拨号恢复）";
                            NotifyChanged();
                            return;
                        }

                        ResetDialBackoff();
                        ConfirmDialSuccess(latest);
                        _daemonState = "在线守护中";
                        AppLogger.Info("自动拨号成功：" + cfg.ConnectionName);
                        dialSucceeded = true;
                        NotifyChanged();
                        return;
                    }

                    AppLogger.Error("自动拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
                    if (outcome.IsMissingCredential)
                    {
                        _daemonState = "找不到已保存凭据（请补录密码）";
                        NextDialAllowedUtc = DateTime.UtcNow.AddMinutes(5);
                        RaiseBalloon("宽带凭据已丢失", "找不到「" + cfg.ConnectionName + "」的密码（可能因旧中文连接被删除），请打开 YeLink 重新保存密码。", true);
                    }
                    else if (outcome.IsAuthError)
                    {
                        _lastAuthFailureUtc = DateTime.UtcNow;
                        _authFailures++;
                        if (_authFailures >= AuthFailureLimit(latest))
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
                        NextDialAllowedUtc = DateTime.UtcNow.AddSeconds(wait);
                        _daemonState = cfg.HasEverConnected
                            ? "校园网会话冷却中（691），" + wait + "s 后重试"
                            : "认证失败，等待 " + wait + "s 后重试";
                    }
                    else if (outcome.IsFatal)
                    {
                        _daemonState = "已停止（配置错误 " + outcome.ErrorCode + "）";
                        NextDialAllowedUtc = DateTime.UtcNow.AddMinutes(5);
                    }
                    else
                    {
                        _transientFailures++;
                        int wait = ComputeBackoff(_transientFailures, cfg.RetryBaseSeconds, cfg.RetryMaxSeconds);
                        NextDialAllowedUtc = DateTime.UtcNow.AddSeconds(wait);
                        _daemonState = "线路波动，" + wait + "s 后重拨";
                    }
                    NotifyChanged();
                }
                finally
                {
                    Monitor.Exit(_dialLock);
                }
            });

            if (!gotCrossLock)
            {
                _daemonState = "另一 YeLink 进程正在拨号，稍后复查";
                NotifyChanged();
                return;
            }

            // F-14：代理后置策略移出 _dialLock，由 ProxyRepairService.ProxyWriteLock 独立串行化
            if (dialSucceeded)
            {
                string policyMsg;
                policyMsg = ApplyCurrentDialPolicy(cfg.ConnectionName);
                NotifyChanged();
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

            string peer = winHasPwd ? RasEngine.FindSharedDialUidPeer(cfg.ConnectionName, entries) : "";
            return CompleteCredentialImport(srcConn, cfg.ConnectionName, winUser, winHasPwd, peer,
                (useWindows, source) => UpdateCredentialSource(cfg.ConnectionName, useWindows, source), out needPasswordUser);
        }

        internal static string CompleteCredentialImport(string srcConn, string selected, string winUser, bool winHasPwd,
            string sharedPeer, Action<bool, string> update, out string needPasswordUser)
        {
            needPasswordUser = "";
            if (!string.Equals(srcConn, selected, StringComparison.OrdinalIgnoreCase))
            {
                needPasswordUser = winUser;
                string crossMsg = "已从「" + srcConn + "」读出账号（" + winUser + "），当前拨号目标仍保持「" + selected + "」。请补输一次密码以独立保存。";
                AppLogger.Info(CredentialImportEvent(false, winHasPwd, false));
                return crossMsg;
            }

            if (winHasPwd)
            {
                update(true, sharedPeer);
                if (!string.IsNullOrEmpty(sharedPeer))
                {
                    string warnMsg = "已读取「" + srcConn + "」账号（" + winUser + "），但检测到与旧连接「" + sharedPeer + "」共用系统凭据，删除旧连接会导致密码丢失，建议点「修改」补输一次密码彻底独立。";
                    AppLogger.Warn(CredentialImportEvent(true, true, true));
                    return warnMsg;
                }
                string okMsg = "已从系统宽带「" + srcConn + "」绑定独立账号（" + winUser + "）与系统加密密码。";
                AppLogger.Info(CredentialImportEvent(true, true, false));
                return okMsg;
            }
            else
            {
                update(false, null);
                needPasswordUser = winUser;
                string partial = "已读出账号（" + winUser + "），但系统宽带未记住密码；请在下方补填一次密码后保存。";
                AppLogger.Warn(CredentialImportEvent(true, false, false));
                return partial;
            }
        }

        private void UpdateCredentialSource(string connectionName, bool useWindows, string source)
        {
            UpdateConfig(latest =>
            {
                if (!string.Equals(latest.ConnectionName, connectionName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("当前宽带已改变，请重新读取凭据。");
                latest.UseWindowsSavedCredential = useWindows;
                if (source != null) latest.CredentialSourceEntry = source;
            });
        }

        public bool HasEffectiveCredential(YeLinkConfig cfg, List<PhonebookEntryInfo> preloaded = null)
        {
            if (cfg == null) return false;
            var dpapiRes = CredentialService.LoadForConnectionDetailed(cfg.ConnectionName);
            if (dpapiRes.Status == CredentialReadStatus.Ok && dpapiRes.Record != null) return true;
            if (dpapiRes.Status == CredentialReadStatus.Unreadable)
            {
                AppLogger.Warn("校验可用凭据时发现 DPAPI 凭据库无法解密：" + dpapiRes.ErrorMessage);
                return false;
            }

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
            // F-05 + P1-5 + #8：先置暂停标志；若此刻有拨号正在阻塞执行，先发一次非阻塞 HangUp 打断在途 RasDialW，再按固定顺序取锁确认终态
            lock (_wakeLock)
            {
                unchecked { _manualDisconnectRequests++; }
                _manualDisconnectPause = true;
            }
            if (_isDialing)
            {
                YeLinkConfig preCfg = GetConfig();
                _daemonState = "正在取消拨号…";
                NotifyChanged();
                AppLogger.Info("用户在拨号进行中点击取消，正在中断当前宽带拨号：「" + preCfg.ConnectionName + "」。");
                try { RasEngine.HangUpStale(preCfg.ConnectionName); } catch { }
                try { RasEngine.HangUpDetailed(preCfg.ConnectionName, 1500); } catch { }
            }
            string resultMsg = "断开请求已发出，请稍后刷新查看。";
            bool entered = FileSafe.TryRunWithNamedMutex(AppMeta.DialMutex, 8000, delegate
            {
                lock (_dialLock)
                {
                    YeLinkConfig cfg = GetConfig();
                    _manualDisconnectPause = true;
                    _daemonState = "已手动断开（点立即拨号恢复）";
                    ObserveSession(cfg, RasEngine.GetStatus(cfg.ConnectionName));
                    HangUpResult hu = RasEngine.HangUpDetailed(cfg.ConnectionName, 5000);
                    AppLogger.Info("用户手动断开宽带连接「" + cfg.ConnectionName + "」，已暂停自动重连（结果：" + hu + "）。");
                    NotifyChanged();
                    if (hu == HangUpResult.Disconnected)
                    {
                        _sessionStats.RecordDisconnected(SessionStatsTracker.ManualDisconnect, DateTime.UtcNow);
                        _observedConnected = false;
                        resultMsg = "已断开宽带连接（已暂停自动重连，点「立即拨号」即可恢复）。";
                    }
                    else if (hu == HangUpResult.StillConnected)
                        resultMsg = "断开指令已发出，但连接在 5 秒内仍未释放（已暂停自动重连，请稍后刷新查看）。";
                    else
                        resultMsg = "断开请求已发出，但系统 RAS 状态查询异常无法确认结果（已暂停自动重连）。";
                }
            });
            if (!entered)
            {
                _daemonState = "已手动断开（等待其他拨号进程结束）";
                NotifyChanged();
                return "已标记暂停自动重连；另一拨号进程正占用拨号锁，请稍后刷新确认是否已断开。";
            }
            return resultMsg;
        }

        public string DialNowManual()
        {
            YeLinkConfig cfg = GetConfig();
            var entries = RasEngine.ListPhonebookEntries();

            var dpapiRes = CredentialService.LoadForConnectionDetailed(cfg.ConnectionName);
            if (dpapiRes.Status == CredentialReadStatus.Unreadable)
                throw new InvalidOperationException(dpapiRes.ErrorMessage);
            CredentialRecord dpapiCred = dpapiRes.Record;

            string winUser;
            bool winHasPwd;
            bool canUseWinSaved = dpapiCred == null &&
                cfg.UseWindowsSavedCredential &&
                RasEngine.ProbeWindowsSavedCredential(cfg.ConnectionName, out winUser, out winHasPwd, entries) &&
                winHasPwd && !string.IsNullOrEmpty(winUser);

            if (dpapiCred == null && !canUseWinSaved)
                throw new InvalidOperationException("找不到宽带「" + cfg.ConnectionName + "」的可用凭据，请先在「设置」中点「修改」保存一次账号密码，或点「一键读取」。");

            bool dialOk = false;
            string earlyReturn = null;
            Exception innerEx = null;

            bool gotCrossLock = FileSafe.TryRunWithNamedMutex(AppMeta.DialMutex, 3000, delegate
            {
                if (!Monitor.TryEnter(_dialLock, 3000))
                {
                    innerEx = new InvalidOperationException("当前正在执行拨号或断开操作，请稍候片刻再试。");
                    return;
                }

                try
                {
                    _manualDisconnectPause = false;
                    var status = RasEngine.GetStatus(cfg.ConnectionName, entries);
                    ObserveSession(cfg, status);
                    if (status.QueryFailed)
                    {
                        innerEx = new InvalidOperationException("无法查询系统拨号状态（RAS 错误 " + status.QueryErrorCode + "），已中止拨号以避免端口冲突。");
                        return;
                    }
                    if (status.Connected)
                    {
                        earlyReturn = "当前已连接，无需重复拨号。";
                        return;
                    }

                    ResetDialBackoff();
                    _isDialing = true;
                    _daemonState = "正在拨号…";
                    NotifyChanged();
                    AppLogger.Info("用户手动发起拨号：" + cfg.ConnectionName + (dpapiCred != null ? "（DPAPI 独立凭据）" : "（系统托管凭据）"));

                    RasDialOutcome outcome;
                    try
                    {
                        outcome = dpapiCred != null
                            ? RasEngine.Dial(cfg.ConnectionName, dpapiCred.Username, dpapiCred.Password)
                            : RasEngine.DialWithWindowsSavedCredential(cfg.ConnectionName);
                    }
                    finally
                    {
                        _isDialing = false;
                    }

                    if (outcome.ErrorCode == 0)
                    {
                        if (_manualDisconnectPause)
                        {
                            AppLogger.Info("手动拨号完成瞬间检测到用户已点取消，立即断开。");
                            RasEngine.HangUpDetailed(cfg.ConnectionName, 4000);
                            _daemonState = "已手动断开（点立即拨号恢复）";
                            earlyReturn = "已取消拨号并断开连接。";
                            return;
                        }
                        ConfirmDialSuccess(cfg);
                        _daemonState = "在线守护中";
                        dialOk = true;
                    }
                    else if (outcome.IsMissingCredential)
                    {
                        innerEx = new InvalidOperationException(outcome.Message);
                    }
                    else
                    {
                        if (outcome.IsAuthError) _lastAuthFailureUtc = DateTime.UtcNow;
                        innerEx = new InvalidOperationException("拨号失败 [" + outcome.ErrorCode + "]：" + outcome.Message);
                    }
                }
                finally
                {
                    Monitor.Exit(_dialLock);
                }
            });

            if (!gotCrossLock)
                throw new InvalidOperationException("另一个 YeLink 进程正在执行拨号操作，请稍候片刻再试。");
            if (innerEx != null) throw innerEx;
            if (earlyReturn != null) return earlyReturn;

            if (dialOk)
            {
                string policyMsg;
                policyMsg = ApplyCurrentDialPolicy(cfg.ConnectionName);
                NotifyChanged();
                return "拨号成功，" + policyMsg;
            }
            return "拨号未完成。";
        }

        public string SwitchFromOldPppoeAndDial()
        {
            int disconnectRequests;
            lock (_wakeLock) disconnectRequests = _manualDisconnectRequests;
            string result = null;
            if (!FileSafe.TryRunWithNamedMutex(AppMeta.DialMutex, 3000, () =>
            {
                lock (_dialLock)
                {
                    var cfg = GetConfig();
                    string target = cfg.ConnectionName;
                    bool attemptedDial = false;
                    bool cancelled = false;
                    result = SwitchValidated(
                        () =>
                        {
                            bool readFailed;
                            var entries = RasEngine.ListPhonebookEntries(out readFailed, true);
                            var targets = entries.Where(e => string.Equals(e.Name, target, StringComparison.OrdinalIgnoreCase)).ToList();
                            if (readFailed || targets.Count != 1 || !targets[0].IsPppoe)
                                throw new InvalidOperationException("目标 PPPoE 宽带不存在或无法验证，旧线路保持现状。");
                            string adapter;
                            if (cfg.RequirePhysicalAdapter && !NetworkService.IsPhysicalAdapterReady(cfg, out adapter))
                                throw new InvalidOperationException("目标宽带所需网卡未就绪，旧线路保持现状。");
                            var credential = CredentialService.LoadForConnectionDetailed(target);
                            if (credential.Status == CredentialReadStatus.Unreadable)
                                throw new InvalidOperationException(credential.ErrorMessage);
                            string user;
                            bool hasPassword;
                            bool available = credential.Record != null || (cfg.UseWindowsSavedCredential &&
                                RasEngine.ProbeWindowsSavedCredential(target, out user, out hasPassword, entries) &&
                                hasPassword && !string.IsNullOrWhiteSpace(user));
                            RequireSwitchCredential(available);
                            return () =>
                            {
                                attemptedDial = true;
                                _isDialing = true;
                                try
                                {
                                    return credential.Record != null
                                        ? RasEngine.Dial(target, credential.Record.Username, credential.Record.Password)
                                        : RasEngine.DialWithWindowsSavedCredential(target);
                                }
                                finally { _isDialing = false; }
                            };
                        },
                        () =>
                        {
                            if (!string.Equals(GetConfig().ConnectionName, target, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("目标宽带已改变，旧线路保持现状。");
                            return RasEngine.GetStatus(target);
                        },
                        old =>
                        {
                            var hangup = RasEngine.HangUpDetailed(old, 6000);
                            if (hangup == HangUpResult.Disconnected)
                            {
                                DateTime utcNow = DateTime.UtcNow;
                                _sessionStats.RecordConnected(false, utcNow);
                                _sessionStats.RecordDisconnected(SessionStatsTracker.ConnectionSwitch, utcNow);
                                _observedConnection = target;
                                _observedConnected = false;
                            }
                            return hangup;
                        },
                        old => RasEngine.GetStatus(old),
                        () =>
                        {
                            lock (_wakeLock)
                                return _manualDisconnectPause && _manualDisconnectRequests != disconnectRequests;
                        },
                        () =>
                        {
                            cancelled = true;
                        });
                    lock (_wakeLock)
                    {
                        cancelled |= _manualDisconnectPause && _manualDisconnectRequests != disconnectRequests;
                        if (!cancelled)
                            _manualDisconnectPause = false;
                    }
                    if (cancelled)
                    {
                        if (attemptedDial) RasEngine.HangUpDetailed(target, 4000);
                        _daemonState = ManualPauseState();
                        AppLogger.Info("已按用户请求取消宽带切换拨号。");
                        NotifyChanged();
                        result = "已取消宽带切换拨号。";
                        return;
                    }
                    ResetDialBackoff();
                    if (attemptedDial) ConfirmDialSuccess(cfg);
                    else
                    {
                        ObserveSession(cfg, new RasStatusInfo { Connected = true, StateCode = 8192 });
                        RecordConnected(target);
                    }
                    _daemonState = "在线守护中";
                    string policy;
                    var latest = GetConfig();
                    if (string.Equals(latest.ConnectionName, target, StringComparison.OrdinalIgnoreCase))
                        ProxyRepairService.ApplyPostDialNetworkPolicy(latest, out policy);
                    else policy = "当前配置已更换宽带。";
                    NotifyChanged();
                    result += policy;
                }
            }))
                throw new InvalidOperationException("另一个拨号操作正在执行，请稍后重试。");
            return result;
        }

        internal static void RequireSwitchCredential(bool available)
        {
            if (!available)
                throw new InvalidOperationException("目标宽带缺少可用凭据，旧线路保持现状。");
        }

        internal static string SwitchValidated(Func<Func<RasDialOutcome>> validateTarget, Func<RasStatusInfo> readTarget,
            Func<string, HangUpResult> disconnect, Func<string, RasStatusInfo> readOld,
            Func<bool> isCancelled = null, Action onCancelled = null)
        {
            var dial = validateTarget();
            var status = readTarget();
            if (status.QueryFailed) throw new InvalidOperationException("无法确认线路状态，旧线路保持现状。");
            if (isCancelled != null && isCancelled())
            {
                if (onCancelled != null) onCancelled();
                return "已取消宽带切换。";
            }
            if (status.Connected) return "目标宽带已在线。";
            if (status.StateCode != 8193) throw new InvalidOperationException("目标宽带正在连接，旧线路保持现状。");
            string old = status.ActiveOtherPppoe;
            try
            {
                if (!string.IsNullOrEmpty(old) && disconnect(old) != HangUpResult.Disconnected)
                    throw new InvalidOperationException("无法确认旧宽带已断开。");
                if (isCancelled != null && isCancelled())
                {
                    if (onCancelled != null) onCancelled();
                    return "已取消宽带切换。";
                }
                var outcome = dial();
                if (isCancelled != null && isCancelled())
                {
                    if (onCancelled != null) onCancelled();
                    return "已取消宽带切换拨号。";
                }
                if (outcome.ErrorCode != 0)
                    throw new InvalidOperationException("目标拨号失败（" + outcome.ErrorCode + "）：" + outcome.Message);
                return "目标宽带已连接。";
            }
            catch (Exception ex)
            {
                RasStatusInfo previous = null;
                if (!string.IsNullOrEmpty(old))
                {
                    try { previous = readOld(old); }
                    catch (Exception) { previous = new RasStatusInfo { QueryFailed = true }; }
                }
                string oldState = previous == null ? "原先无在线旧线路" :
                    previous.QueryFailed || (!previous.Connected && previous.StateCode != 8193) ? "旧线路当前状态未知" :
                    previous.Connected ? "旧线路仍在线" : "旧线路已断开";
                throw new InvalidOperationException("切换失败：" + ex.Message + " " + oldState + "。", ex);
            }
        }

        public string SafeDeleteConnection(string targetName)
        {
            string result = null;
            if (!FileSafe.TryRunWithNamedMutex(AppMeta.DialMutex, 5000, () =>
            {
                lock (_dialLock) result = SafeDeleteConnectionLocked(targetName);
            }))
                throw new InvalidOperationException("其他拨号操作正在执行，已取消删除。");
            return result;
        }

        private string SafeDeleteConnectionLocked(string targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName))
                throw new InvalidOperationException("未指定要删除的宽带名称。");
            string clean = targetName.Trim();
            YeLinkConfig cfg = GetConfig();
            if (string.Equals(clean, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不能删除当前正在使用的宽带「" + clean + "」，请先切换到其他宽带。");

            bool pbkReadFailed;
            var entries = RasEngine.ListPhonebookEntries(out pbkReadFailed);
            if (pbkReadFailed)
                throw new InvalidOperationException("当前无法可靠读取电话簿，已中止删除操作。");
            if (!entries.Any(e => e.IsPppoe && string.Equals(e.Name, clean, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("电话簿中已不存在连接「" + clean + "」。");

            // 第一性原理安全门禁：如果当前宽带仍依赖该连接的凭据且没有 DPAPI 独立副本，严禁删除！
            var curDpapiRes = CredentialService.LoadForConnectionDetailed(cfg.ConnectionName);
            if (curDpapiRes.Status == CredentialReadStatus.Unreadable)
            {
                throw new InvalidOperationException("当前加密凭据库无法读取，无法确认独立凭据状态，已拒绝删除旧宽带。");
            }
            CredentialRecord curDpapi = curDpapiRes.Record;
            string sharedPeer = RasEngine.FindSharedDialUidPeer(cfg.ConnectionName, entries);
            bool isCredSource = curDpapi == null && (
                string.Equals(cfg.CredentialSourceEntry, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sharedPeer, clean, StringComparison.OrdinalIgnoreCase));
            if (isCredSource)
            {
                throw new InvalidOperationException("当前宽带「" + cfg.ConnectionName + "」的密码仍依赖「" + clean + "」，请先在「设置」中补输一次宽带密码完成独立，再安全删除旧连接。");
            }

            string bakDir = ProxyRepairService.CreateBackupFolder();
            string bakErr;
            if (!ProxyRepairService.BackupProxyState(bakDir, out bakErr))
            {
                throw new InvalidOperationException("删除前备份代理注册表失败，已中止删除：" + bakErr);
            }
            RasEngine.DeleteEntry(clean, bakDir);
            CredentialService.DeleteForConnection(clean);

            if (string.Equals(cfg.CredentialSourceEntry, clean, StringComparison.OrdinalIgnoreCase))
            {
                UpdateConfig(latest =>
                {
                    if (string.Equals(latest.CredentialSourceEntry, clean, StringComparison.OrdinalIgnoreCase))
                        latest.CredentialSourceEntry = "";
                });
            }
            NotifyChanged();
            return "已备份并安全删除旧宽带「" + clean + "」。";
        }

        public AppSnapshot BuildSnapshot(bool forceFresh)
        {
            return BuildSnapshot(null, forceFresh, forceFresh);
        }

        public AppSnapshot BuildSnapshot(string currentExePath = null, bool forceRefreshAutostart = false, bool forceRefreshAdapters = false)
        {
            YeLinkConfig cfg = GetConfig();
            var pbkEntries = RasEngine.ListPhonebookEntries();
            var adapters = NetworkService.GetAdapters(forceRefreshAdapters);
            var adapter = NetworkService.CheckPhysicalAdapterReadiness(cfg, adapters);

            bool curExists = pbkEntries.Any(e => string.Equals(e.Name, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase));

            var dpapiRes = CredentialService.LoadForConnectionDetailed(cfg.ConnectionName);
            bool credCorrupted = dpapiRes.Status == CredentialReadStatus.Unreadable;
            string credError = credCorrupted ? (dpapiRes.ErrorMessage ?? "凭据库无法解密") : "";
            CredentialRecord dpapiCred = dpapiRes.Record;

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
            var proxyDiag = forceRefreshAdapters
                ? ProxyRepairService.Diagnose(cfg.ConnectionName, pbkEntries)
                : ProxyRepairService.DiagnoseCached(cfg.ConnectionName, 12000);
            var autoSt = AutostartService.GetStatusCached(currentExePath, forceRefreshAutostart);
            DateTime utcNow = DateTime.UtcNow;
            string quietSummary = DialSchedulePolicy.FormatSummary(cfg, utcNow.ToLocalTime());
            bool boundMissing = adapter.State == AdapterReadinessState.BoundMissing;
            int authFailures = _authFailures;

            return new AppSnapshot
            {
                SnapshotSeq = Interlocked.Increment(ref _snapshotSeq),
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
                CredentialVaultCorrupted = credCorrupted,
                CredentialError = credError,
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
                IsDialing = _isDialing,
                AuthFailures = authFailures,
                BoundAdapterMissing = boundMissing,
                BoundAdapterStatus = string.IsNullOrEmpty(adapter.BoundName) ? "auto" :
                    boundMissing ? "missing" : adapter.State == AdapterReadinessState.Ready ? "ready" : "unplugged",
                QuietHoursActive = quietSummary.Length > 0,
                QuietHoursSummary = quietSummary,
                ManualPauseActive = IsManualPaused,
                AuthLockoutPaused = authFailures >= AuthFailureLimit(cfg),
                AutoRepairedNotice = _autoRepairedNotice,
                SessionStats = _sessionStats.GetSnapshot(ras.Connected, utcNow),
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
