using System;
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
        private readonly bool _startHidden;
        private WebView2 _webView;
        private NotifyIcon _trayIcon;
        private bool _allowClose;
        private bool _webReady;
        private Timer _refreshTimer;

        public MainForm(DaemonCoordinator daemon, bool startHidden)
        {
            _daemon = daemon;
            _startHidden = startHidden;

            Text = "YeLink";
            ClientSize = new Size(880, 620);
            MinimumSize = new Size(800, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(246, 244, 239);
            Icon = CreateAppIcon();

            SetupTrayIcon();
            SetupWebView();
            ApplyNativeTheme(_daemon.GetConfig().Theme == "dark");

            _daemon.StateChanged += delegate
            {
                if (!IsDisposed && _webReady)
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
                if (Visible && WindowState != FormWindowState.Minimized && _webReady)
                {
                    PushSnapshotToUi(false);
                }
            };
            _refreshTimer.Start();

            // 后台自动修复指向旧版本目录的开机计划任务与桌面快捷方式，防止多版本并存串起旧程序
            string curExe = Application.ExecutablePath;
            Task.Factory.StartNew(() =>
            {
                if (AutostartService.AutoRepairStaleBindings(curExe, _daemon.GetConfig()))
                {
                    ShowBalloonSafe("YeLink 已自动更新启动路径", "检测到旧目录开机自启或桌面快捷方式，已更新为当前版本并保留旧备份。", false);
                    if (!IsDisposed && _webReady)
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
            menu.Items.Add("打开 YeLink 主界面", null, delegate { BringToForeground(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("立即拨号", null, delegate
            {
                Task.Factory.StartNew(() =>
                {
                    try
                    {
                        string msg = _daemon.DialNowManual();
                        ShowBalloonSafe("YeLink 拨号成功", msg, false);
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error(ex.Message);
                        ShowBalloonSafe("YeLink 拨号失败", ex.Message, true);
                    }
                });
            });
            menu.Items.Add("立即同步宽带代理", null, delegate
            {
                Task.Factory.StartNew(() =>
                {
                    var cfg = _daemon.GetConfig();
                    string msg;
                    bool cfgChanged;
                    bool ok = ProxyRepairService.SyncProxyIntent(cfg, true, out msg, out cfgChanged);
                    if (cfgChanged) _daemon.ReloadConfigFromDisk();
                    ShowBalloonSafe(ok ? "YeLink 代理同步" : "YeLink 代理同步失败", msg, !ok);
                });
            });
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
        }

        private void UpdateTrayAppearance(AppSnapshot snap)
        {
            if (_trayIcon == null || snap == null) return;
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

            if (snap.RasStatus == null || !snap.RasStatus.Connected)
            {
                tone = "error";
                tip = snap.CredentialSourceMissing ? "YeLink · 凭据失效，请补录密码" : "YeLink · 宽带未连接";
            }
            else if (deadProxy || directResidual || syncMismatch || hasMojibake || snap.CredentialSourceMissing)
            {
                tone = "warn";
                tip = deadProxy ? "YeLink · 检测到死代理，点击恢复直连" : "YeLink · 宽带在线（有待处理提示）";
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
                    ? Color.FromArgb(13, 122, 111)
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
                DefaultBackgroundColor = Color.FromArgb(246, 244, 239)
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

        private void PushSnapshotToUi(bool forceRefreshAutostart)
        {
            if (!_webReady || _webView == null || _webView.CoreWebView2 == null) return;
            string exePath = Application.ExecutablePath;
            Task.Factory.StartNew(() => _daemon.BuildSnapshot(exePath, forceRefreshAutostart)).ContinueWith(t =>
            {
                if (t.IsFaulted || IsDisposed || !_webReady) return;
                UpdateTrayAppearance(t.Result);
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

            // F-15：需要在 UI 线程弹出的文件选择器直接在当前 UI 线程执行，彻底消除线程池同步 Invoke 死锁与 Dispose 崩溃隐患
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

            string exePath = Application.ExecutablePath;
            Task.Factory.StartNew(() => HandleRpc(req, exePath)).ContinueWith(t =>
            {
                if (IsDisposed || !_webReady) return;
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
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private RpcResponse HandleRpc(RpcRequest req, string exePath)
        {
            var p = req.Payload ?? new RpcPayload();
            string msg = "操作完成";
            string needPwdUser = "";
            bool forceRefreshAutostart = false;
            var cfg = _daemon.GetConfig(); // 深拷贝，校验全部通过后才提交 UpdateConfig

            switch (req.Action)
            {
                case "getSnapshot":
                    msg = "";
                    forceRefreshAutostart = true;
                    break;

                case "saveSettings":
                    bool savedNewCred = false;
                    string rasCredWarn = "";
                    cfg = _daemon.UpdateConfig(latest =>
                    {
                        string oldConn = latest.ConnectionName;
                        if (!string.IsNullOrWhiteSpace(p.ConnectionName))
                        {
                            latest.ConnectionName = p.ConnectionName.Trim();
                            if (!string.Equals(oldConn, latest.ConnectionName, StringComparison.OrdinalIgnoreCase))
                            {
                                // 切换连接时重新校准来源依赖，不把旧连接的依赖标签错误挂在新连接上
                                latest.CredentialSourceEntry = "";
                            }
                        }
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

                        if (p.Username != null || p.Password != null)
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
                                    AppLogger.Warn("DPAPI 独立凭据已保存，但同步写入 Windows RAS 凭据失败（错误 " + rasErr + "）。");
                                    rasCredWarn = "（提示：Windows 系统拨号面板凭据同步失败，错误码 " + rasErr + "，不影响 YeLink 自动拨号）";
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
                    CredentialService.DeleteForConnection(cfg.ConnectionName);
                    _daemon.UpdateConfig(latest =>
                    {
                        if (string.Equals(latest.ConnectionName, cfg.ConnectionName, StringComparison.OrdinalIgnoreCase))
                        {
                            latest.UseWindowsSavedCredential = false;
                            latest.CredentialSourceEntry = "";
                        }
                    });
                    msg = "已清除宽带「" + cfg.ConnectionName + "」在 YeLink 中保存的凭据。";
                    break;

                case "fixAutostartPath":
                    AutostartService.Install(exePath, cfg.AutostartDelaySeconds, cfg.BootMode);
                    forceRefreshAutostart = true;
                    msg = "已将开机自启计划任务更新为当前程序路径。";
                    break;

                case "importSystemCredential":
                    msg = _daemon.ImportWindowsSavedCredential(p.ConnectionName, out needPwdUser);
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
                        Snapshot = _daemon.BuildSnapshot(exePath, false)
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

                case "restoreBackup":
                    msg = ProxyRepairService.RestoreLatestBackup(string.IsNullOrWhiteSpace(p.RestoreKind) ? "latest" : p.RestoreKind);
                    _daemon.ReloadConfigFromDisk();
                    break;

                case "setTheme":
                    cfg = _daemon.UpdateConfig(latest => latest.Theme = (p.Theme == "dark") ? "dark" : "light");
                    BeginInvoke(new Action(delegate { ApplyNativeTheme(cfg.Theme == "dark"); }));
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
                Snapshot = _daemon.BuildSnapshot(exePath, forceRefreshAutostart),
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
                Color bg = isDark ? Color.FromArgb(17, 19, 22) : Color.FromArgb(246, 244, 239);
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
            return CreateTintedIcon(Color.FromArgb(0, 137, 102), out _appIconHandle);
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
