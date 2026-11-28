(function () {
  const isHost = !!(window.chrome && window.chrome.webview);
  let snapshot = null;
  let pending = new Map();
  let reqCounter = 0;
  let toastTimer = null;
  let formHydrated = false;
  let previewTheme = "light";

  const $ = (id) => document.getElementById(id);

  function showToast(text, isError) {
    if (!text) return;
    const el = $("toast");
    el.textContent = text;
    el.className = "toast show" + (isError ? " err" : "");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { el.className = "toast"; }, 3000);
  }

  function callHost(action, payload) {
    if (!isHost) {
      if (action === "setTheme" && payload && payload.theme) {
        previewTheme = payload.theme;
        return Promise.resolve({ ok: true, message: "", snapshot: getPreviewSnapshot() });
      }
      return Promise.resolve({ ok: true, message: "预览模式：已执行 " + action, snapshot: getPreviewSnapshot() });
    }
    const id = "r" + (++reqCounter);
    return new Promise((resolve) => {
      pending.set(id, resolve);
      window.chrome.webview.postMessage({ id, action, payload: payload || {} });
    });
  }

  if (isHost) {
    window.chrome.webview.addEventListener("message", (event) => {
      const resp = event.data;
      if (!resp) return;
      if (resp.snapshot) {
        snapshot = resp.snapshot;
        renderAll();
      }
      if (resp.id && pending.has(resp.id)) {
        const resolver = pending.get(resp.id);
        pending.delete(resp.id);
        resolver(resp);
      }
    });
  }

  async function invoke(action, payload, btn) {
    if (btn) btn.disabled = true;
    try {
      const resp = await callHost(action, payload);
      if (resp.snapshot) {
        snapshot = resp.snapshot;
        renderAll();
      }
      if (resp.message) showToast(resp.message, !resp.ok);
      return resp;
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  function switchTab(tabId) {
    document.querySelectorAll(".seg-btn").forEach((el) => {
      el.classList.toggle("active", el.dataset.tab === tabId);
    });
    document.querySelectorAll(".view").forEach((el) => {
      el.classList.toggle("active", el.id === "view-" + tabId);
    });
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme === "dark" ? "dark" : "light");
  }

  function escapeHtml(str) {
    return String(str || "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function renderAll() {
    if (!snapshot) return;
    const s = snapshot;
    const cfg = s.config || {};
    applyTheme(cfg.theme);
    $("brand-version").textContent = "v" + (s.version || "1.5");

    const proxySyncOn = !!cfg.proxySyncEnabled;
    const deadProxy = s.proxyDiag.systemProxyEnabled && !s.proxyDiag.proxyPortListening;
    const directResidual = !proxySyncOn && !!s.proxyDiag.pppoeProxyEnabled;
    const hasProxyIssue = deadProxy || directResidual || (proxySyncOn && (
      !s.proxyDiag.isSynced ||
      (s.proxyDiag.mojibakeEntries && s.proxyDiag.mojibakeEntries.length > 0) ||
      (s.chineseEntries && s.chineseEntries.includes(cfg.connectionName))
    ));
    $("dot-tab-proxy").className = "seg-dot " + (deadProxy ? "error" : hasProxyIssue ? "warn" : "");

    renderHome(s);
    renderProxy(s);
    renderSettings(s);
  }

  function renderHome(s) {
    const cfg = s.config;
    const ras = s.rasStatus;
    const px = s.proxyDiag;
    const proxySyncOn = !!cfg.proxySyncEnabled;
    const deadProxy = px.systemProxyEnabled && !px.proxyPortListening;
    const directResidual = !proxySyncOn && !!px.pppoeProxyEnabled;

    // Auto-hiding 3-step onboarding bar
    const hasPppoeEntry = (s.phonebookEntries || []).some((e) => e.isPppoe !== false && e.name === cfg.connectionName);
    const step1Done = proxySyncOn
      ? (!!cfg.connectionName && !(s.chineseEntries && s.chineseEntries.includes(cfg.connectionName)))
      : (!!cfg.connectionName && hasPppoeEntry);
    const step2Done = !!s.hasCredential;
    const step3Done = !!s.autostartInstalled;
    const showOnboard = !(step1Done && step2Done && step3Done);
    $("onboard-bar").style.display = showOnboard ? "flex" : "none";
    $("step-1").textContent = proxySyncOn ? "1 英文宽带" : "1 宽带连接";
    $("step-1").className = "step-chip" + (step1Done ? " done" : "");
    $("step-2").className = "step-chip" + (step2Done ? " done" : "");
    $("step-3").className = "step-chip" + (step3Done ? " done" : "");

    // Optional proxy client launch button
    const launchBtn = $("btn-launch-proxy");
    launchBtn.style.display = cfg.proxyClientPath ? "inline-flex" : "none";

    // Hero status
    const pill = $("home-status-pill");
    const masterBtn = $("btn-master-dial");

    if (ras.connected) {
      const warnState = proxySyncOn ? !px.isSynced : directResidual;
      pill.className = "status-chip" + (deadProxy ? " error" : (warnState ? " warn" : ""));
      if (deadProxy) {
        $("home-status-badge").textContent = "宽带在线 · 死代理阻断";
      } else if (!proxySyncOn) {
        $("home-status-badge").textContent = directResidual ? "宽带在线 · 残留旧代理" : "本地直连中";
      } else {
        $("home-status-badge").textContent = px.isSynced ? "代理链路直通中" : "宽带在线 · 代理待同步";
      }
      $("home-headline").textContent = "已连接 " + (cfg.connectionName || "Broadband");
      $("home-subline").textContent = (ras.ipv4 || "IPv4 就绪") + "  ·  " + (
        deadProxy
          ? ("检测到失效代理 " + px.systemProxyServer)
          : (proxySyncOn
            ? (px.systemProxyEnabled ? ("代理 " + px.systemProxyServer) : "代理同步（当前直连）")
            : "本地宽带直连")
      );
      masterBtn.className = "master-pill connected";
      $("master-btn-text").textContent = "断开宽带";
      masterBtn.dataset.mode = "disconnect";
    } else {
      pill.className = "status-chip error";
      $("home-status-badge").textContent = s.daemonState || "未连接";
      $("home-headline").textContent = "校园宽带未连接";
      $("home-subline").textContent = "目标连接：" + (cfg.connectionName || "未配置") + "  ·  " + (s.hasCredential ? "凭据就绪" : "待配置账号");
      masterBtn.className = "master-pill";
      $("master-btn-text").textContent = "立即拨号";
      masterBtn.dataset.mode = "dial";
    }

    // 3-Node Signal Cable
    const upPhys = (s.adapters || []).find((a) => a.isPhysical && a.status === "Up" && (!cfg.physicalAdapterName || a.name === cfg.physicalAdapterName));
    $("led-nic").className = "node-led " + (upPhys ? "ok" : "warn");
    $("node-nic-val").textContent = upPhys ? upPhys.name : (cfg.physicalAdapterName || "未插网线");
    $("node-nic-sub").textContent = upPhys ? "物理网卡在线" : "等待网线就绪";

    $("led-pppoe").className = "node-led " + (ras.connected ? "ok" : "error");
    $("node-pppoe-val").textContent = cfg.connectionName || "未设置";
    $("node-pppoe-sub").textContent = ras.connected ? (ras.ipv4 || "已连接") : ras.stateText;

    let thirdOk = false;
    if (deadProxy) {
      $("led-proxy").className = "node-led error";
      $("node-proxy-val").textContent = px.systemProxyServer || "失效代理";
      $("node-proxy-sub").textContent = "端口未监听";
    } else if (!proxySyncOn) {
      thirdOk = !directResidual;
      $("led-proxy").className = "node-led " + (!ras.connected ? "" : (thirdOk ? "ok" : "warn"));
      $("node-proxy-val").textContent = thirdOk ? "本地直连" : "残留代理";
      $("node-proxy-sub").textContent = thirdOk ? (ras.connected ? "不走代理 · 直接上网" : "待拨号后直连") : "点击恢复直连";
    } else {
      thirdOk = px.isSynced && (!px.mojibakeEntries || px.mojibakeEntries.length === 0);
      $("led-proxy").className = "node-led " + (!ras.connected ? "" : (thirdOk ? "ok" : "warn"));
      $("node-proxy-val").textContent = px.systemProxyEnabled ? (px.systemProxyServer || "PAC") : "直连";
      $("node-proxy-sub").textContent = px.isSynced ? "已同步" : "未同步到宽带";
    }

    $("span-1").className = "cable-span " + (upPhys && ras.connected ? "ok" : upPhys ? "warn" : "error");
    $("span-2").className = "cable-span " + (!ras.connected ? "error" : deadProxy ? "error" : thirdOk ? "ok" : "warn");

    // Left Card: Boot mode
    const isDaemon = cfg.bootMode === "daemon";
    $("mode-oneshot").classList.toggle("active", !isDaemon);
    $("mode-daemon").classList.toggle("active", isDaemon);
    $("home-chk-autostart").checked = !!s.autostartInstalled;
    $("home-autostart-lbl").textContent = s.autostartInstalled ? ("延迟 " + (cfg.autostartDelaySeconds ?? 5) + "s") : "未开启";

    const credBtn = $("btn-home-cred-action");
    if (s.credentialMode === "windows") {
      $("home-cred-meta").textContent = "系统托管 · " + s.savedUsername;
      credBtn.textContent = "管理账号";
      credBtn.dataset.action = "gotoSettings";
    } else if (s.credentialMode === "dpapi") {
      $("home-cred-meta").textContent = "DPAPI 加密 · " + s.savedUsername;
      credBtn.textContent = "管理账号";
      credBtn.dataset.action = "gotoSettings";
    } else if (s.windowsHasSavedCred) {
      $("home-cred-meta").textContent = "发现系统宽带已存凭据";
      credBtn.textContent = "一键读取";
      credBtn.dataset.action = "importSystemCredential";
    } else {
      $("home-cred-meta").textContent = "尚未配置宽带账号";
      credBtn.textContent = "去配置";
      credBtn.dataset.action = "gotoSettings";
    }

    // Right Card: Network Route & Health Verdict
    const hPill = $("home-health-pill");
    const fixBtn = $("btn-home-fix");
    if (deadProxy) {
      hPill.className = "pill-tag error";
      hPill.textContent = "死代理警报";
      $("home-verdict-title").textContent = "代理端口未监听，可能导致无法上网";
      $("home-verdict-desc").textContent = "系统代理指向 " + px.systemProxyServer + " 但代理客户端未运行。";
      fixBtn.textContent = "一键恢复直连";
      fixBtn.dataset.action = "rescueDeadProxy";
    } else if (!proxySyncOn) {
      if (directResidual) {
        hPill.className = "pill-tag warn";
        hPill.textContent = "残留代理";
        $("home-verdict-title").textContent = "宽带连接残留旧代理，建议切回直连";
        $("home-verdict-desc").textContent = "当前为本地宽带直连模式，但宽带条目仍指向 " + (px.pppoeProxyServer || "旧代理") + "。";
        fixBtn.textContent = "切回直连";
        fixBtn.dataset.action = "ensureDirectNow";
      } else {
        hPill.className = "pill-tag";
        hPill.textContent = "本地直连";
        $("home-verdict-title").textContent = "当前为本地宽带直连（默认）";
        $("home-verdict-desc").textContent = "拨号后不走代理直接上网，并自动防护死代理断网。";
        fixBtn.textContent = "测连通";
        fixBtn.dataset.action = "probeFromHome";
      }
    } else if (s.chineseEntries && s.chineseEntries.includes(cfg.connectionName)) {
      hPill.className = "pill-tag error";
      hPill.textContent = "中文名风险";
      $("home-verdict-title").textContent = "开启代理同步时，中文宽带名易失效";
      $("home-verdict-desc").textContent = "建议一键克隆为纯英文 Broadband 并清理乱码。";
      fixBtn.textContent = "迁移 Broadband";
      fixBtn.dataset.action = "migrateToEnglish";
    } else if (!px.isSynced) {
      hPill.className = "pill-tag warn";
      hPill.textContent = "待同步";
      $("home-verdict-title").textContent = "宽带代理与系统代理不一致";
      $("home-verdict-desc").textContent = px.syncDetail;
      fixBtn.textContent = "立即同步";
      fixBtn.dataset.action = "syncProxyNow";
    } else if (px.mojibakeEntries && px.mojibakeEntries.length > 0) {
      hPill.className = "pill-tag warn";
      hPill.textContent = px.mojibakeEntries.length + " 条乱码";
      $("home-verdict-title").textContent = "代理正常，但有注册表乱码残留";
      $("home-verdict-desc").textContent = "残留项：" + px.mojibakeEntries.join("、");
      fixBtn.textContent = "备份清理";
      fixBtn.dataset.action = "cleanMojibake";
    } else {
      hPill.className = "pill-tag";
      hPill.textContent = "代理已同步";
      $("home-verdict-title").textContent = "宽带与系统代理完全一致";
      $("home-verdict-desc").textContent = px.syncDetail;
      fixBtn.textContent = "立即同步";
      fixBtn.dataset.action = "syncProxyNow";
    }

    // Conditional alert
    const alertBox = $("home-alert");
    if (ras.activeOtherPppoe && !ras.connected) {
      alertBox.style.display = "flex";
      $("home-alert-text").textContent = "旧宽带「" + ras.activeOtherPppoe + "」正占用线路，点右侧按钮无缝切换到「" + cfg.connectionName + "」。";
      $("home-alert-btn").style.display = "inline-flex";
      $("home-alert-btn").textContent = "无缝切换";
      $("home-alert-btn").dataset.action = "switchPppoeNow";
    } else if (s.conflictingDialer) {
      alertBox.style.display = "flex";
      $("home-alert-text").textContent = s.conflictingDialer;
      $("home-alert-btn").style.display = "none";
    } else {
      alertBox.style.display = "none";
    }
  }

  function renderProxy(s) {
    const px = s.proxyDiag;
    const deadProxy = px.systemProxyEnabled && !px.proxyPortListening;

    $("cmp-conn-name").textContent = s.config.connectionName || "Broadband";
    $("cmp-sys-server").textContent = px.systemProxyEnabled ? (px.systemProxyServer || px.systemAutoConfigUrl || "PAC") : "直连";
    $("cmp-sys-meta").textContent = px.systemProxyEnabled ? (px.proxyPortListening ? "端口监听正常" : "端口未监听（死代理）") : "未开启系统代理";

    $("cmp-pppoe-server").textContent = px.pppoeProxyEnabled ? (px.pppoeProxyServer || "已开启") : "直连";
    $("cmp-pppoe-meta").textContent = px.syncDetail;

    const badge = $("proxy-sync-badge");
    const proxySyncOn = !!(s.config && s.config.proxySyncEnabled);
    if (deadProxy) {
      badge.className = "sync-badge error";
      badge.textContent = "死代理";
    } else if (!proxySyncOn && !px.pppoeProxyEnabled) {
      badge.className = "sync-badge";
      badge.textContent = "本地直连模式";
    } else {
      badge.className = "sync-badge " + (px.isSynced ? "" : "warn");
      badge.textContent = px.isSynced ? "已同步" : "未同步";
    }

    const selSrc = $("sel-migrate-src");
    selSrc.innerHTML = "";
    const cnList = (s.phonebookEntries || []).filter((e) => e.hasNonAscii && e.isPppoe !== false);
    if (cnList.length === 0) {
      const opt = document.createElement("option");
      opt.value = "";
      opt.textContent = "无中文宽带";
      selSrc.appendChild(opt);
      $("btn-migrate").disabled = true;
    } else {
      cnList.forEach((e) => {
        const opt = document.createElement("option");
        opt.value = e.name;
        opt.textContent = e.name;
        selSrc.appendChild(opt);
      });
      $("btn-migrate").disabled = false;
    }

    $("backup-status").textContent = px.hasBackup ? ("备份 " + px.latestBackupTime) : "";
    $("btn-restore-backup").disabled = !px.hasBackup;

    const tbody = $("conn-table-body");
    tbody.innerHTML = "";
    (px.connectionEntries || []).forEach((row) => {
      const tr = document.createElement("tr");
      const tag = row.isMojibake
        ? `<span class="pill-tag error">乱码残留</span>`
        : (row.name.toLowerCase() === (s.config.connectionName || "").toLowerCase()
          ? `<span class="pill-tag">当前宽带</span>`
          : `<span class="foot-meta">正常</span>`);
      tr.innerHTML = `
        <td class="num">${escapeHtml(row.name)}</td>
        <td>${row.proxyEnabled ? "走代理" : "直连"} <span class="foot-meta">(${row.flags})</span></td>
        <td class="num">${escapeHtml(row.proxyServer || row.pacUrl || "—")}</td>
        <td class="col-right">${tag}</td>
      `;
      tbody.appendChild(tr);
    });
  }

  function renderSettings(s) {
    const cfg = s.config;
    const selConn = $("sel-connection");
    selConn.innerHTML = "";
    const entries = (s.phonebookEntries || []).filter((e) => e.isPppoe !== false);
    if (entries.length === 0) {
      const opt = document.createElement("option");
      opt.value = cfg.connectionName || "Broadband";
      opt.textContent = (cfg.connectionName || "Broadband") + "（待新建）";
      selConn.appendChild(opt);
    } else {
      entries.forEach((e) => {
        const opt = document.createElement("option");
        opt.value = e.name;
        const t = e.hasNonAscii ? "宽带 · 中文" : "宽带 · 英文";
        opt.textContent = `${e.name}（${t}）`;
        selConn.appendChild(opt);
      });
    }
    if (cfg.connectionName) selConn.value = cfg.connectionName;

    const selAdp = $("sel-adapter");
    selAdp.innerHTML = `<option value="">自动选择在线有线网卡</option>`;
    (s.adapters || []).filter((a) => a.isPhysical).forEach((a) => {
      const opt = document.createElement("option");
      opt.value = a.name;
      opt.textContent = `${a.name}（${a.status} · ${a.isWifi ? "无线" : "有线"}）`;
      selAdp.appendChild(opt);
    });
    selAdp.value = cfg.physicalAdapterName || "";

    // 始终同步后端权威开关状态，仅在用户正在输入账号密码表单时不覆盖输入框
    if (!formHydrated || $("dial-form").style.display === "none") {
      $("inp-username").value = s.savedUsername || "";
    }
    $("chk-autodial").checked = !!cfg.autoDialEnabled;
    $("chk-skip-other").checked = !!cfg.skipWhenOtherPhysicalInternet;
    $("chk-proxysync").checked = !!cfg.proxySyncEnabled;
    $("chk-auto-rescue").checked = !!cfg.autoRescueDeadProxy;
    $("chk-min-tray").checked = !!cfg.minimizeToTray;
    if (document.activeElement !== $("inp-delay")) {
      $("inp-delay").value = cfg.autostartDelaySeconds != null ? cfg.autostartDelaySeconds : 5;
    }
    formHydrated = true;

    if (s.credentialMode === "windows") {
      $("hint-password").textContent = "系统托管凭据 · " + s.savedUsername + "（免输密码）";
    } else if (s.credentialMode === "dpapi") {
      $("hint-password").textContent = "DPAPI 加密 · " + s.savedUsername;
    } else {
      $("hint-password").textContent = s.windowsHasSavedCred
        ? "检测到系统已存凭据，可点右侧一键读取"
        : "尚未配置账号密码";
    }

    $("proxy-client-sub").textContent = cfg.proxyClientPath
      ? ("已关联：" + cfg.proxyClientPath)
      : "未关联（选定后主页会出现一键联启按钮）";

    const logs = s.logs || [];
    $("log-count").textContent = logs.length + " 条日志";
    $("log-box").innerHTML = logs.length === 0
      ? `<div class="foot-meta">暂无日志。</div>`
      : logs.map((l) => `
          <div class="log-line">
            <span class="log-time">${escapeHtml(l.time)}</span>
            <span class="log-lvl-${escapeHtml(l.level)}">${escapeHtml(l.level)}</span>
            <span>${escapeHtml(l.message)}</span>
          </div>
        `).join("");
  }

  // Events
  document.querySelectorAll(".seg-btn").forEach((b) => b.addEventListener("click", () => switchTab(b.dataset.tab)));
  $("btn-goto-proxy").addEventListener("click", () => switchTab("proxy"));
  $("btn-refresh").addEventListener("click", (e) => invoke("getSnapshot", {}, e.currentTarget));
  $("btn-theme").addEventListener("click", () => {
    const next = document.documentElement.getAttribute("data-theme") === "dark" ? "light" : "dark";
    applyTheme(next);
    invoke("setTheme", { theme: next });
  });

  // Onboarding clicks
  $("step-1").addEventListener("click", () => {
    if ($("step-1").classList.contains("done")) return;
    const syncOn = !!(snapshot && snapshot.config && snapshot.config.proxySyncEnabled);
    switchTab(syncOn ? "proxy" : "settings");
  });
  $("step-2").addEventListener("click", () => {
    if ($("step-2").classList.contains("done")) return;
    if (snapshot && snapshot.windowsHasSavedCred) invoke("importSystemCredential", {});
    else switchTab("settings");
  });
  $("step-3").addEventListener("click", () => {
    if ($("step-3").classList.contains("done")) return;
    saveBootFromHome("oneshot", true);
  });

  $("btn-launch-proxy").addEventListener("click", (e) => invoke("launchProxyAndSync", {}, e.currentTarget));
  $("btn-master-dial").addEventListener("click", (e) => {
    const m = e.currentTarget.dataset.mode;
    invoke(m === "disconnect" ? "disconnectNow" : "dialNow", {}, e.currentTarget);
  });

  async function saveBootFromHome(newMode, newAutostart) {
    const cfg = (snapshot && snapshot.config) || {};
    const mode = newMode || cfg.bootMode || "oneshot";
    const auto = newAutostart !== undefined ? newAutostart : !!(snapshot && snapshot.autostartInstalled);
    if (auto && snapshot && !snapshot.hasCredential) {
      $("home-chk-autostart").checked = false;
      showToast(snapshot.windowsHasSavedCred ? "请先点「一键读取」绑定系统宽带凭据，再开启开机直连。" : "请先配置宽带账号密码，再开启开机直连。", true);
      return;
    }
    const minTray = mode === "daemon";
    $("chk-min-tray").checked = minTray;
    await invoke("saveSettings", { bootMode: mode, autostartEnabled: auto, minimizeToTray: minTray });
  }

  $("mode-oneshot").addEventListener("click", () => saveBootFromHome("oneshot", undefined));
  $("mode-daemon").addEventListener("click", () => saveBootFromHome("daemon", undefined));
  $("home-chk-autostart").addEventListener("change", (e) => saveBootFromHome(undefined, e.target.checked));

  $("btn-home-cred-action").addEventListener("click", (e) => {
    const act = e.currentTarget.dataset.action;
    if (act === "gotoSettings") { switchTab("settings"); return; }
    invoke(act, {}, e.currentTarget);
  });
  $("btn-home-fix").addEventListener("click", (e) => {
    const a = e.currentTarget.dataset.action;
    if (!a) return;
    if (a === "probeFromHome") {
      switchTab("proxy");
      $("btn-probe-net").click();
      return;
    }
    invoke(a, {}, e.currentTarget);
  });
  $("home-alert-btn").addEventListener("click", (e) => { const a = e.currentTarget.dataset.action; if (a) invoke(a, {}, e.currentTarget); });

  $("btn-proxy-sync").addEventListener("click", (e) => invoke("syncProxyNow", {}, e.currentTarget));
  $("btn-rescue-proxy").addEventListener("click", (e) => invoke("rescueDeadProxy", {}, e.currentTarget));
  $("btn-copy-diag").addEventListener("click", (e) => invoke("copyDiagnosticCard", {}, e.currentTarget));
  $("btn-clean-mojibake").addEventListener("click", (e) => invoke("cleanMojibake", {}, e.currentTarget));
  $("btn-restore-backup").addEventListener("click", (e) => invoke("restoreBackup", {}, e.currentTarget));
  $("btn-migrate").addEventListener("click", (e) => {
    const src = $("sel-migrate-src").value;
    const dst = $("inp-migrate-dst").value.trim() || "Broadband";
    if (src) invoke("migrateToEnglish", { sourceConnection: src, targetConnection: dst }, e.currentTarget);
  });

  $("btn-probe-net").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    btn.textContent = "测速中…";
    const resp = await invoke("probeConnectivity", {}, btn);
    btn.textContent = "测出口";
    if (resp && resp.probe) {
      const pr = resp.probe;
      $("probe-banner").style.display = "flex";
      $("probe-direct-dot").className = "node-led " + (pr.directOk ? "ok" : "error");
      $("probe-direct-val").textContent = pr.directNote;
      $("probe-proxy-dot").className = "node-led " + (pr.proxyOk ? "ok" : "warn");
      $("probe-proxy-val").textContent = pr.proxyNote;
      const ipv6 = snapshot && snapshot.rasStatus ? snapshot.rasStatus.ipv6 : "";
      $("probe-ipv6-val").textContent = ipv6 ? "已分配" : "未分配";
    }
  });

  $("btn-create-broadband").addEventListener("click", (e) => invoke("createBroadband", { targetConnection: "Broadband" }, e.currentTarget));
  $("btn-import-sys-cred").addEventListener("click", async (e) => {
    const resp = await invoke("importSystemCredential", { connectionName: $("sel-connection").value }, e.currentTarget);
    if (resp && resp.ok && resp.snapshot) {
      $("inp-username").value = resp.snapshot.savedUsername || "";
      $("inp-password").value = "";
    }
  });
  $("btn-desktop-shortcut").addEventListener("click", (e) => invoke("createDesktopSyncShortcut", {}, e.currentTarget));
  $("btn-pick-proxy-app").addEventListener("click", (e) => invoke("pickProxyClient", {}, e.currentTarget));
  $("btn-open-win-dial").addEventListener("click", () => invoke("openDialSettings"));
  $("btn-open-folder").addEventListener("click", () => invoke("openDataFolder"));
  $("btn-quit-app").addEventListener("click", () => invoke("quitApp"));

  $("btn-toggle-cred-edit").addEventListener("click", () => {
    const f = $("dial-form");
    const open = f.style.display === "none";
    f.style.display = open ? "block" : "none";
    $("btn-toggle-cred-edit").textContent = open ? "收起" : "修改";
  });

  function autoSaveToggle() {
    const rawDelay = parseInt($("inp-delay").value, 10);
    const safeDelay = Number.isNaN(rawDelay) ? 5 : Math.max(0, Math.min(120, rawDelay));
    invoke("saveSettings", {
      connectionName: $("sel-connection").value,
      physicalAdapterName: $("sel-adapter").value,
      autoDialEnabled: $("chk-autodial").checked,
      skipWhenOtherPhysicalInternet: $("chk-skip-other").checked,
      proxySyncEnabled: $("chk-proxysync").checked,
      autoRescueDeadProxy: $("chk-auto-rescue").checked,
      minimizeToTray: $("chk-min-tray").checked,
      autostartDelaySeconds: safeDelay
    });
  }

  ["sel-connection", "sel-adapter", "chk-autodial", "chk-skip-other", "chk-proxysync", "chk-auto-rescue", "chk-min-tray", "inp-delay"].forEach((id) => {
    $(id).addEventListener("change", autoSaveToggle);
  });

  $("dial-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const resp = await invoke("saveSettings", {
      connectionName: $("sel-connection").value,
      username: $("inp-username").value.trim(),
      password: $("inp-password").value
    }, $("btn-save-settings"));
    if (resp && resp.ok) {
      $("inp-password").value = "";
      $("dial-form").style.display = "none";
      $("btn-toggle-cred-edit").textContent = "修改";
    }
  });

  function getPreviewSnapshot() {
    return {
      version: "1.5.0",
      config: {
        connectionName: "Broadband",
        autoDialEnabled: true,
        proxySyncEnabled: false,
        autoRescueDeadProxy: true,
        proxyClientPath: "",
        physicalAdapterName: "以太网",
        skipWhenOtherPhysicalInternet: true,
        autostartDelaySeconds: 5,
        bootMode: "oneshot",
        minimizeToTray: false,
        theme: previewTheme
      },
      hasCredential: true,
      savedUsername: "20260001",
      windowsHasSavedCred: true,
      windowsSavedUsername: "20260001",
      credentialMode: "windows",
      rasStatus: { connected: true, stateCode: 8192, stateText: "已连接", ipv4: "100.65.239.50", ipv6: "", connectionName: "Broadband", activeOtherPppoe: "" },
      phonebookEntries: [
        { name: "Broadband", hasNonAscii: false, isPppoe: true },
        { name: "宽带连接", hasNonAscii: true, isPppoe: true }
      ],
      chineseEntries: ["宽带连接"],
      adapters: [
        { name: "以太网", status: "Up", isPhysical: true, isWifi: false },
        { name: "WLAN", status: "Down", isPhysical: true, isWifi: true }
      ],
      proxyDiag: {
        systemProxyEnabled: false,
        systemProxyServer: "",
        proxyPortListening: false,
        pppoeEntryExists: true,
        pppoeProxyEnabled: false,
        pppoeProxyServer: "",
        isSynced: true,
        syncDetail: "系统未开代理，宽带连接为直连（一致）。",
        mojibakeEntries: [],
        connectionEntries: [
          { name: "DefaultConnectionSettings", flags: 1, proxyEnabled: false, proxyServer: "", isMojibake: false },
          { name: "Broadband", flags: 1, proxyEnabled: false, proxyServer: "", isMojibake: false }
        ],
        hasBackup: true,
        latestBackupTime: "20261128_213000"
      },
      autostartInstalled: true,
      conflictingDialer: "",
      daemonState: "在线守护中",
      logs: [
        { time: "21:30:12", level: "INFO", message: "YeLink v1.5.0 启动，检测到 Broadband 已在线（本地宽带直连）。" },
        { time: "21:30:13", level: "INFO", message: "宽带「Broadband」当前为本地直连模式。" }
      ]
    };
  }

  if (isHost) {
    invoke("getSnapshot");
  } else {
    snapshot = getPreviewSnapshot();
    renderAll();
  }
})();
