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
            ClientSize = new Size(880, 610);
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
                    try { BeginInvoke(new Action(PushSnapshotToUi)); } catch { }
                }
            };

            _refreshTimer = new Timer { Interval = 5000 };
            _refreshTimer.Tick += delegate
            {
                if (Visible && WindowState != FormWindowState.Minimized && _webReady)
                {
                    PushSnapshotToUi();
                }
            };
            _refreshTimer.Start();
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
            PushSnapshotToUi();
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
                    try { _daemon.DialNowManual(); }
                    catch (Exception ex) { AppLogger.Error(ex.Message); }
                });
            });
            menu.Items.Add("立即同步宽带代理", null, delegate
            {
                Task.Factory.StartNew(() =>
                {
                    string msg;
                    ProxyRepairService.SyncSystemProxyToPppoe(_daemon.GetConfig().ConnectionName, out msg);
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
                Visible = _startHidden || _daemon.GetConfig().MinimizeToTray || _daemon.GetConfig().BootMode == "daemon"
            };
            _trayIcon.DoubleClick += delegate { BringToForeground(); };
        }

        private void UpdateTrayAppearance(AppSnapshot snap)
        {
            if (_trayIcon == null || snap == null) return;
            bool shouldShowTray = _startHidden || !Visible || (snap.Config != null && (snap.Config.MinimizeToTray || snap.Config.BootMode == "daemon"));
            _trayIcon.Visible = shouldShowTray;

            string tone;
            string tip;
            bool proxySyncOn = snap.Config != null && snap.Config.ProxySyncEnabled;
            bool deadProxy = snap.ProxyDiag != null && snap.ProxyDiag.SystemProxyEnabled && !snap.ProxyDiag.ProxyPortListening;
            bool directResidual = !proxySyncOn && snap.ProxyDiag != null && snap.ProxyDiag.PppoeProxyEnabled;
            bool syncMismatch = proxySyncOn && snap.ProxyDiag != null && !snap.ProxyDiag.IsSynced;
            bool hasMojibake = proxySyncOn && snap.ProxyDiag != null && snap.ProxyDiag.MojibakeEntries != null && snap.ProxyDiag.MojibakeEntries.Count > 0;

            if (snap.RasStatus == null || !snap.RasStatus.Connected)
            {
                tone = "error";
                tip = "YeLink · 宽带未连接";
            }
            else if (deadProxy || directResidual || syncMismatch || hasMojibake)
            {
                tone = "warn";
                tip = deadProxy ? "YeLink · 检测到死代理，点击恢复直连" : "YeLink · 宽带在线（待修复代理设置）";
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

                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "yelink.local",
                    uiDir,
                    CoreWebView2HostResourceAccessKind.Allow);

                _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                _webView.CoreWebView2.NavigationCompleted += delegate
                {
                    _webReady = true;
                    PushSnapshotToUi();
                };

                _webView.CoreWebView2.Navigate("https://yelink.local/index.html");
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

        private void PushSnapshotToUi()
        {
            if (!_webReady || _webView == null || _webView.CoreWebView2 == null) return;
            Task.Factory.StartNew(() => _daemon.BuildSnapshot()).ContinueWith(t =>
            {
                if (t.IsFaulted || IsDisposed || !_webReady) return;
                UpdateTrayAppearance(t.Result);
                var resp = new RpcResponse { Id = "push", Ok = true, Message = "", Snapshot = t.Result };
                string json = JsonHelper.Serialize(resp);
                try { _webView.CoreWebView2.PostWebMessageAsJson(json); } catch { }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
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

            Task.Factory.StartNew(() => HandleRpc(req)).ContinueWith(t =>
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
                        Snapshot = _daemon.BuildSnapshot()
                    };
                }
                else
                {
                    resp = t.Result;
                }
                try { _webView.CoreWebView2.PostWebMessageAsJson(JsonHelper.Serialize(resp)); } catch { }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private RpcResponse HandleRpc(RpcRequest req)
        {
            var p = req.Payload ?? new RpcPayload();
            string msg = "操作完成";
            var cfg = _daemon.GetConfig();

            switch (req.Action)
            {
                case "getSnapshot":
                    msg = "";
                    break;

                case "saveSettings":
                    if (!string.IsNullOrWhiteSpace(p.ConnectionName)) cfg.ConnectionName = p.ConnectionName.Trim();
                    if (p.AutoDialEnabled.HasValue) cfg.AutoDialEnabled = p.AutoDialEnabled.Value;
                    if (p.ProxySyncEnabled.HasValue) cfg.ProxySyncEnabled = p.ProxySyncEnabled.Value;
                    if (p.PhysicalAdapterName != null) cfg.PhysicalAdapterName = p.PhysicalAdapterName.Trim();
                    if (p.SkipWhenOtherPhysicalInternet.HasValue) cfg.SkipWhenOtherPhysicalInternet = p.SkipWhenOtherPhysicalInternet.Value;
                    if (p.AutostartDelaySeconds.HasValue) cfg.AutostartDelaySeconds = p.AutostartDelaySeconds.Value;
                    if (!string.IsNullOrWhiteSpace(p.BootMode)) cfg.BootMode = (p.BootMode == "daemon") ? "daemon" : "oneshot";
                    if (p.MinimizeToTray.HasValue) cfg.MinimizeToTray = p.MinimizeToTray.Value;
                    if (p.AutoRescueDeadProxy.HasValue) cfg.AutoRescueDeadProxy = p.AutoRescueDeadProxy.Value;
                    if (p.ProxyClientPath != null) cfg.ProxyClientPath = p.ProxyClientPath.Trim();

                    if (!string.IsNullOrWhiteSpace(p.Username))
                    {
                        string pass = p.Password;
                        if (!string.IsNullOrEmpty(pass))
                        {
                            CredentialService.Save(p.Username.Trim(), pass);
                            cfg.UseWindowsSavedCredential = false;
                        }
                        else if (!cfg.UseWindowsSavedCredential)
                        {
                            var existing = CredentialService.Load();
                            if (existing != null && string.Equals(existing.Username, p.Username.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                CredentialService.Save(p.Username.Trim(), existing.Password);
                            }
                            else
                            {
                                throw new InvalidOperationException("首次保存或更换账号时请输入宽带密码，或点击「一键读取系统凭据」。");
                            }
                        }
                    }

                    _daemon.UpdateConfig(cfg);

                    if (p.ProxySyncEnabled.HasValue && !string.IsNullOrWhiteSpace(cfg.ConnectionName))
                    {
                        string policyMsg;
                        ProxyRepairService.ApplyPostDialNetworkPolicy(cfg, out policyMsg);
                    }

                    if (p.AutostartEnabled.HasValue)
                    {
                        if (p.AutostartEnabled.Value)
                        {
                            if (!_daemon.HasEffectiveCredential(cfg))
                                throw new InvalidOperationException("请先点击「一键读取」或填写并保存宽带账号密码，再开启开机直连。");
                            AutostartService.Install(Application.ExecutablePath, cfg.AutostartDelaySeconds, cfg.BootMode);
                        }
                        else
                        {
                            AutostartService.Uninstall();
                        }
                    }
                    else if (p.AutostartDelaySeconds.HasValue || !string.IsNullOrWhiteSpace(p.BootMode))
                    {
                        string autoDetail;
                        if (AutostartService.IsInstalled(out autoDetail))
                        {
                            AutostartService.Install(Application.ExecutablePath, cfg.AutostartDelaySeconds, cfg.BootMode);
                        }
                    }
                    msg = "设置已保存并生效。";
                    break;

                case "importSystemCredential":
                    msg = _daemon.ImportWindowsSavedCredential(p.ConnectionName);
                    break;

                case "createBroadband":
                    string newName = string.IsNullOrWhiteSpace(p.TargetConnection) ? "Broadband" : p.TargetConnection.Trim();
                    RasEngine.CreateStandardBroadbandEntry(newName);
                    cfg.ConnectionName = newName;
                    _daemon.UpdateConfig(cfg);
                    msg = "已新建纯英文宽带连接「" + newName + "」，填入账号密码即可拨号。";
                    break;

                case "rescueDeadProxy":
                    msg = ProxyRepairService.ResetToDirectRescue(cfg.ConnectionName);
                    break;

                case "switchPppoeNow":
                    msg = _daemon.SwitchFromOldPppoeAndDial();
                    break;

                case "probeConnectivity":
                    var probe = ProxyRepairService.RunConnectivityProbe(cfg.ConnectionName);
                    return new RpcResponse
                    {
                        Id = req.Id,
                        Ok = true,
                        Message = "出口实测完成。",
                        Snapshot = _daemon.BuildSnapshot(),
                        Probe = probe
                    };

                case "copyDiagnosticCard":
                    string card = _daemon.BuildMaskedDiagnosticReport();
                    Invoke(new Action(delegate
                    {
                        try { Clipboard.SetText(card); } catch { }
                    }));
                    return new RpcResponse
                    {
                        Id = req.Id,
                        Ok = true,
                        Message = "已复制脱敏诊断摘要到剪贴板，可直接发给朋友排查。",
                        Snapshot = _daemon.BuildSnapshot(),
                        Text = card
                    };

                case "createDesktopSyncShortcut":
                    CreateDesktopSyncShortcut();
                    msg = "已在桌面创建「YeLink 同步代理」快捷方式（双击 0.2 秒静默同步不挂托盘）。";
                    break;

                case "pickProxyClient":
                    string picked = null;
                    Invoke(new Action(delegate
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
                    }));
                    if (string.IsNullOrEmpty(picked))
                    {
                        msg = "";
                    }
                    else
                    {
                        cfg.ProxyClientPath = picked;
                        _daemon.UpdateConfig(cfg);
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
                    // 最多等待 6 秒直到代理客户端开启系统代理且端口开始监听
                    for (int waitIdx = 0; waitIdx < 12; waitIdx++)
                    {
                        System.Threading.Thread.Sleep(500);
                        var dCheck = ProxyRepairService.Diagnose(cfg.ConnectionName);
                        if (dCheck.SystemProxyEnabled && dCheck.ProxyPortListening) break;
                    }
                    var postLaunchDiag = ProxyRepairService.Diagnose(cfg.ConnectionName);
                    if (postLaunchDiag.SystemProxyEnabled && postLaunchDiag.ProxyPortListening && !cfg.ProxySyncEnabled)
                    {
                        cfg.ProxySyncEnabled = true;
                        _daemon.UpdateConfig(cfg);
                    }
                    string sMsg;
                    ProxyRepairService.SyncSystemProxyToPppoe(cfg.ConnectionName, out sMsg);
                    msg = "已启动 " + Path.GetFileName(cfg.ProxyClientPath) + "：" + sMsg;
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
                    var preSyncDiag = ProxyRepairService.Diagnose(cfg.ConnectionName);
                    string syncDetail;
                    if (!ProxyRepairService.SyncSystemProxyToPppoe(cfg.ConnectionName, out syncDetail))
                        throw new InvalidOperationException(syncDetail);
                    if (preSyncDiag.SystemProxyEnabled && preSyncDiag.ProxyPortListening && !cfg.ProxySyncEnabled)
                    {
                        cfg.ProxySyncEnabled = true;
                        _daemon.UpdateConfig(cfg);
                        syncDetail += "（已自动开启宽带代理同步，避免被切回直连）";
                    }
                    msg = syncDetail;
                    break;

                case "cleanMojibake":
                    string bakDir;
                    int cnt = ProxyRepairService.CleanMojibakeEntries(out bakDir);
                    msg = cnt > 0
                        ? "已备份注册表并清理 " + cnt + " 条乱码残留项。"
                        : "未发现需要清理的乱码残留项（已顺手保留一份当前备份）。";
                    break;

                case "migrateToEnglish":
                    string src = p.SourceConnection;
                    if (string.IsNullOrWhiteSpace(src))
                    {
                        var firstCn = RasEngine.ListPhonebookEntries().Find(e => e.IsPppoe && e.HasNonAscii);
                        src = firstCn != null ? firstCn.Name : cfg.ConnectionName;
                    }
                    string dst = string.IsNullOrWhiteSpace(p.TargetConnection) ? "Broadband" : p.TargetConnection.Trim();
                    msg = ProxyRepairService.MigrateChineseToEnglish(src, dst, cfg);
                    _daemon.UpdateConfig(cfg);
                    break;

                case "restoreBackup":
                    msg = ProxyRepairService.RestoreLatestBackup();
                    break;

                case "setTheme":
                    cfg.Theme = (p.Theme == "dark") ? "dark" : "light";
                    _daemon.UpdateConfig(cfg);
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
                Snapshot = _daemon.BuildSnapshot()
            };
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing && _daemon.GetConfig().MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                _trayIcon.ShowBalloonTip(2000, "YeLink 仍在后台守护", "已最小化到右下角托盘，双击图标可重新打开。", ToolTipIcon.Info);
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
