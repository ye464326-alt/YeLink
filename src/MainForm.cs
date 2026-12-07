using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace YeLink
{
    public class MainForm : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private IntPtr _appIconHandle = IntPtr.Zero;
        private IntPtr _trayIconHandle = IntPtr.Zero;
        private string _lastTrayTone = "";

        private readonly DaemonCoordinator _daemon;
        private readonly RpcLifecycleGuard _rpc = new RpcLifecycleGuard();
        private readonly bool _startHidden;
        private WebView2 _webView;
        private NotifyIcon _trayIcon;
        private ToolStripMenuItem _trayStatusItem;
        private ToolStripMenuItem _trayDialItem;
        private ToolStripMenuItem _trayPauseItem;
        private ToolStripMenuItem _trayLaunchProxyItem;
        private string _trayDialAction = "dialNow";
        private long _lastTraySnapshotSeq;
        private bool _allowClose;
        private bool _webReady;
        private Timer _refreshTimer;

        public MainForm(DaemonCoordinator daemon, bool startHidden)
        {
            _daemon = daemon;
            _startHidden = startHidden;

            Text = "YeLink";
            ClientSize = new Size(880, 640);
            MinimumSize = new Size(800, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(245, 245, 247);
            Icon = CreateAppIcon();

            SetupTrayIcon();
            SetupWebView();
            ApplyNativeTheme(_daemon.GetConfig().Theme == "dark");

            _daemon.StateChanged += delegate
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try { BeginInvoke(new Action(delegate { PushSnapshotToUi(false); })); } catch { }
                }
            };

            _daemon.NotifyBalloon += delegate(string title, string message, bool isError)
            {
                ShowBalloonSafe(title, message, isError);
            };

            _refreshTimer = new Timer { Interval = 5000 };
            _refreshTimer.Tick += delegate
            {
                if ((Visible && WindowState != FormWindowState.Minimized && _webReady) || _trayIcon.Visible)
                {
                    PushSnapshotToUi(false);
                }
            };
            _refreshTimer.Start();

            // 后台自动修复指向旧版本目录的开机计划任务与桌面快捷方式，防止多版本并存串起旧程序
            string curExe = Application.ExecutablePath;
            Task.Factory.StartNew(() =>
            {
                var repair = AutostartService.AutoRepairStaleBindingsDetailed(curExe, _daemon.GetConfig());
                if (repair.RepairedAny)
                {
                    _daemon.SetAutoRepairedNotice(repair.Summary);
                    ShowBalloonSafe("YeLink 已自动更新启动路径", repair.Summary, false);
                    if (!IsDisposed && IsHandleCreated)
                    {
                        try { BeginInvoke(new Action(delegate { PushSnapshotToUi(true); })); } catch { }
                    }
                }
            });
        }

        private void ShowBalloonSafe(string title, string message, bool isError)
        {
            if (IsDisposed || _trayIcon == null) return;
            Action show = delegate
            {
                if (IsDisposed || _trayIcon == null) return;
                if (!_trayIcon.Visible) return;
                try
                {
                    _trayIcon.ShowBalloonTip(3500, title, message, isError ? ToolTipIcon.Warning : ToolTipIcon.Info);
                }
                catch { }
            };
            if (InvokeRequired)
            {
                try { BeginInvoke(show); } catch { }
            }
            else
            {
                show();
            }
        }

        protected override void SetVisibleCore(bool value)
        {
            if (_startHidden && !IsHandleCreated)
            {
                CreateHandle();
                base.SetVisibleCore(false);
                return;
            }
            base.SetVisibleCore(value);
        }

        public void BringToForeground()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(BringToForeground));
                return;
            }
            Show();
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            Activate();
            PushSnapshotToUi(true);
        }

        public void RequestGracefulExit()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(RequestGracefulExit)); } catch { }
                return;
            }
            _allowClose = true;
            Close();
        }

        private void SetupTrayIcon()
        {
            var menu = new ContextMenuStrip();
            _trayStatusItem = (ToolStripMenuItem)menu.Items.Add("状态：检测中…");
            _trayStatusItem.Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("打开 YeLink 主界面", null, delegate { BringToForeground(); });
            _trayDialItem = (ToolStripMenuItem)menu.Items.Add("立即拨号", null, delegate { RunTrayAction(_trayDialAction); });
            _trayPauseItem = (ToolStripMenuItem)menu.Items.Add("暂停自动重连", null, delegate { RunTrayAction("toggleDaemonPause"); });
            menu.Items.Add("立即同步宽带代理", null, delegate { RunTrayAction("syncProxyNow"); });
            _trayLaunchProxyItem = (ToolStripMenuItem)menu.Items.Add("启动代理并同步", null, delegate { RunTrayAction("launchProxyAndSync"); });
            menu.Items.Add("死代理一键恢复直连", null, delegate { RunTrayAction("rescueDeadProxy"); });
            menu.Opening += delegate
            {
                _trayPauseItem.Text = _daemon.IsManualPaused ? "恢复自动重连" : "暂停自动重连";
                _trayLaunchProxyItem.Visible = !string.IsNullOrWhiteSpace(_daemon.GetConfig().ProxyClientPath);
            };
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("彻底退出 YeLink", null, delegate
            {
                _allowClose = true;
                Close();
            });

            _trayIcon = new NotifyIcon
            {
                Icon = Icon,
                Text = "YeLink · 校园宽带自动拨号",
                ContextMenuStrip = menu,
                Visible = _startHidden || _daemon.GetConfig().MinimizeToTray
            };
            _trayIcon.DoubleClick += delegate { BringToForeground(); };
            _trayIcon.BalloonTipClicked += delegate { BringToForeground(); };
        }

        private void RunTrayAction(string action)
        {
            if (action == "getSnapshot")
            {
                PushSnapshotToUi(true);
                return;
            }
            string exePath = Application.ExecutablePath;
            StartRpc(new RpcRequest { Action = action }, exePath).ContinueWith(t =>
            {
                if (IsDisposed) return;
                if (t.IsFaulted)
                {
                    string error = t.Exception.GetBaseException().Message;
                    AppLogger.Error(error);
                    ShowBalloonSafe("YeLink 操作失败", error, true);
                }
                else
                {
                    var response = t.Result;
                    UpdateTrayAppearance(response.Snapshot);
                    ShowBalloonSafe(response.Ok ? "YeLink" : "YeLink 操作失败", response.Message, !response.Ok);
                }
                PushSnapshotToUi(true);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        internal static string GetTrayDialAction(AppSnapshot snap, out string label, out string tone)
        {
            bool queryFailed = snap.RasStatus != null && snap.RasStatus.QueryFailed;
            bool connected = snap.RasStatus != null && snap.RasStatus.Connected && !queryFailed;
            tone = queryFailed ? "warn" : null;
            if (snap.IsDialing) { label = "取消拨号"; return "disconnectNow"; }
            if (queryFailed) { label = "重新检测状态"; return "getSnapshot"; }
            label = connected ? "断开宽带" : "立即拨号";
            return connected ? "disconnectNow" : "dialNow";
        }

        private void UpdateTrayAppearance(AppSnapshot snap)
        {
            if (_trayIcon == null || snap == null || snap.SnapshotSeq < _lastTraySnapshotSeq) return;
            _lastTraySnapshotSeq = snap.SnapshotSeq;
            // 第一性原理：托盘可见性与关闭窗口缩进托盘保持唯一权威规则，绝不出现“图标亮着但点 × 彻底退出”
            bool shouldShowTray = _startHidden || !Visible || (snap.Config != null && snap.Config.MinimizeToTray);
            _trayIcon.Visible = shouldShowTray;

            string tone;
            string tip;
            bool proxySyncOn = snap.Config != null && snap.Config.ProxySyncEnabled;
            bool deadProxy = snap.ProxyDiag != null && snap.ProxyDiag.ProxyAllRoutesFailed;
            bool directResidual = !proxySyncOn && snap.ProxyDiag != null && snap.ProxyDiag.PppoeProxyEnabled;
            bool syncMismatch = proxySyncOn && snap.ProxyDiag != null && !snap.ProxyDiag.IsSynced;
            bool hasMojibake = proxySyncOn && snap.ProxyDiag != null && snap.ProxyDiag.MojibakeEntries != null && snap.ProxyDiag.MojibakeEntries.Count > 0;

            bool connected = snap.RasStatus != null && snap.RasStatus.Connected && !snap.RasStatus.QueryFailed;
            string dialLabel, rasTone;
            _trayDialAction = GetTrayDialAction(snap, out dialLabel, out rasTone);
            _trayDialItem.Text = dialLabel;
            _trayPauseItem.Text = snap.ManualPauseActive ? "恢复自动重连" : "暂停自动重连";
            _trayStatusItem.Text = "状态：" + (snap.IsDialing ? "正在拨号…" :
                rasTone != null ? "RAS 状态不可读" : deadProxy ? "检测到死代理" : string.IsNullOrEmpty(snap.DaemonState) ?
                (connected ? "宽带在线" : "宽带未连接") : snap.DaemonState);

            if (rasTone != null)
            {
                tone = rasTone;
                tip = snap.IsDialing ? "YeLink · 正在拨号，RAS 状态不可读" : "YeLink · RAS 状态不可读，点击重新检测";
            }
            else if (deadProxy)
            {
                tone = "warn";
                tip = "检测到死代理，右键托盘恢复直连或双击打开主界面";
            }
            else if (!connected)
            {
                tone = "error";
                tip = snap.CredentialSourceMissing ? "YeLink · 凭据失效，请补录密码" : "YeLink · 宽带未连接";
            }
            else if (directResidual || syncMismatch || hasMojibake || snap.CredentialSourceMissing)
            {
                tone = "warn";
                tip = "YeLink · 宽带在线（有待处理提示）";
            }
            else
            {
                tone = "ok";
                tip = proxySyncOn ? "YeLink · 宽带与代理链路正常" : "YeLink · 宽带本地直连正常";
            }

            _trayIcon.Text = tip;
            if (tone != _lastTrayTone)
            {
                _lastTrayTone = tone;
                Color c = tone == "ok"
                    ? Color.FromArgb(50, 173, 230)
                    : (tone == "warn" ? Color.FromArgb(217, 119, 6) : Color.FromArgb(220, 38, 38));
                IntPtr oldHandle = _trayIconHandle;
                _trayIcon.Icon = CreateTintedIcon(c, out _trayIconHandle);
                if (oldHandle != IntPtr.Zero) { try { DestroyIcon(oldHandle); } catch { } }
            }
        }

        private async void SetupWebView()
        {
            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(245, 245, 247)
            };
            Controls.Add(_webView);

            try
            {
                Directory.CreateDirectory(AppMeta.WebViewDataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, AppMeta.WebViewDataDir);
                await _webView.EnsureCoreWebView2Async(env);

                string uiDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui");
                if (!Directory.Exists(uiDir))
                {
                    MessageBox.Show("找不到前端资源目录：" + uiDir, "YeLink", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.Settings.IsZoomControlEnabled = false;
                _webView.CoreWebView2.Settings.AreHostObjectsAllowed = false;

                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "yelink.local",
                    uiDir,
                    CoreWebView2HostResourceAccessKind.Allow);

                _webView.CoreWebView2.NavigationStarting += OnWebNavigationStarting;
                _webView.CoreWebView2.NewWindowRequested += delegate(object s, CoreWebView2NewWindowRequestedEventArgs ev)
                {
                    ev.Handled = true;
                    AppLogger.Warn("已拦截 WebView2 新窗口弹出请求：" + ev.Uri);
                };
                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                _webView.CoreWebView2.NavigationCompleted += delegate
                {
                    _webReady = true;
                    PushSnapshotToUi(true);
                };

                _webView.CoreWebView2.Navigate("https://yelink.local/index.html?v=" + AppMeta.Version);
            }
            catch (Exception ex)
            {
                AppLogger.Error("WebView2 初始化失败：" + ex.Message);
                var ans = MessageBox.Show(
                    "未能初始化 Microsoft Edge WebView2 组件（Windows 10 部分精简系统可能未预装）。\r\n\r\n" +
                    "是否立即打开微软官方 WebView2 Runtime 下载页？安装后重开 YeLink 即可使用。\r\n\r\n详情：" + ex.Message,
                    "YeLink 需要 WebView2 组件",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (ans == DialogResult.Yes)
                {
                    try { Process.Start("https://developer.microsoft.com/zh-cn/microsoft-edge/webview2/"); } catch { }
                }
            }
        }

        private void PushSnapshotToUi(bool forceFresh)
        {
            bool canPost = _webReady && Visible && WindowState != FormWindowState.Minimized;
            if (!canPost && !_trayIcon.Visible) return;
            string exePath = Application.ExecutablePath;
            Task.Factory.StartNew(() => _daemon.BuildSnapshot(exePath, forceFresh, forceFresh)).ContinueWith(t =>
            {
                if (IsDisposed) return;
                if (t.IsFaulted)
                {
                    AppLogger.Warn("刷新状态失败：" + t.Exception.GetBaseException().Message);
                    return;
                }
                UpdateTrayAppearance(t.Result);
                if (!_webReady || !Visible || WindowState == FormWindowState.Minimized || _webView.CoreWebView2 == null) return;
                var resp = new RpcResponse { Id = "push", Ok = true, Message = "", Snapshot = t.Result };
                string json = JsonHelper.Serialize(resp);
                try { _webView.CoreWebView2.PostWebMessageAsJson(json); } catch { }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private static bool IsTrustedUiOrigin(string uriText)
        {
            if (string.IsNullOrWhiteSpace(uriText)) return false;
            Uri parsed;
            if (!Uri.TryCreate(uriText, UriKind.Absolute, out parsed)) return false;
            return string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(parsed.Host, "yelink.local", StringComparison.OrdinalIgnoreCase);
        }

        private void OnWebNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (!IsTrustedUiOrigin(e.Uri))
            {
                e.Cancel = true;
                AppLogger.Warn("已拦截非白名单 WebView2 导航请求：" + (e.Uri ?? ""));
            }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            // F-17：严格校验 WebMessage 来源，仅允许本地虚拟主机 https://yelink.local
            if (!IsTrustedUiOrigin(e.Source))
            {
                AppLogger.Warn("已拦截非授权来源的 WebView2 RPC 消息：" + (e.Source ?? ""));
                return;
            }

            RpcRequest req;
            try
            {
                req = JsonHelper.Deserialize<RpcRequest>(e.WebMessageAsJson);
            }
            catch
            {
                return;
            }
            if (req == null || string.IsNullOrEmpty(req.Action)) return;

            string exePath = Application.ExecutablePath;
            StartRpc(req, exePath).ContinueWith(t =>
            {
                if (IsDisposed || !_webReady) return;
                PostRpcResponse(req, exePath, t);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private Task<RpcResponse> StartRpc(RpcRequest req, string exePath)
        {
            if (req.Action == "getOperationStatus")
                return Task.FromResult(_rpc.GetStatus(req.Id, req.Payload == null ? null : req.Payload.OperationId));

            var groups = RpcLifecycleGuard.ConflictGroups(req.Action);
            var existing = _rpc.Begin(req, groups);
            if (existing != null) return Task.FromResult(existing);

            // The file picker stays on the UI thread, after the operation has been reserved.
            if (req.Action == "pickProxyClient")
            {
                string picked = null;
                try
                {
                    using (var dlg = new OpenFileDialog())
                    {
                        dlg.Title = "选择你的代理客户端主程序（如 Clash Verge / v2rayN）";
                        dlg.Filter = "可执行程序 (*.exe)|*.exe";
                        if (dlg.ShowDialog(this) == DialogResult.OK)
                        {
                            picked = dlg.FileName;
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("打开代理客户端选择框失败：" + ex.Message);
                }

                if (req.Payload == null) req.Payload = new RpcPayload();
                req.Payload.ProxyClientPath = picked ?? "";
            }

            return Task.Run(() => _rpc.Execute(req, groups, delegate
            {
                try { return HandleRpc(req, exePath); }
                catch (Exception ex)
                {
                    if (groups.Length == 0) throw;
                    var failure = new RpcResponse { Ok = false, Message = ex.Message };
                    try { failure.Snapshot = _daemon.BuildSnapshot(exePath, false); }
                    catch (Exception snapshotError) { AppLogger.Warn("无法刷新操作后的状态：" + snapshotError.Message); }
                    return failure;
                }
            }));
        }

        private void PostRpcResponse(RpcRequest req, string exePath, Task<RpcResponse> t)
        {
            RpcResponse resp;
            if (t.IsFaulted)
            {
                Exception ex = t.Exception != null ? t.Exception.GetBaseException() : new Exception("操作失败");
                resp = new RpcResponse
                {
                    Id = req.Id,
                    Ok = false,
                    Message = ex.Message,
                    Snapshot = _daemon.BuildSnapshot(exePath, false)
                };
            }
            else
            {
                resp = t.Result;
            }

            // F-15：剪贴板操作在 UI 线程续体直接完成，不阻塞线程池线程
            if (req.Action == "copyDiagnosticCard" && resp != null && resp.Ok && !string.IsNullOrEmpty(resp.Text))
            {
                try
                {
                    Clipboard.SetText(resp.Text);
                }
                catch (Exception clipEx)
                {
                    AppLogger.Warn("写入系统剪贴板失败：" + clipEx.Message);
                    resp.Ok = false;
                    resp.Message = "已生成诊断卡，但写入剪贴板失败：" + clipEx.Message;
                }
            }

            if (resp != null && resp.Snapshot != null)
            {
                UpdateTrayAppearance(resp.Snapshot);
            }
            try { _webView.CoreWebView2.PostWebMessageAsJson(JsonHelper.Serialize(resp)); } catch { }
        }

        private RpcResponse HandleRpc(RpcRequest req, string exePath)
        {
            var p = req.Payload ?? new RpcPayload();
            string msg = "操作完成";
            string needPwdUser = "";
            bool forceRefreshAutostart = false;
            List<BackupEntryInfo> backups = null;
            var cfg = _daemon.GetConfig(); // 深拷贝，校验全部通过后才提交 UpdateConfig

            switch (req.Action)
            {
                case "getSnapshot":
                    return new RpcResponse { Id = req.Id, Ok = true, Snapshot = _daemon.BuildSnapshot(exePath, true, true) };

                case "saveSettings":
                    bool savedNewCred = false;
                    string rasCredWarn = "";
                    cfg = _daemon.UpdateConfig(latest =>
                    {
                        string oldConn = latest.ConnectionName;
                        bool editsCredential = p.Username != null || p.Password != null;
                        if (editsCredential)
                        {
                            RpcLifecycleGuard.RequireCredentialTarget(p.CredentialConnectionName, oldConn);
                            if (!string.IsNullOrWhiteSpace(p.ConnectionName))
                                RpcLifecycleGuard.RequireCredentialTarget(p.CredentialConnectionName, p.ConnectionName.Trim());
                        }
                        if (!string.IsNullOrWhiteSpace(p.ConnectionName))
                        {
                            latest.ConnectionName = p.ConnectionName.Trim();
                            if (!string.Equals(oldConn, latest.ConnectionName, StringComparison.OrdinalIgnoreCase))
                            {
                                // 切换连接时重新校准来源依赖，不把旧连接的依赖标签错误挂在新连接上
                                latest.CredentialSourceEntry = "";
                            }
                        }
                        if (p.QuietHoursEnabled.HasValue) latest.QuietHoursEnabled = p.QuietHoursEnabled.Value;
                        if (p.QuietHoursStart != null) latest.QuietHoursStart = p.QuietHoursStart;
                        if (p.QuietHoursEnd != null) latest.QuietHoursEnd = p.QuietHoursEnd;
                        if (p.AutoReset691AfterQuietHours.HasValue) latest.AutoReset691AfterQuietHours = p.AutoReset691AfterQuietHours.Value;
                        if (p.AutoDialEnabled.HasValue) latest.AutoDialEnabled = p.AutoDialEnabled.Value;
                        if (p.ProxySyncEnabled.HasValue) latest.ProxySyncEnabled = p.ProxySyncEnabled.Value;
                        if (p.PhysicalAdapterName != null) latest.PhysicalAdapterName = p.PhysicalAdapterName.Trim();
                        if (p.SkipWhenOtherPhysicalInternet.HasValue) latest.SkipWhenOtherPhysicalInternet = p.SkipWhenOtherPhysicalInternet.Value;
                        if (p.AutostartDelaySeconds.HasValue) latest.AutostartDelaySeconds = p.AutostartDelaySeconds.Value;
                        if (!string.IsNullOrWhiteSpace(p.BootMode)) latest.BootMode = (p.BootMode == "daemon") ? "daemon" : "oneshot";
                        if (p.MinimizeToTray.HasValue) latest.MinimizeToTray = p.MinimizeToTray.Value;
                        if (p.AutoRescueDeadProxy.HasValue) latest.AutoRescueDeadProxy = p.AutoRescueDeadProxy.Value;
                        if (p.ClearProxyClient.HasValue && p.ClearProxyClient.Value) latest.ProxyClientPath = "";
                        else if (p.ProxyClientPath != null) latest.ProxyClientPath = p.ProxyClientPath.Trim();

                        if (editsCredential)
                        {
                            string u = (p.Username ?? "").Trim();
                            string pass = p.Password ?? "";
                            if (string.IsNullOrWhiteSpace(u))
                            {
                                throw new InvalidOperationException("宽带账号不能为空；若想删除已保存凭据请点击「清除凭据」。");
                            }
                            if (!string.IsNullOrEmpty(pass))
                            {
                                CredentialService.SaveForConnection(latest.ConnectionName, u, pass);
                                int rasErr;
                                bool rasOk = RasEngine.SetWindowsSavedCredential(latest.ConnectionName, u, pass, out rasErr);
                                if (rasOk) rasCredWarn = "（Windows 系统拨号凭据同步成功）";
                                else
                                {
                                    string detail = RasEngine.DescribeCredentialWriteError(rasErr);
                                    AppLogger.Warn("DPAPI 独立凭据已保存，但同步写入 Windows RAS 凭据失败：" + detail);
                                    rasCredWarn = "（Windows 系统拨号凭据同步失败：" + detail + "）";
                                }
                                latest.UseWindowsSavedCredential = false;
                                latest.CredentialSourceEntry = "";
                                savedNewCred = true;
                            }
                            else
                            {
                                var existingRes = CredentialService.LoadForConnectionDetailed(latest.ConnectionName);
                                if (existingRes.Status == CredentialReadStatus.Unreadable)
                                {
                                    throw new InvalidOperationException(existingRes.ErrorMessage);
                                }
                                var existing = existingRes.Record;
                                if (existing != null && string.Equals(existing.Username, u, StringComparison.OrdinalIgnoreCase))
                                {
                                    CredentialService.SaveForConnection(latest.ConnectionName, u, existing.Password);
                                    latest.UseWindowsSavedCredential = false;
                                    latest.CredentialSourceEntry = "";
                                    savedNewCred = true;
                                }
                                else
                                {
                                    throw new InvalidOperationException("首次保存、更换账号或将系统托管凭据转为独立凭据时，请输入一次宽带密码。");
                                }
                            }
                        }

                        if (p.AutostartEnabled.HasValue && p.AutostartEnabled.Value)
                        {
                            if (!_daemon.HasEffectiveCredential(latest))
                                throw new InvalidOperationException("请先保存宽带账号密码或一键读取凭据，再开启开机直连。");
                        }
                    });

                    string policyNote = "";
                    if (p.ProxySyncEnabled.HasValue && !string.IsNullOrWhiteSpace(cfg.ConnectionName))
                    {
                        string policyMsg;
                        ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                        if (!string.IsNullOrWhiteSpace(policyMsg)) policyNote = " " + policyMsg;
                    }

                    if (p.AutostartEnabled.HasValue)
                    {
                        if (p.AutostartEnabled.Value)
                            AutostartService.Install(exePath, cfg.AutostartDelaySeconds, cfg.BootMode);
                        else
                            AutostartService.Uninstall();
                        forceRefreshAutostart = true;
                    }
                    else if (p.AutostartDelaySeconds.HasValue || !string.IsNullOrWhiteSpace(p.BootMode))
                    {
                        string autoDetail;
                        if (AutostartService.IsInstalled(out autoDetail))
                        {
                            AutostartService.Install(exePath, cfg.AutostartDelaySeconds, cfg.BootMode);
                            forceRefreshAutostart = true;
                        }
                    }

                    msg = savedNewCred
                        ? ("已为「" + cfg.ConnectionName + "」独立加密保存账号密码（已与旧连接彻底解耦）。" + rasCredWarn)
                        : ((p.ClearProxyClient.HasValue && p.ClearProxyClient.Value) ? "已取消关联代理客户端。" : ("设置已保存并生效。" + policyNote).Trim());
                    break;

                case "clearCredential":
                    cfg = _daemon.UpdateConfig(latest =>
                    {
                        RpcLifecycleGuard.RequireCredentialTarget(p.CredentialConnectionName, latest.ConnectionName);
                        CredentialService.DeleteForConnection(latest.ConnectionName);
                        latest.UseWindowsSavedCredential = false;
                        latest.CredentialSourceEntry = "";
                    });
                    msg = "已清除宽带「" + cfg.ConnectionName + "」在 YeLink 中保存的凭据。";
                    break;

                case "fixAutostartPath":
                    AutostartService.Install(exePath, cfg.AutostartDelaySeconds, cfg.BootMode);
                    forceRefreshAutostart = true;
                    msg = "已将开机自启计划任务更新为当前程序路径。";
                    break;

                case "importSystemCredential":
                    if (!string.IsNullOrWhiteSpace(p.CredentialConnectionName))
                        RpcLifecycleGuard.RequireCredentialTarget(p.CredentialConnectionName, cfg.ConnectionName);
                    msg = _daemon.ImportWindowsSavedCredential(cfg.ConnectionName, out needPwdUser);
                    break;

                case "createBroadband":
                    string newName = string.IsNullOrWhiteSpace(p.TargetConnection) ? "Broadband" : p.TargetConnection.Trim();
                    RasEngine.CreateStandardBroadbandEntry(newName);
                    _daemon.UpdateConfig(latest =>
                    {
                        latest.ConnectionName = newName;
                        latest.UseWindowsSavedCredential = false;
                        latest.CredentialSourceEntry = "";
                    });
                    msg = "已新建独立英文宽带「" + newName + "」，请补填一次账号密码保存即可拨号。";
                    break;

                case "deleteConnection":
                    msg = _daemon.SafeDeleteConnection(p.ConnectionName);
                    break;

                case "rescueDeadProxy":
                    bool rescueAllOk;
                    string rescueMsg = ProxyRepairService.ResetToDirectRescue(cfg.ConnectionName, out rescueAllOk);
                    return new RpcResponse
                    {
                        Id = req.Id,
                        Ok = rescueAllOk,
                        Message = rescueMsg,
                        Snapshot = _daemon.BuildSnapshot(exePath, false, true)
                    };

                case "switchPppoeNow":
                    msg = _daemon.SwitchFromOldPppoeAndDial();
                    break;

                case "probeConnectivity":
                    var probe = ProxyRepairService.RunConnectivityProbe(cfg);
                    return new RpcResponse
                    {
                        Id = req.Id,
                        Ok = true,
                        Message = probe.ProxySyncWarning ? "实测完成（注意：宽带代理未同步）。" : "出口实测完成。",
                        Snapshot = _daemon.BuildSnapshot(exePath, false),
                        Probe = probe
                    };

                case "copyDiagnosticCard":
                    string card = _daemon.BuildMaskedDiagnosticReport(exePath);
                    return new RpcResponse
                    {
                        Id = req.Id,
                        Ok = true,
                        Message = "已复制脱敏诊断摘要到剪贴板，可直接发给朋友排查。",
                        Snapshot = _daemon.BuildSnapshot(exePath, false),
                        Text = card
                    };

                case "createDesktopSyncShortcut":
                    CreateDesktopSyncShortcut();
                    msg = "已在桌面创建「YeLink 同步代理」快捷方式（双击静默同步并保持代理模式）。";
                    break;

                case "pickProxyClient":
                    string picked = (p.ProxyClientPath ?? "").Trim();
                    if (string.IsNullOrEmpty(picked))
                    {
                        msg = "";
                    }
                    else
                    {
                        _daemon.UpdateConfig(latest => latest.ProxyClientPath = picked);
                        msg = "已关联代理客户端：" + Path.GetFileName(picked);
                    }
                    break;

                case "launchProxyAndSync":
                    if (string.IsNullOrWhiteSpace(cfg.ProxyClientPath) || !File.Exists(cfg.ProxyClientPath))
                        throw new InvalidOperationException("请先在「设置 → 高级工具」关联你的代理客户端主程序。");
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = cfg.ProxyClientPath,
                        WorkingDirectory = Path.GetDirectoryName(cfg.ProxyClientPath),
                        UseShellExecute = true
                    });
                    // 最多等待 15 秒（每 500ms 轮询），一旦检测到有效系统代理或 PAC 开始监听立刻退出等待
                    bool proxyReady = false;
                    for (int waitIdx = 0; waitIdx < 30; waitIdx++)
                    {
                        System.Threading.Thread.Sleep(500);
                        var dCheck = ProxyRepairService.Diagnose(cfg.ConnectionName);
                        if (dCheck.HasEffectiveSystemProxy && dCheck.ProxyPortListening)
                        {
                            proxyReady = true;
                            break;
                        }
                    }
                    if (!proxyReady)
                    {
                        msg = "已启动 " + Path.GetFileName(cfg.ProxyClientPath) + "，但 15 秒内未检测到系统代理开启；请在客户端开启系统代理后点「同步到宽带」。";
                    }
                    else
                    {
                        string sMsg;
                        bool sCfgChanged;
                        ProxyRepairService.SyncProxyIntent(cfg, true, out sMsg, out sCfgChanged);
                        if (sCfgChanged) _daemon.ReloadConfigFromDisk();
                        msg = "已启动 " + Path.GetFileName(cfg.ProxyClientPath) + "：" + sMsg;
                    }
                    break;

                case "dialNow":
                    msg = _daemon.DialNowManual();
                    break;

                case "disconnectNow":
                    msg = _daemon.DisconnectManual();
                    break;

                case "ensureDirectNow":
                    string dirMsg;
                    if (!ProxyRepairService.EnsureDirectForConnection(cfg.ConnectionName, out dirMsg))
                        throw new InvalidOperationException(dirMsg);
                    msg = dirMsg;
                    break;

                case "syncProxyNow":
                    string syncDetail;
                    bool syncCfgChanged;
                    if (!ProxyRepairService.SyncProxyIntent(cfg, true, out syncDetail, out syncCfgChanged))
                        throw new InvalidOperationException(syncDetail);
                    if (syncCfgChanged) _daemon.ReloadConfigFromDisk();
                    msg = syncDetail;
                    break;

                case "cleanMojibake":
                    string bakDir;
                    bool includeOrphan = p.IncludeOrphanNonAscii.HasValue && p.IncludeOrphanNonAscii.Value;
                    int cnt = ProxyRepairService.CleanMojibakeEntries(out bakDir, includeOrphan);
                    if (string.IsNullOrEmpty(bakDir))
                    {
                        msg = "当前无法可靠读取系统电话簿或条目为空，为防误删正常中文连接已跳过清理。";
                    }
                    else
                    {
                        msg = cnt > 0
                            ? "已完整备份注册表并清理 " + cnt + " 条异常项。"
                            : "未发现需要清理的乱码残留项（已保留一份当前备份）。";
                    }
                    break;

                case "migrateToEnglish":
                    string src = p.SourceConnection;
                    if (string.IsNullOrWhiteSpace(src))
                    {
                        var firstCn = RasEngine.ListPhonebookEntries().Find(e => e.IsPppoe && e.HasNonAscii);
                        src = firstCn != null ? firstCn.Name : cfg.ConnectionName;
                    }
                    string dst = string.IsNullOrWhiteSpace(p.TargetConnection) ? "Broadband" : p.TargetConnection.Trim();
                    bool needPwd;
                    string detUser;
                    msg = ProxyRepairService.MigrateChineseToEnglish(src, dst, cfg, out needPwd, out detUser);
                    _daemon.ReloadConfigFromDisk();
                    if (needPwd) needPwdUser = detUser ?? "";
                    break;

                case "listBackups":
                    return new RpcResponse { Id = req.Id, Ok = true, Backups = BackupStore.ListBackups() };

                case "createManualBackup":
                    bool includePhonebook = File.Exists(RasEngine.ResolvePhonebookPath(cfg.ConnectionName));
                    ProxyRepairService.CreateBackupSnapshot(includePhonebook, "手动快照");
                    backups = BackupStore.ListBackups();
                    msg = "已创建手动备份。";
                    break;

                case "restoreBackup":
                    msg = ProxyRepairService.RestoreBackupById(p.BackupId, p.RestoreKind ?? "latest");
                    _daemon.ReloadConfigFromDisk();
                    _daemon.InvalidateSnapshotCaches();
                    backups = BackupStore.ListBackups();
                    break;

                case "resetAuthLockout":
                    _daemon.ResetAuthLockoutAndWake();
                    msg = "已解除 691 暂停，正在重新检测拨号条件。";
                    break;

                case "resetBoundAdapterToAuto":
                    _daemon.UpdateConfig(latest => latest.PhysicalAdapterName = "");
                    NetworkService.InvalidateAdapterCache();
                    msg = "已恢复自动选择有线网卡。";
                    break;

                case "toggleDaemonPause":
                    bool paused = _daemon.SetManualPause(p.Paused ?? !_daemon.IsManualPaused);
                    msg = paused ? "已暂停自动重连" : "已恢复自动重连";
                    break;

                case "dismissAutoRepairedNotice":
                    _daemon.ClearAutoRepairedNotice();
                    msg = "";
                    break;

                case "setTheme":
                    _daemon.UpdateConfig(latest => latest.Theme = (p.Theme == "dark") ? "dark" : "light");
                    BeginInvoke(new Action(delegate { ApplyNativeTheme(_daemon.GetConfig().Theme == "dark"); }));
                    msg = "";
                    break;

                case "openDialSettings":
                    Process.Start("ms-settings:network-dialup");
                    msg = "已打开 Windows 拨号设置。";
                    break;

                case "openDataFolder":
                    Process.Start("explorer.exe", AppMeta.DataDir);
                    msg = "已打开配置与备份目录。";
                    break;

                case "resetAppConfig":
                    try { ProxyRepairService.CreateBackupFolder(); }
                    catch (Exception bEx) { AppLogger.Warn("重置前创建备份失败：" + bEx.Message); }
                    CredentialService.DeleteAll();
                    try { AutostartService.Uninstall(); }
                    catch (Exception uEx) { AppLogger.Warn("重置时取消开机自启任务未完全成功：" + uEx.Message); }
                    var freshCfg = YeLinkConfig.CreateDefault();
                    var availPppoe = RasEngine.ListPhonebookEntries().FindAll(e => e.IsPppoe);
                    if (availPppoe.Count > 0)
                    {
                        var asciiPick = availPppoe.Find(e => !e.HasNonAscii);
                        freshCfg.ConnectionName = (asciiPick ?? availPppoe[0]).Name;
                    }
                    _daemon.ResetConfig(freshCfg);
                    forceRefreshAutostart = true;
                    AppLogger.Info("用户执行了一键重置软件配置（已保留系统宽带连接与历史备份）。");
                    msg = "已重置 YeLink 自身配置与已存凭据（未删除系统宽带和备份），请重新绑定账号。";
                    break;

                case "quitApp":
                    BeginInvoke(new Action(delegate { _allowClose = true; Close(); }));
                    msg = "正在退出…";
                    break;

                default:
                    throw new InvalidOperationException("未知指令：" + req.Action);
            }

            return new RpcResponse
            {
                Id = req.Id,
                Ok = true,
                Message = msg,
                Snapshot = _daemon.BuildSnapshot(exePath, forceRefreshAutostart, true),
                Backups = backups,
                NeedPasswordUser = needPwdUser
            };
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // #7：托盘可见性与关闭缩进托盘保持同一规则（--background 启动的常驻守护同样不因点 × 静默死亡）
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing && (_startHidden || _daemon.GetConfig().MinimizeToTray))
            {
                e.Cancel = true;
                if (_trayIcon != null) _trayIcon.Visible = true;
                Hide();
                ShowBalloonSafe("YeLink 仍在后台守护", "已最小化到右下角托盘，双击图标可重新打开，右键可彻底退出。", false);
                return;
            }
            if (_refreshTimer != null) _refreshTimer.Stop();
            if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
            if (_appIconHandle != IntPtr.Zero) { try { DestroyIcon(_appIconHandle); } catch { } _appIconHandle = IntPtr.Zero; }
            if (_trayIconHandle != IntPtr.Zero) { try { DestroyIcon(_trayIconHandle); } catch { } _trayIconHandle = IntPtr.Zero; }
            base.OnFormClosing(e);
        }

        private static void CreateDesktopSyncShortcut()
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string lnkPath = Path.Combine(desktop, "YeLink 同步代理.lnk");
            string exe = Application.ExecutablePath;
            string workDir = Path.GetDirectoryName(exe);

            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            Type scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { exe });
            scType.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { "--sync-once" });
            scType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
            scType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { "静默同步 Windows 系统代理到宽带连接（不挂托盘）" });
            scType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
            AppLogger.Info("已创建桌面快捷方式：" + lnkPath);
        }

        private void ApplyNativeTheme(bool isDark)
        {
            try
            {
                Color bg = isDark ? Color.FromArgb(13, 13, 15) : Color.FromArgb(245, 245, 247);
                BackColor = bg;
                if (_webView != null) _webView.DefaultBackgroundColor = bg;
                if (IsHandleCreated)
                {
                    int val = isDark ? 1 : 0;
                    DwmSetWindowAttribute(Handle, 20, ref val, sizeof(int));
                }
            }
            catch
            {
            }
        }

        private Icon CreateAppIcon()
        {
            try
            {
                Icon embedded = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (embedded != null) return embedded;
            }
            catch
            {
            }
            return CreateTintedIcon(Color.FromArgb(50, 173, 230), out _appIconHandle);
        }

        private static Icon CreateTintedIcon(Color color, out IntPtr handle)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(color))
                {
                    g.FillEllipse(bg, 1, 1, 30, 30);
                }
                using (var pen = new Pen(Color.White, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawArc(pen, 7, 10, 12, 12, 130, 220);
                    g.DrawArc(pen, 13, 10, 12, 12, -50, 220);
                }
                handle = bmp.GetHicon();
                return Icon.FromHandle(handle);
            }
        }
    }
}
