(function () {
  const isHost = !!(window.chrome && window.chrome.webview);
  let snapshot = null;
  let lastSnapshotSeq = 0;
  let dialInFlight = false;
  let dialCancelRequested = false;
  let dialStartedAt = 0;
  let backups = null;
  let logLevel = "";
  let clearedLogCounts = null;
  let onboardDismissed = false;
  try { onboardDismissed = localStorage.getItem("yelink_onboard_dismissed") === "1"; } catch (_) {}
  const controlLocks = new Map();
  let pending = new Map();

  function lockControl(id, until = Date.now() + 5000) {
    const lock = { until };
    controlLocks.set(id, lock);
    return lock;
  }
  function isControlLocked(id) {
    const lock = controlLocks.get(id);
    if (!lock) return false;
    if (Date.now() > lock.until) { controlLocks.delete(id); return false; }
    return true;
  }
  function setCheckedSafe(id, val) {
    if (isControlLocked(id)) return;
    const el = $(id);
    if (el) el.checked = !!val;
  }
  let reqCounter = 0;
  let toastTimer = null;
  let formHydrated = false;
  let previewState;
  const selectSignatures = new WeakMap();
  let lastLogsSig = "";
  let lastConnTableSig = "";
  let lastLegacySig = "";
  const buttonArms = new WeakMap();

  const $ = (id) => document.getElementById(id);

  function applySnapshotIfFresh(nextSnap) {
    if (!nextSnap) return false;
    const seq = typeof nextSnap.snapshotSeq === "number" ? nextSnap.snapshotSeq : 0;
    if (seq > 0 && seq < lastSnapshotSeq) return false;
    if (seq > 0) lastSnapshotSeq = seq;
    snapshot = nextSnap;
    renderAll();
    return true;
  }

  function showToast(text, isError) {
    if (!text) return;
    const el = $("toast");
    el.textContent = text;
    el.className = "toast show" + (isError ? " err" : "");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { el.className = "toast"; }, 3600);
  }

  function callHost(action, payload) {
    if (!isHost) {
      return Promise.resolve(runPreviewAction(action, payload || {}));
    }
    const id = "r" + (++reqCounter);
    return new Promise((resolve) => {
      const timer = setTimeout(() => {
        if (pending.has(id)) {
          pending.delete(id);
          resolve({ ok: false, message: "后端响应超时，请点击右上角刷新状态后重试。" });
        }
      }, 30000);
      pending.set(id, (resp) => {
        clearTimeout(timer);
        resolve(resp);
      });
      window.chrome.webview.postMessage({ id, action, payload: payload || {} });
    });
  }

  if (isHost) {
    window.chrome.webview.addEventListener("message", (event) => {
      const resp = event.data;
      if (!resp) return;
      if (resp.id === "push") applySnapshotIfFresh(resp.snapshot);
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
        applySnapshotIfFresh(resp.snapshot);
      }
      if (Array.isArray(resp.backups)) updateBackups(resp.backups);
      if (resp.ok && action === "resetAppConfig") {
        onboardDismissed = false;
        try { localStorage.removeItem("yelink_onboard_dismissed"); } catch (_) {}
        if (snapshot) renderHome(snapshot);
      }
      if (resp.message) showToast(resp.message, !resp.ok);
      if (resp.ok && resp.needPasswordUser !== undefined && resp.needPasswordUser !== null && resp.needPasswordUser !== "") {
        openCredentialEditor(resp.needPasswordUser, true);
      }
      return resp;
    } catch (error) {
      showToast(error.message || "操作失败，请重试。", true);
      return { ok: false };
    } finally {
      if (btn) btn.disabled = false;
    }
  }

  function switchTab(tabId) {
    document.querySelectorAll(".seg-btn").forEach((el) => {
      const active = el.dataset.tab === tabId;
      el.classList.toggle("active", active);
      el.setAttribute("aria-selected", String(active));
      el.tabIndex = active ? 0 : -1;
    });
    document.querySelectorAll(".view").forEach((el) => {
      el.classList.toggle("active", el.id === "view-" + tabId);
    });
  }

  function openCredentialEditor(prefillUser, focusPassword) {
    switchTab("settings");
    const f = $("dial-form");
    f.style.display = "block";
    $("btn-toggle-cred-edit").textContent = "收起";
    $("btn-toggle-cred-edit").setAttribute("aria-expanded", "true");
    setPasswordVisible(false);
    if (prefillUser) $("inp-username").value = prefillUser;
    $("inp-password").value = "";
    setTimeout(() => {
      if (focusPassword && $("inp-username").value.trim()) $("inp-password").focus();
      else $("inp-username").focus();
    }, 60);
  }

  function applyTheme(theme) {
    const dark = theme === "dark";
    document.documentElement.setAttribute("data-theme", dark ? "dark" : "light");
    $("btn-theme").setAttribute("aria-pressed", String(dark));
  }

  function setPasswordVisible(visible) {
    $("inp-password").type = visible ? "text" : "password";
    const btn = $("btn-toggle-password");
    btn.textContent = visible ? "隐藏" : "显示";
    btn.setAttribute("aria-pressed", String(visible));
  }

  function closeCredentialEditor() {
    $("dial-form").style.display = "none";
    $("inp-password").value = "";
    setPasswordVisible(false);
    const btn = $("btn-toggle-cred-edit");
    btn.textContent = "修改";
    btn.setAttribute("aria-expanded", "false");
  }

  /**
   * 流畅防打断下拉框同步：
   * 1. 用户正在展开/聚焦下拉框时不重建 DOM
   * 2. 选项集合未变化时保留下拉选项
   * 3. 后端绑定值缺失时显式渲染“已缺失/未插入”项，杜绝“显示值 ≠ 生效值”
   */
  function syncSelectOptions(selectEl, options, desiredValue, missingLabelFn) {
    if (!selectEl) return;
    if (isControlLocked(selectEl.id)) return;
    const isFocused = document.activeElement === selectEl;
    const list = options.slice();
    if (desiredValue && !list.some((o) => o.value === desiredValue)) {
      list.unshift({
        value: desiredValue,
        label: missingLabelFn ? missingLabelFn(desiredValue) : (desiredValue + "（已缺失）")
      });
    }
    const sig = list.map((o) => o.value + "\u0001" + o.label).join("\u0002");
    if (!isFocused && selectSignatures.get(selectEl) !== sig) {
      const prevVal = selectEl.value;
      selectEl.textContent = "";
      list.forEach((o) => {
        const opt = document.createElement("option");
        opt.value = o.value;
        opt.textContent = o.label;
        selectEl.appendChild(opt);
      });
      selectSignatures.set(selectEl, sig);
      if (desiredValue !== undefined && desiredValue !== null) {
        selectEl.value = desiredValue;
      } else if (prevVal && list.some((o) => o.value === prevVal)) {
        selectEl.value = prevVal;
      }
    } else if (!isFocused && desiredValue !== undefined && desiredValue !== null && selectEl.value !== desiredValue) {
      selectEl.value = desiredValue;
    }
  }

  function renderAll() {
    if (!snapshot) return;
    const s = snapshot;
    const cfg = s.config || {};
    applyTheme(cfg.theme);
    $("brand-version").textContent = "v" + s.version;

    const px = s.proxyDiag || {};
    const proxySyncOn = !!cfg.proxySyncEnabled;
    const deadProxy = !!px.proxyAllRoutesFailed;
    const directResidual = !proxySyncOn && !!px.pppoeProxyEnabled;
    const hasProxyIssue = deadProxy || directResidual || (proxySyncOn && (
      !px.isSynced ||
      (px.mojibakeEntries && px.mojibakeEntries.length > 0) ||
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
    const deadProxy = !!px.proxyAllRoutesFailed;
    const directResidual = !proxySyncOn && !!px.pppoeProxyEnabled;
    const hasSysProxy = !!px.hasEffectiveSystemProxy || !!px.systemProxyEnabled || !!px.systemAutoConfigUrl;
    const sysProxyLabel = px.systemProxyEnabled
      ? (px.systemProxyServer || "系统代理")
      : (px.systemAutoConfigUrl ? "PAC 脚本" : "直连");

    // 3-step onboarding bar
    const step1Done = proxySyncOn
      ? (!!cfg.connectionName && !!s.currentConnectionExists && !(s.chineseEntries && s.chineseEntries.includes(cfg.connectionName)))
      : (!!cfg.connectionName && !!s.currentConnectionExists);
    const step2Done = !!s.hasCredential && !s.credentialSourceMissing;
    const step3Done = !!s.autostartInstalled && !s.autostartPathMismatch;
    const showOnboard = !onboardDismissed && !(step1Done && step2Done && step3Done);
    $("onboard-bar").style.display = showOnboard ? "flex" : "none";
    $("step-1").textContent = proxySyncOn ? "1 英文宽带" : "1 宽带连接";
    $("step-1").className = "step-chip" + (step1Done ? " done" : "");
    $("step-2").className = "step-chip" + (step2Done ? " done" : "");
    $("step-3").className = "step-chip" + (step3Done ? " done" : "");

    // Optional proxy client launch button
    $("btn-launch-proxy").style.display = cfg.proxyClientPath ? "inline-flex" : "none";

    // Hero status
    const pill = $("home-status-pill");
    const masterBtn = $("btn-master-dial");

    const connected = !!ras.connected && !ras.queryFailed;
    const isDialingNow = !!s.isDialing || dialInFlight;
    if (ras.queryFailed) {
      pill.className = "status-chip warn";
      $("home-status-badge").textContent = "RAS 状态不可读";
      $("home-headline").textContent = "系统拨号状态查询失败";
      $("home-subline").textContent = "错误码：" + (ras.queryErrorCode || "未知") + "  ·  已暂停自动重拨以防误判";
    } else if (isDialingNow) {
      pill.className = "status-chip warn";
      $("home-status-badge").textContent = "正在拨号…";
      $("home-headline").textContent = "正在连接 " + (cfg.connectionName || "Broadband");
      $("home-subline").textContent = "点击右侧可立即取消本次拨号并暂停重连";
    } else if (connected) {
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
          ? ("检测到失效代理 " + sysProxyLabel)
          : (proxySyncOn
            ? (hasSysProxy ? ("代理 " + sysProxyLabel) : "代理同步（当前直连）")
            : "本地宽带直连")
      );
    } else {
      pill.className = "status-chip error";
      $("home-status-badge").textContent = s.daemonState || "未连接";
      $("home-headline").textContent = "校园宽带未连接";
      const credShort = s.credentialVaultCorrupted
        ? "凭据库异常"
        : (s.credentialSourceMissing
          ? "凭据已失效"
          : (s.hasCredential ? (s.credentialIndependent ? "独立凭据就绪" : "凭据待解耦") : "待配置账号"));
      $("home-subline").textContent = "目标连接：" + (cfg.connectionName || "未配置") + (s.currentConnectionExists ? "" : "（已缺失）") + "  ·  " + credShort;
    }
    masterBtn.dataset.mode = isDialingNow ? "cancel" : connected ? "disconnect" : "dial";
    masterBtn.classList.toggle("connected", connected && !isDialingNow);
    renderDialLabel();
    renderSessionStats(s, connected);

    const quiet = $("home-quiet-hours");
    quiet.hidden = !s.quietHoursActive;
    quiet.textContent = s.quietHoursSummary || "";

    // 3-Node Signal Cable (与后端一致：未手动绑定网卡时仅认在线有线物理网卡)
    const upPhys = cfg.physicalAdapterName
      ? (s.adapters || []).find((a) => a.isPhysical && a.status === "Up" && a.name === cfg.physicalAdapterName)
      : (s.adapters || []).find((a) => a.isPhysical && !a.isWifi && a.status === "Up");
    $("led-nic").className = "node-led " + (upPhys ? "ok" : "warn");
    $("node-nic-val").textContent = upPhys ? upPhys.name : (cfg.physicalAdapterName || "未插网线");
    $("node-nic-sub").textContent = upPhys
      ? "有线网卡在线"
      : (cfg.physicalAdapterName ? "已离线或已改名" : "等待网线就绪");

    $("led-pppoe").className = "node-led " + (ras.connected ? "ok" : "error");
    $("node-pppoe-val").textContent = cfg.connectionName || "未设置";
    $("node-pppoe-sub").textContent = ras.connected ? (ras.ipv4 || "已连接") : (!s.currentConnectionExists ? "连接已缺失" : ras.stateText);

    let thirdOk = false;
    if (deadProxy) {
      $("led-proxy").className = "node-led error";
      $("node-proxy-val").textContent = sysProxyLabel || "失效代理";
      $("node-proxy-sub").textContent = "端口未监听";
    } else if (!proxySyncOn) {
      thirdOk = !directResidual;
      $("led-proxy").className = "node-led " + (!ras.connected ? "" : (thirdOk ? "ok" : "warn"));
      $("node-proxy-val").textContent = thirdOk ? "本地直连" : "残留代理";
      $("node-proxy-sub").textContent = thirdOk ? (ras.connected ? "不走代理 · 直接上网" : "待拨号后直连") : "点击恢复直连";
    } else {
      thirdOk = px.isSynced && (!px.mojibakeEntries || px.mojibakeEntries.length === 0);
      $("led-proxy").className = "node-led " + (!ras.connected ? "" : (thirdOk ? "ok" : "warn"));
      $("node-proxy-val").textContent = hasSysProxy ? sysProxyLabel : "直连";
      $("node-proxy-sub").textContent = px.isSynced ? "已同步" : "未同步到宽带";
    }

    $("span-1").className = "cable-span " + (upPhys && ras.connected ? "ok" : upPhys ? "warn" : "error");
    $("span-2").className = "cable-span " + (!ras.connected ? "error" : deadProxy ? "error" : thirdOk ? "ok" : "warn");

    // Boot mode
    if (!isControlLocked("mode-oneshot") && !isControlLocked("mode-daemon")) renderBootMode(cfg.bootMode);
    setCheckedSafe("home-chk-autostart", !!s.autostartInstalled);
    $("home-autostart-lbl").textContent = s.autostartInstalled
      ? (s.autostartPathMismatch ? "路径待修复" : ("延迟 " + (cfg.autostartDelaySeconds ?? 5) + "s"))
      : "未开启";

    const credBtn = $("btn-home-cred-action");
    if (s.credentialSourceMissing) {
      $("home-cred-meta").textContent = "凭据已失效 · 需补输密码";
      credBtn.textContent = "补录密码";
      credBtn.dataset.action = "openCredEditor";
    } else if (s.credentialMode === "dpapi") {
      $("home-cred-meta").textContent = "独立加密 · " + s.savedUsername;
      credBtn.textContent = "管理账号";
      credBtn.dataset.action = "gotoSettings";
    } else if (s.credentialMode === "windows") {
      $("home-cred-meta").textContent = s.credentialIndependent
        ? ("系统独立凭据 · " + s.savedUsername)
        : ("依赖「" + s.credentialSourceEntry + "」· 建议解耦");
      credBtn.textContent = s.credentialIndependent ? "管理账号" : "立即解耦";
      credBtn.dataset.action = s.credentialIndependent ? "gotoSettings" : "openCredEditor";
    } else if (s.windowsHasSavedCred) {
      $("home-cred-meta").textContent = "发现系统宽带已存凭据";
      credBtn.textContent = "一键读取";
      credBtn.dataset.action = "importSystemCredential";
    } else {
      $("home-cred-meta").textContent = "尚未配置宽带账号";
      credBtn.textContent = "去配置";
      credBtn.dataset.action = "openCredEditor";
    }

    // Network route and health verdict
    const hPill = $("home-health-pill");
    const fixBtn = $("btn-home-fix");
    if (deadProxy) {
      hPill.className = "pill-tag error";
      hPill.textContent = "死代理警报";
      $("home-verdict-title").textContent = "代理端口未监听，可能导致无法上网";
      $("home-verdict-desc").textContent = "系统代理指向 " + sysProxyLabel + " 但代理客户端未运行。";
      setActionButton(fixBtn, "rescueDeadProxy", "一键恢复直连");
    } else if (!proxySyncOn) {
      if (directResidual) {
        hPill.className = "pill-tag warn";
        hPill.textContent = "残留代理";
        $("home-verdict-title").textContent = "宽带连接残留旧代理，建议切回直连";
        $("home-verdict-desc").textContent = "当前为本地宽带直连模式，但宽带条目仍指向 " + (px.pppoeProxyServer || px.pppoePacUrl || "旧代理") + "。";
        setActionButton(fixBtn, "ensureDirectNow", "切回直连");
      } else {
        hPill.className = "pill-tag";
        hPill.textContent = "本地直连";
        $("home-verdict-title").textContent = "当前为本地宽带直连（默认）";
        $("home-verdict-desc").textContent = "拨号后不走代理直接上网，绝不私自改动系统代理设置。";
        setActionButton(fixBtn, "probeFromHome", "测出口");
      }
    } else if (s.chineseEntries && s.chineseEntries.includes(cfg.connectionName)) {
      hPill.className = "pill-tag error";
      hPill.textContent = "中文名风险";
      $("home-verdict-title").textContent = "开启代理同步时，中文宽带名易失效";
      $("home-verdict-desc").textContent = "建议一键克隆为独立英文 Broadband 并清理乱码。";
      setActionButton(fixBtn, "migrateToEnglish", "迁移 Broadband");
    } else if (!px.isSynced) {
      hPill.className = "pill-tag warn";
      hPill.textContent = "待同步";
      $("home-verdict-title").textContent = "宽带代理与系统代理不一致";
      $("home-verdict-desc").textContent = px.syncDetail;
      setActionButton(fixBtn, "syncProxyNow", "立即同步");
    } else if (px.mojibakeEntries && px.mojibakeEntries.length > 0) {
      hPill.className = "pill-tag warn";
      hPill.textContent = px.mojibakeEntries.length + " 条乱码";
      $("home-verdict-title").textContent = "代理正常，但有注册表乱码残留";
      $("home-verdict-desc").textContent = "残留项：" + px.mojibakeEntries.join("、");
      setActionButton(fixBtn, "cleanMojibake", "备份清理");
    } else {
      hPill.className = "pill-tag";
      hPill.textContent = "代理已同步";
      $("home-verdict-title").textContent = "宽带与系统代理完全一致";
      $("home-verdict-desc").textContent = px.syncDetail;
      setActionButton(fixBtn, "syncProxyNow", "立即同步");
    }

    fixBtn.title = fixBtn.dataset.action === "probeFromHome" ? "查看出口探测并确认外连" : "";

    const verdict = $("home-verdict-desc");
    verdict.title = verdict.textContent;

    // Conditional Alert Strip（按风险优先级展示）
    if (s.credentialVaultCorrupted) {
      showHomeAlert("error", s.credentialError || "加密凭据库无法解密或已损坏，已暂停回退旧凭据以防锁号，请前往「设置 → 高级工具」重置配置后重新保存密码。", "gotoSettings", "去设置");
    } else if (s.credentialSourceMissing) {
      const text = s.credentialSourceEntry
        ? "原凭据来源「" + s.credentialSourceEntry + "」已删除导致密码失效，请补输一次宽带密码以彻底独立。"
        : "找不到当前宽带的已保存密码（可能原连接被删或尚未补录），请补输一次密码。";
      showHomeAlert("error", text, "openCredEditor", "去补录密码");
    } else if (!s.credentialIndependent && s.credentialSourceEntry) {
      showHomeAlert("warn", "当前宽带「" + cfg.connectionName + "」的密码仍依赖旧连接「" + s.credentialSourceEntry + "」，暂勿删除旧连接；补输一次密码即可彻底解耦。", "openCredEditor", "立即解耦");
    } else if (!s.currentConnectionExists && cfg.connectionName) {
      showHomeAlert("error", "目标宽带「" + cfg.connectionName + "」已不在系统电话簿中，请前往设置重新选择或新建。", "gotoSettings", "去设置");
    } else if (s.authLockoutPaused) {
      showHomeAlert("warn", "连续 691 认证失败，已暂停自动重拨防锁号", "resetAuthLockout", "重置并重试");
    } else if (s.boundAdapterMissing) {
      showHomeAlert("warn", "已绑定的网卡「" + cfg.physicalAdapterName + "」已改名或不存在，无法自动拨号", "resetBoundAdapterToAuto", "切回自动选网卡");
    } else if (s.autoRepairedNotice) {
      showHomeAlert("info", s.autoRepairedNotice, "dismissAutoRepairedNotice", "知道了");
    } else if (s.autostartInstalled && s.autostartPathMismatch) {
      showHomeAlert("warn", "检测到 YeLink 文件夹已移动或更新版本，开机自启仍指向旧路径，点击一键修复。", "fixAutostartPath", "修复自启路径");
    } else if (ras.activeOtherPppoe && !ras.connected) {
      showHomeAlert("warn", "旧宽带「" + ras.activeOtherPppoe + "」正占用线路（后台已礼让暂停自动抢拨），点右侧无缝切换到「" + cfg.connectionName + "」。", "switchPppoeNow", "无缝切换");
    } else if (s.manualPauseActive && !String(s.daemonState || "").startsWith("已手动断开")) {
      showHomeAlert("info", "已暂停自动重连", "toggleDaemonPause", "恢复自动重连");
    } else if (s.conflictingDialer) {
      showHomeAlert("warn", s.conflictingDialer, "", "");
    } else {
      $("home-alert").style.display = "none";
      disarmButton($("home-alert-btn"));
    }
  }

  function showHomeAlert(tone, text, action, label) {
    const alertBox = $("home-alert");
    alertBox.style.display = "flex";
    alertBox.querySelector(".node-led").className = "node-led " + (tone === "info" ? "ok" : tone);
    if ($("home-alert-text").textContent !== text) $("home-alert-text").textContent = text;
    const btn = $("home-alert-btn");
    btn.style.display = action ? "inline-flex" : "none";
    setActionButton(btn, action, label);
  }

  function renderDialLabel() {
    const mode = $("btn-master-dial").dataset.mode;
    const label = mode === "disconnect" ? "断开宽带" : mode === "cancel" ? "取消拨号" : "立即拨号";
    $("master-btn-text").textContent = mode === "cancel" && dialInFlight
      ? label + " (" + Math.floor((Date.now() - dialStartedAt) / 1000) + "s)"
      : label;
  }

  function renderSessionStats(s, connected) {
    const stats = s.sessionStats || {};
    const strip = $("home-session-stats");
    const elapsed = Math.max(0, Number(stats.currentSessionSeconds) || 0);
    const hours = Math.floor(elapsed / 3600);
    const duration = (hours ? hours + "小时" : "") + (elapsed >= 60 ? Math.floor(elapsed / 60) % 60 + "分" : elapsed + "秒");
    const parts = connected && s.sessionStats
      ? ["本次在线 " + duration, "今日重连 " + stats.todayReconnects + " 次", "今日掉线 " + stats.todayDrops + " 次"]
      : !s.rasStatus.queryFailed && stats.lastDisconnectReason
        ? ["上次断开：" + stats.lastDisconnectReason + (stats.lastDisconnectTime ? "（" + stats.lastDisconnectTime + "）" : "")]
        : [];
    strip.hidden = !parts.length;
    strip.textContent = parts.join(" · ");
  }

  function renderProxy(s) {
    const px = s.proxyDiag;
    const deadProxy = !!px.proxyAllRoutesFailed;

    $("cmp-conn-name").textContent = s.config.connectionName || "Broadband";
    if (px.systemProxyEnabled && px.systemProxyServer) {
      $("cmp-sys-server").textContent = px.systemProxyServer;
      $("cmp-sys-meta").textContent = deadProxy ? "代理路径均未监听" : px.proxySomeRoutesFailed ? "部分协议端口未监听" : px.proxyPortListening ? "已检测到监听端口" : "尚未验证代理路径";
    } else if (px.systemAutoConfigUrl) {
      $("cmp-sys-server").textContent = "PAC 脚本";
      $("cmp-sys-meta").textContent = (px.proxyPortListening ? "本机 PAC 端口已监听 · " : deadProxy ? "本机 PAC 端口未监听 · " : "PAC 尚未实测 · ") + px.systemAutoConfigUrl;
    } else {
      $("cmp-sys-server").textContent = "直连";
      $("cmp-sys-meta").textContent = "未开启系统代理";
    }

    $("cmp-pppoe-server").textContent = px.pppoeProxyEnabled ? (px.pppoeProxyServer || px.pppoePacUrl || "已开启") : "直连";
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
    const cnList = (s.phonebookEntries || []).filter((e) => e.hasNonAscii && e.isPppoe !== false);
    if (cnList.length === 0) {
      syncSelectOptions(selSrc, [{ value: "", label: "无中文宽带" }], "");
      $("btn-migrate").disabled = true;
    } else {
      syncSelectOptions(selSrc, cnList.map((e) => ({ value: e.name, label: e.name })), null);
      $("btn-migrate").disabled = false;
    }

    $("backup-status").textContent = px.hasBackup ? ("备份 " + px.latestBackupTime) : "";
    $("btn-restore-backup").disabled = !px.hasBackup;
    const pbkBtn = $("btn-restore-pbk");
    const showSeparatePbk = !!px.hasPhonebookBackup;
    pbkBtn.style.display = showSeparatePbk ? "inline-block" : "none";
    pbkBtn.title = showSeparatePbk ? ("还原最近一次包含电话簿的备份：" + px.latestPhonebookBackupTime) : "";

    const rows = px.connectionEntries || [];
    const tableSig = (s.config.connectionName || "") + "|" + rows.map((r) => [r.name, r.proxyEnabled, r.flags, r.proxyServer, r.pacUrl, r.isMojibake, r.isOrphanNonAscii].join(",")).join(";");
    if (tableSig !== lastConnTableSig) {
      lastConnTableSig = tableSig;
      const tbody = $("conn-table-body");
      tbody.textContent = "";
      rows.forEach((row) => {
        const tr = document.createElement("tr");

        const tdName = document.createElement("td");
        tdName.className = "num";
        tdName.textContent = row.name || "";
        tr.appendChild(tdName);

        const tdMode = document.createElement("td");
        tdMode.appendChild(document.createTextNode((row.proxyEnabled ? "走代理" : "直连") + " "));
        const spanFlags = document.createElement("span");
        spanFlags.className = "foot-meta";
        spanFlags.textContent = "(" + String(row.flags) + ")";
        tdMode.appendChild(spanFlags);
        tr.appendChild(tdMode);

        const tdTarget = document.createElement("td");
        tdTarget.className = "num";
        tdTarget.textContent = row.proxyServer || row.pacUrl || "—";
        tr.appendChild(tdTarget);

        const tdTag = document.createElement("td");
        tdTag.className = "col-right";
        const tagSpan = document.createElement("span");
        if (row.isMojibake) {
          tagSpan.className = "pill-tag error";
          tagSpan.textContent = "乱码残留";
        } else if (row.isOrphanNonAscii) {
          tagSpan.className = "pill-tag warn";
          tagSpan.textContent = "孤立中文项";
        } else if ((row.name || "").toLowerCase() === (s.config.connectionName || "").toLowerCase()) {
          tagSpan.className = "pill-tag";
          tagSpan.textContent = "当前宽带";
        } else {
          tagSpan.className = "foot-meta";
          tagSpan.textContent = "正常";
        }
        tdTag.appendChild(tagSpan);
        tr.appendChild(tdTag);

        tbody.appendChild(tr);
      });
    }
  }

  function renderSettings(s) {
    const cfg = s.config;
    const pppoeEntries = (s.phonebookEntries || []).filter((e) => e.isPppoe !== false);

    // 1. 宽带连接下拉框（防刷新打断 + 缺失显式标注）
    const connOpts = pppoeEntries.length === 0
      ? [{ value: cfg.connectionName || "Broadband", label: (cfg.connectionName || "Broadband") + "（待新建）" }]
      : pppoeEntries.map((e) => ({
          value: e.name,
          label: `${e.name}（${e.hasNonAscii ? "宽带 · 中文" : "宽带 · 英文"}）`
        }));
    syncSelectOptions($("sel-connection"), connOpts, cfg.connectionName || "", (v) => `${v}（已缺失 · 请重选或新建）`);

    // 2. 本机其他宽带连接防误删面板
    const otherEntries = pppoeEntries.filter((e) => e.name.toLowerCase() !== (cfg.connectionName || "").toLowerCase());
    const legacyPanel = $("legacy-conn-panel");
    if (otherEntries.length === 0) {
      legacyPanel.style.display = "none";
      lastLegacySig = "";
    } else {
      legacyPanel.style.display = "block";
      const legacySig = otherEntries.map((e) => [e.name, e.roleTag, e.canSafeDelete, e.hasSavedCredential].join(",")).join(";");
      if (legacySig !== lastLegacySig) {
        lastLegacySig = legacySig;
        const listEl = $("legacy-conn-list");
        const previousButtons = new Map(Array.from(listEl.querySelectorAll("[data-del-conn]"),
          (btn) => [btn.dataset.delConn, btn]));
        const activeButton = document.activeElement;
        listEl.textContent = "";
        otherEntries.forEach((e) => {
          const item = document.createElement("div");
          item.className = "g-legacy-item";

          const info = document.createElement("div");
          info.className = "g-legacy-info";

          const nameSpan = document.createElement("span");
          nameSpan.className = "g-legacy-name num";
          nameSpan.textContent = e.name || "";
          info.appendChild(nameSpan);

          const badgeSpan = document.createElement("span");
          if (e.roleTag === "cred-source") {
            badgeSpan.className = "pill-tag warn";
            badgeSpan.textContent = "凭据来源 · 暂勿删除";
          } else if (e.roleTag === "safe-delete") {
            badgeSpan.className = "pill-tag";
            badgeSpan.textContent = "已解耦 · 可安全删除";
          } else {
            badgeSpan.className = "foot-meta";
            badgeSpan.textContent = "其他宽带";
          }
          info.appendChild(badgeSpan);
          item.appendChild(info);

          const delBtn = previousButtons.get(e.name) || document.createElement("button");
          delBtn.className = "g-danger-btn g-btn-xs";
          delBtn.type = "button";
          delBtn.setAttribute("data-del-conn", e.name || "");
          delBtn.title = e.canSafeDelete
            ? "备份后从系统中安全删除此旧连接"
            : "当前宽带仍依赖此连接的密码，请先补输密码解耦";
          delBtn.disabled = !e.canSafeDelete;
          if (delBtn.disabled) disarmButton(delBtn);
          if (delBtn.dataset.armed !== "1") delBtn.textContent = "安全删除";
          item.appendChild(delBtn);

          listEl.appendChild(item);
        });
        if (listEl.contains(activeButton) && !activeButton.disabled) activeButton.focus({ preventScroll: true });
      }
    }

    // 3. 物理网卡下拉框（防刷新打断 + 拔掉拓展坞显式标注）
    const adpOpts = [{ value: "", label: "自动选择在线有线网卡" }];
    (s.adapters || []).filter((a) => a.isPhysical).forEach((a) => {
      adpOpts.push({
        value: a.name,
        label: `${a.name}（${a.status} · ${a.isWifi ? "无线" : "有线"}）`
      });
    });
    syncSelectOptions($("sel-adapter"), adpOpts, cfg.physicalAdapterName || "", (v) => `${v}（已离线或已改名）`);

    $("btn-reset-adapter").hidden = !cfg.physicalAdapterName || !s.boundAdapterMissing;

    // 4. 凭据与开关状态
    if (!formHydrated || $("dial-form").style.display === "none") {
      $("inp-username").value = s.savedUsername || "";
    }
    $("btn-clear-cred").style.display = s.hasCredential ? "inline-flex" : "none";

    setCheckedSafe("chk-autodial", !!cfg.autoDialEnabled);
    setCheckedSafe("chk-skip-other", !!cfg.skipWhenOtherPhysicalInternet);
    setCheckedSafe("chk-proxysync", !!cfg.proxySyncEnabled);
    setCheckedSafe("chk-auto-rescue", !!cfg.autoRescueDeadProxy);
    setCheckedSafe("chk-min-tray", !!cfg.minimizeToTray);
    setCheckedSafe("chk-quiet-hours", cfg.quietHoursEnabled);
    setCheckedSafe("chk-auto-reset-691", cfg.autoReset691AfterQuietHours !== false);
    $("quiet-controls").hidden = !$("chk-quiet-hours").checked;
    setInputSafe("inp-quiet-start", cfg.quietHoursStart || "23:30");
    setInputSafe("inp-quiet-end", cfg.quietHoursEnd || "06:00");
    setInputSafe("inp-delay", cfg.autostartDelaySeconds ?? 5);
    formHydrated = true;

    if (s.credentialSourceMissing) {
      $("hint-password").textContent = "凭据已失效（原宽带已删或未补录），请点「修改」重输密码";
    } else if (s.credentialMode === "dpapi") {
      $("hint-password").textContent = "DPAPI 独立加密 · " + s.savedUsername + "（与旧连接完全解耦）";
    } else if (s.credentialMode === "windows") {
      $("hint-password").textContent = s.credentialIndependent
        ? ("系统独立凭据 · " + s.savedUsername)
        : ("系统托管 · " + s.savedUsername + "（依赖「" + s.credentialSourceEntry + "」，建议补输密码解耦）");
    } else {
      $("hint-password").textContent = s.windowsHasSavedCred
        ? "检测到当前宽带已有系统凭据，可点「一键读取」"
        : "尚未为当前宽带配置独立账号密码";
    }

    $("proxy-client-sub").textContent = cfg.proxyClientPath
      ? ("已关联：" + cfg.proxyClientPath)
      : "未关联（选定后主页会出现一键联启按钮）";
    $("btn-clear-proxy-app").style.display = cfg.proxyClientPath ? "inline-flex" : "none";

    renderLogs();
  }

  function setInputSafe(id, value) {
    const input = $(id);
    if (!isControlLocked(id) && document.activeElement !== input) input.value = value;
  }

  function logKey(line) {
    return JSON.stringify([line.time, line.level, line.message]);
  }

  function filteredLogs() {
    const keyword = $("inp-log-search").value.trim().toLowerCase();
    const hiddenCounts = new Map(clearedLogCounts);
    return (snapshot?.logs || []).filter((line) => {
      const key = logKey(line);
      const count = hiddenCounts.get(key) || 0;
      if (count) {
        hiddenCounts.set(key, count - 1);
        return false;
      }
      return (!logLevel || line.level === logLevel) &&
        [line.time, line.level, line.message].join(" ").toLowerCase().includes(keyword);
    });
  }

  function renderLogs() {
    const logs = filteredLogs();
    $("log-count").textContent = logs.length + " 条日志";
    $("btn-copy-logs").disabled = logs.length === 0;
    const sig = JSON.stringify(logs);
    if (sig === lastLogsSig) return;
    lastLogsSig = sig;
    const logBox = $("log-box");
    logBox.textContent = "";
    for (const log of logs) {
      const line = document.createElement("div");
      line.className = "log-line";
      const level = ["INFO", "WARN", "ERROR"].includes(log.level) ? log.level : "INFO";
      appendText(line, "span", "log-time", log.time);
      appendText(line, "span", "log-lvl-" + level, level);
      appendText(line, "span", "", log.message);
      logBox.appendChild(line);
    }
    if (!logs.length) appendText(logBox, "div", "foot-meta", "没有可显示的日志。");
  }

  function appendText(parent, tag, className, text) {
    const el = document.createElement(tag);
    el.className = className;
    el.textContent = text || "";
    parent.appendChild(el);
    return el;
  }

  function updateBackups(entries) {
    if (JSON.stringify(entries) === JSON.stringify(backups)) return;
    backups = entries;
    const list = $("backup-list");
    list.textContent = "";
    if (!entries.length) appendText(list, "div", "foot-meta", "暂无历史备份。");
    for (const item of entries) {
      const row = document.createElement("div");
      row.className = "backup-row";
      const info = document.createElement("div");
      const title = document.createElement("div");
      title.className = "backup-tags";
      appendText(title, "strong", "num", item.displayTime);
      if (item.note) appendText(title, "span", "pill-tag", item.note);
      info.appendChild(title);
      const tags = document.createElement("div");
      tags.className = "backup-tags";
      if (item.hasConfig) appendText(tags, "span", "pill-tag", "配置");
      if (item.hasProxy) appendText(tags, "span", "pill-tag", "代理");
      if (item.hasPhonebook) appendText(tags, "span", "pill-tag", "电话簿");
      appendText(tags, "span", "foot-meta num", (item.sizeBytes / 1024).toFixed(1) + " KB");
      info.appendChild(tags);
      row.appendChild(info);

      const restoreKind = item.restorablePhonebook ? "phonebook" : "latest";
      const btn = appendText(row, "button", "g-outline-btn", "还原此备份");
      btn.type = "button";
      btn.disabled = !item.restorablePhonebook && !item.restorableLatest;
      btn.title = item.restorablePhonebook ? "还原此备份（含电话簿）" : "还原此备份的可用配置与代理数据";
      btn.addEventListener("click", () => armAndRun(btn, "再点确认还原", "再次点击将还原 " + item.displayTime + " 的备份。", () =>
        invoke("restoreBackup", { backupId: item.id, restoreKind }, btn)));
      list.appendChild(row);
    }
  }

  document.querySelectorAll("[data-log-level]").forEach((btn) => btn.addEventListener("click", () => {
    logLevel = btn.dataset.logLevel;
    document.querySelectorAll("[data-log-level]").forEach((item) => item.setAttribute("aria-pressed", String(item === btn)));
    renderLogs();
  }));
  $("inp-log-search").addEventListener("input", renderLogs);
  $("btn-clear-log-view").addEventListener("click", (e) => {
    if (clearedLogCounts) {
      clearedLogCounts = null;
    } else {
      clearedLogCounts = new Map();
      for (const line of snapshot?.logs || []) {
        const key = logKey(line);
        clearedLogCounts.set(key, (clearedLogCounts.get(key) || 0) + 1);
      }
    }
    e.currentTarget.textContent = clearedLogCounts ? "显示全部" : "清空视图";
    renderLogs();
  });
  $("btn-copy-logs").addEventListener("click", async () => {
    const content = filteredLogs().map((line) => [line.time, line.level, line.message].join(" ")).join("\n");
    if (!content) return;
    try {
      await navigator.clipboard.writeText(content);
    } catch (_) {
      const active = document.activeElement;
      const field = document.createElement("textarea");
      field.value = content;
      field.readOnly = true;
      field.className = "clipboard-field";
      document.body.appendChild(field);
      field.select();
      let copied = false;
      try { copied = document.execCommand("copy"); } catch (_) {}
      field.remove();
      if (active) active.focus({ preventScroll: true });
      if (!copied) {
        showToast("复制失败，请选择日志文字后手动复制。", true);
        return;
      }
    }
    showToast("已复制当前筛选的日志。");
  });

  // Navigation & Global Events
  function bindArrowNavigation(container, selector) {
    container.addEventListener("keydown", (e) => {
      if (e.key !== "ArrowLeft" && e.key !== "ArrowRight") return;
      const buttons = Array.from(container.querySelectorAll(selector));
      const index = buttons.indexOf(e.target);
      if (index < 0) return;
      e.preventDefault();
      const next = buttons[(index + buttons.length + (e.key === "ArrowRight" ? 1 : -1)) % buttons.length];
      next.click();
      next.focus();
    });
  }

  const tablist = document.querySelector(".seg-nav");
  tablist.querySelectorAll(".seg-btn").forEach((btn) => btn.addEventListener("click", () => switchTab(btn.dataset.tab)));
  bindArrowNavigation(tablist, ".seg-btn");
  bindArrowNavigation(document.querySelector("[role=radiogroup]"), ".mode-tile");
  $("btn-goto-proxy").addEventListener("click", () => switchTab("proxy"));
  $("btn-refresh").addEventListener("click", (e) => invoke("getSnapshot", {}, e.currentTarget));
  $("btn-theme").addEventListener("click", () => {
    const next = document.documentElement.getAttribute("data-theme") === "dark" ? "light" : "dark";
    applyTheme(next);
    invoke("setTheme", { theme: next });
  });

  // Onboarding clicks
  $("step-1").addEventListener("click", () => {
    switchTab("settings");
    if (!(snapshot?.phonebookEntries || []).some((entry) => entry.isPppoe !== false)) {
      setCreateFormOpen(true);
    } else {
      const select = $("sel-connection");
      select.focus({ preventScroll: true });
      select.scrollIntoView({ behavior: "smooth", block: "nearest" });
    }
  });
  $("step-2").addEventListener("click", () => {
    if ($("step-2").classList.contains("done")) return;
    if (snapshot && snapshot.windowsHasSavedCred) invoke("importSystemCredential", {});
    else openCredentialEditor(snapshot ? snapshot.savedUsername : "", false);
  });
  $("step-3").addEventListener("click", () => {
    if ($("step-3").classList.contains("done")) return;
    const curMode = (snapshot && snapshot.config && snapshot.config.bootMode) || "oneshot";
    saveBootFromHome(curMode, true);
  });

  $("btn-dismiss-onboard").addEventListener("click", () => {
    onboardDismissed = true;
    try { localStorage.setItem("yelink_onboard_dismissed", "1"); } catch (_) {}
    $("onboard-bar").style.display = "none";
  });

  $("btn-launch-proxy").addEventListener("click", (e) => invoke("launchProxyAndSync", {}, e.currentTarget));
  $("btn-master-dial").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    const mode = btn.dataset.mode;
    if (mode === "disconnect" || mode === "cancel") {
      if (mode === "cancel" && dialInFlight) dialCancelRequested = true;
      await invoke("disconnectNow", {}, btn);
      return;
    }
    if (!snapshot || dialInFlight) return;
    dialCancelRequested = false;
    dialInFlight = true;
    dialStartedAt = Date.now();
    renderHome(snapshot);
    const timer = setInterval(renderDialLabel, 1000);
    try {
      const resp = await callHost("dialNow");
      if (resp.snapshot) applySnapshotIfFresh(resp.snapshot);
      if (resp.message && !dialCancelRequested) showToast(resp.message, !resp.ok);
    } catch (error) {
      if (!dialCancelRequested) showToast(error.message || "拨号失败，请重试。", true);
    } finally {
      clearInterval(timer);
      dialInFlight = false;
      dialCancelRequested = false;
      if (snapshot) renderHome(snapshot);
    }
  });

  // 第一性原理：切换开机模式只改 bootMode，不静默覆盖“缩进托盘”且不无故卸载未开启的计划任务
  async function saveBootFromHome(newMode, newAutostart) {
    const payload = {};
    if (newMode !== undefined) payload.bootMode = newMode;
    if (newAutostart !== undefined) {
      if (newAutostart && snapshot && !snapshot.hasCredential) {
        $("home-chk-autostart").checked = false;
        showToast(snapshot.windowsHasSavedCred ? "请先点「一键读取」或配置宽带密码，再开启开机直连。" : "请先配置宽带账号密码，再开启开机直连。", true);
        return;
      }
      payload.autostartEnabled = newAutostart;
    }
    const ids = [];
    if (newMode !== undefined) {
      renderBootMode(newMode);
      ids.push("mode-oneshot", "mode-daemon");
    }
    if (newAutostart !== undefined) ids.push("home-chk-autostart");
    await saveLockedSettings(ids, payload);
  }

  function renderBootMode(mode) {
    for (const btn of [$("mode-oneshot"), $("mode-daemon")]) {
      const active = btn.dataset.mode === mode;
      btn.classList.toggle("active", active);
      btn.setAttribute("aria-checked", String(active));
      btn.tabIndex = active ? 0 : -1;
    }
  }

  async function saveLockedSettings(ids, payload) {
    const locks = ids.map((id) => lockControl(id, Infinity));
    try {
      return await invoke("saveSettings", payload);
    } finally {
      ids.forEach((id, index) => {
        if (controlLocks.get(id) === locks[index]) controlLocks.delete(id);
      });
      renderAll();
    }
  }

  $("mode-oneshot").addEventListener("click", () => saveBootFromHome("oneshot", undefined));
  $("mode-daemon").addEventListener("click", () => saveBootFromHome("daemon", undefined));
  $("home-chk-autostart").addEventListener("change", (e) => {
    saveBootFromHome(undefined, e.target.checked);
  });

  function disarmButton(btn) {
    const arm = buttonArms.get(btn);
    if (!arm) return;
    clearTimeout(arm.timer);
    buttonArms.delete(btn);
    delete btn.dataset.armed;
    btn.textContent = arm.original;
  }

  function armButton(btn, armedLabel, timeoutMs = 5000, intent = armedLabel) {
    const current = buttonArms.get(btn);
    disarmButton(btn);
    if (current?.intent === intent) return true;
    const original = btn.textContent;
    btn.dataset.armed = "1";
    btn.textContent = armedLabel;
    buttonArms.set(btn, { original, intent, timer: setTimeout(() => disarmButton(btn), timeoutMs) });
    return false;
  }

  function setActionButton(btn, action, label) {
    if (btn.dataset.action !== action) disarmButton(btn);
    btn.dataset.action = action;
    if (btn.dataset.armed !== "1") {
      if (btn.textContent !== label) btn.textContent = label;
    }
  }

  function armAndRun(btn, armedText, warning, run, intent = armedText) {
    if (armButton(btn, armedText, 5000, intent)) return run();
    showToast(warning);
  }

  function handleDynamicAction(act, btn) {
    if (!act) return;
    if (act === "gotoSettings") { switchTab("settings"); return; }
    if (act === "openCredEditor") { openCredentialEditor(snapshot ? snapshot.savedUsername : "", true); return; }
    if (act === "probeFromHome") {
      switchTab("proxy");
      const probe = $("btn-probe-net");
      probe.focus();
      if (!probe.disabled) armProbe(probe);
      return;
    }
    if (act === "switchPppoeNow") {
      const oldName = (snapshot && snapshot.rasStatus && snapshot.rasStatus.activeOtherPppoe) || "当前旧宽带";
      armAndRun(btn, "再点确认切换", "再次点击将先断开「" + oldName + "」，再切换到当前宽带。", () => invoke(act, {}, btn), JSON.stringify([oldName, snapshot?.config.connectionName]));
      return;
    }
    if (act === "migrateToEnglish") {
      const curCn = (snapshot && snapshot.config && snapshot.config.connectionName) || "中文宽带";
      armAndRun(btn, "再点确认迁移", "再次点击将备份后把「" + curCn + "」克隆为 Broadband 并切换目标。", () => invoke(act, { sourceConnection: curCn, targetConnection: "Broadband" }, btn), curCn);
      return;
    }
    if (act === "rescueDeadProxy") {
      armAndRun(btn, "再点确认救网", "再次点击将备份并清空系统代理与 PAC，切回本地直连。", () => invoke(act, {}, btn));
      return;
    }
    if (act === "cleanMojibake") { confirmCleanMojibake(btn); return; }
    invoke(act, act === "toggleDaemonPause" ? { paused: false } : {}, btn);
  }

  $("btn-home-cred-action").addEventListener("click", (e) => handleDynamicAction(e.currentTarget.dataset.action, e.currentTarget));
  $("btn-home-fix").addEventListener("click", (e) => handleDynamicAction(e.currentTarget.dataset.action, e.currentTarget));
  $("home-alert-btn").addEventListener("click", (e) => handleDynamicAction(e.currentTarget.dataset.action, e.currentTarget));

  $("btn-proxy-sync").addEventListener("click", (e) => invoke("syncProxyNow", {}, e.currentTarget));
  $("btn-rescue-proxy").addEventListener("click", (e) => handleDynamicAction("rescueDeadProxy", e.currentTarget));
  $("btn-copy-diag").addEventListener("click", (e) => invoke("copyDiagnosticCard", {}, e.currentTarget));

  function confirmCleanMojibake(btn) {
    const px = snapshot?.proxyDiag || {};
    const confirmed = px.mojibakeEntries || [];
    const orphans = px.orphanNonAsciiEntries || [];
    const includeOrphanNonAscii = confirmed.length === 0 && orphans.length > 0;
    const entries = includeOrphanNonAscii ? orphans : confirmed;
    const label = includeOrphanNonAscii ? "再点确认清理孤立项" : "再点确认清理";
    const warning = entries.length ? "再次点击将备份并清理：" + entries.join("、") : "再次点击将备份并检查异常代理项。";
    armAndRun(btn, label, warning, () => invoke("cleanMojibake", { includeOrphanNonAscii }, btn),
      JSON.stringify([includeOrphanNonAscii, entries]));
  }

  $("btn-clean-mojibake").addEventListener("click", (e) => confirmCleanMojibake(e.currentTarget));
  function confirmLatestRestore(btn, restoreKind, backupTime) {
    armAndRun(btn, "再点确认回滚", "再次点击将还原最近一次可用备份。", () =>
      invoke("restoreBackup", { restoreKind }, btn), backupTime);
  }
  $("btn-restore-backup").addEventListener("click", (e) =>
    confirmLatestRestore(e.currentTarget, "latest", snapshot?.proxyDiag.latestBackupTime));
  $("btn-restore-pbk").addEventListener("click", (e) =>
    confirmLatestRestore(e.currentTarget, "phonebook", snapshot?.proxyDiag.latestPhonebookBackupTime));
  $("btn-migrate").addEventListener("click", (e) => {
    const btn = e.currentTarget;
    const src = $("sel-migrate-src").value;
    const dst = $("inp-migrate-dst").value.trim() || "Broadband";
    if (src) armAndRun(btn, "再点确认迁移", "再次点击将备份并把「" + src + "」迁移到「" + dst + "」。", () =>
      invoke("migrateToEnglish", { sourceConnection: src, targetConnection: dst }, btn), JSON.stringify([src, dst]));
  });

  $("btn-create-backup").addEventListener("click", (e) => invoke("createManualBackup", {}, e.currentTarget));
  $("backup-history").addEventListener("toggle", async (e) => {
    if (!e.currentTarget.open) return;
    if (!backups) $("backup-list").textContent = "正在读取备份…";
    const resp = await invoke("listBackups");
    if (!resp.ok && !backups) $("backup-list").textContent = "读取失败，请收起后重新展开。";
  });

  let probeConfirmedFor = "";
  function probeUrls() {
    const cfg = snapshot?.config || {};
    return [cfg.directProbeUrl, cfg.proxyProbeUrl];
  }
  function armProbe(btn) {
    const urls = probeUrls();
    const intent = JSON.stringify(urls);
    disarmButton(btn);
    armButton(btn, "确认外连探测", 6000, intent);
    const hosts = Array.from(new Set(urls.map((url) => {
      try { return new URL(url).hostname; } catch (_) { return ""; }
    }).filter(Boolean)));
    showToast("出口探测将访问" + (hosts.length ? " " + hosts.join(" 与 ") : "已配置的探测地址") + "，再次点击开始。");
  }
  $("btn-probe-net").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    const intent = JSON.stringify(probeUrls());
    const arm = buttonArms.get(btn);
    if (arm?.intent !== intent && (arm || probeConfirmedFor !== intent)) {
      armProbe(btn);
      return;
    }
    disarmButton(btn);
    probeConfirmedFor = intent;
    btn.textContent = "探测中…";
    const resp = await invoke("probeConnectivity", {}, btn);
    btn.textContent = "测出口";
    if (resp && resp.probe) {
      const pr = resp.probe;
      $("probe-banner").style.display = "flex";
      $("probe-direct-dot").className = "node-led " + (pr.directOk ? "ok" : "error");
      $("probe-direct-val").textContent = pr.directNote;
      $("probe-proxy-dot").className = "node-led " + (pr.proxyOk ? (pr.proxySyncWarning ? "warn" : "ok") : "warn");
      $("probe-proxy-val").textContent = pr.proxyNote;
      const ipv6 = snapshot && snapshot.rasStatus ? snapshot.rasStatus.ipv6 : "";
      $("probe-ipv6-val").textContent = ipv6 ? "已分配" : "未分配";
    }
  });

  // 自定义名称新建宽带
  function setCreateFormOpen(open) {
    $("create-conn-form").style.display = open ? "block" : "none";
    $("btn-create-broadband").setAttribute("aria-expanded", String(open));
    if (open) {
      $("inp-new-conn").focus();
      $("inp-new-conn").select();
    }
  }
  $("btn-create-broadband").addEventListener("click", () => setCreateFormOpen($("create-conn-form").style.display === "none"));
  $("btn-cancel-create").addEventListener("click", () => {
    setCreateFormOpen(false);
    $("btn-create-broadband").focus();
  });
  $("create-conn-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const targetName = $("inp-new-conn").value.trim() || "Broadband";
    const resp = await invoke("createBroadband", { targetConnection: targetName }, $("btn-confirm-create"));
    if (resp && resp.ok) {
      setCreateFormOpen(false);
      openCredentialEditor("", false);
    }
  });

  // 安全删除旧宽带（事件委托 + 二次点击防误触）
  $("legacy-conn-list").addEventListener("click", (e) => {
    const btn = e.target.closest("[data-del-conn]");
    if (!btn || btn.disabled) return;
    const name = btn.getAttribute("data-del-conn");
    if (!name) return;
    armAndRun(btn, "再点确认删除", "再次点击将备份后删除旧宽带「" + name + "」。", () =>
      invoke("deleteConnection", { connectionName: name }, btn));
  });

  $("btn-import-sys-cred").addEventListener("click", async (e) => {
    const resp = await invoke("importSystemCredential", { connectionName: $("sel-connection").value }, e.currentTarget);
    if (resp && resp.ok && resp.snapshot && !resp.needPasswordUser) {
      $("inp-username").value = resp.snapshot.savedUsername || "";
      $("inp-password").value = "";
    }
  });
  $("btn-clear-cred").addEventListener("click", (e) => {
    const btn = e.currentTarget;
    armAndRun(btn, "再点确认清除", "再次点击将清除 YeLink 已保存的凭据。", async () => {
      const resp = await invoke("clearCredential", {}, btn);
      if (resp.ok) {
        $("inp-username").value = "";
        $("inp-password").value = "";
        setPasswordVisible(false);
      }
    });
  });

  $("btn-desktop-shortcut").addEventListener("click", (e) => invoke("createDesktopSyncShortcut", {}, e.currentTarget));
  $("btn-pick-proxy-app").addEventListener("click", (e) => invoke("pickProxyClient", {}, e.currentTarget));
  $("btn-clear-proxy-app").addEventListener("click", (e) => invoke("saveSettings", { clearProxyClient: true }, e.currentTarget));
  $("btn-open-win-dial").addEventListener("click", () => invoke("openDialSettings"));
  $("btn-open-folder").addEventListener("click", () => invoke("openDataFolder"));
  $("btn-reset-config").addEventListener("click", (e) => {
    const btn = e.currentTarget;
    armAndRun(btn, "再点确认重置", "再次点击将清空 YeLink 配置与已存凭据（保留系统宽带和备份）。", () =>
      invoke("resetAppConfig", {}, btn));
  });
  $("btn-quit-app").addEventListener("click", () => invoke("quitApp"));

  $("btn-toggle-cred-edit").addEventListener("click", () => {
    if ($("dial-form").style.display === "none") openCredentialEditor("", false);
    else closeCredentialEditor();
  });
  $("btn-toggle-password").addEventListener("click", () => setPasswordVisible($("inp-password").type === "password"));
  $("view-settings").addEventListener("keydown", (e) => {
    if (e.key !== "Escape") return;
    const inCreate = $("create-conn-form").contains(e.target);
    if (!inCreate && $("dial-form").style.display !== "none") {
      e.preventDefault();
      closeCredentialEditor();
      $("btn-toggle-cred-edit").focus();
    } else if ($("create-conn-form").style.display !== "none") {
      e.preventDefault();
      setCreateFormOpen(false);
      $("btn-create-broadband").focus();
    }
  });

  const settingsFields = {
    "sel-connection": "connectionName",
    "sel-adapter": "physicalAdapterName",
    "chk-autodial": "autoDialEnabled",
    "chk-skip-other": "skipWhenOtherPhysicalInternet",
    "chk-proxysync": "proxySyncEnabled",
    "chk-auto-rescue": "autoRescueDeadProxy",
    "chk-min-tray": "minimizeToTray",
    "inp-delay": "autostartDelaySeconds",
    "chk-quiet-hours": "quietHoursEnabled",
    "inp-quiet-start": "quietHoursStart",
    "inp-quiet-end": "quietHoursEnd",
    "chk-auto-reset-691": "autoReset691AfterQuietHours"
  };
  for (const [id, field] of Object.entries(settingsFields)) {
    const control = $(id);
    control.addEventListener("change", () => {
      if (id === "chk-quiet-hours") $("quiet-controls").hidden = !control.checked;
      let value = control.type === "checkbox" ? control.checked : control.value;
      if (control.type === "time" && !control.value) {
        control.value = snapshot?.config[field] || (id === "inp-quiet-start" ? "23:30" : "06:00");
        return;
      }
      if (control.type === "number") {
        const delay = parseInt(value, 10);
        value = Number.isNaN(delay) ? 5 : Math.max(0, Math.min(120, delay));
        control.value = value;
      }
      saveLockedSettings([id], { [field]: value });
    });
    if (control.type === "time" || control.type === "number") {
      control.addEventListener("input", () => lockControl(id));
    }
    control.addEventListener("blur", () => {
      if (snapshot) renderSettings(snapshot);
    });
  }
  $("btn-reset-adapter").addEventListener("click", (e) => invoke("resetBoundAdapterToAuto", {}, e.currentTarget));

  $("dial-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    setPasswordVisible(false);
    const resp = await invoke("saveSettings", {
      username: $("inp-username").value.trim(),
      password: $("inp-password").value
    }, $("btn-save-settings"));
    if (resp.ok) {
      closeCredentialEditor();
      $("btn-toggle-cred-edit").focus();
    }
  });

  function runPreviewAction(action, payload) {
    if (action === "dialNow") {
      return new Promise((resolve) => {
        setTimeout(() => {
          if (dialCancelRequested) {
            resolve({ ok: false, message: "拨号已取消" });
          } else {
            previewState.rasStatus.connected = true;
            previewState.sessionStats.currentSessionSeconds = 0;
            previewState.manualPauseActive = false;
            previewState.daemonState = "在线守护中";
            resolve({ ok: true, message: "预览模式：已拨号", snapshot: previewState });
          }
        }, 4000);
      });
    }

    const s = previewState;
    const resp = { ok: true, message: "预览模式：操作完成", snapshot: s };
    switch (action) {
      case "getSnapshot":
        resp.message = "";
        break;
      case "setTheme":
      case "saveSettings": {
        const patch = { ...payload };
        if (patch.username) {
          s.savedUsername = patch.username;
          s.hasCredential = true;
        }
        delete patch.username;
        delete patch.password;
        Object.assign(s.config, patch);
        if ("autostartEnabled" in patch) s.autostartInstalled = patch.autostartEnabled;
        break;
      }
      case "listBackups":
        resp.message = "";
        resp.backups = s.backups;
        break;
      case "createManualBackup":
        s.backups = [{
          id: "preview-" + Date.now(), displayTime: new Date().toLocaleString("zh-CN"),
          note: "手动快照", hasConfig: true, hasProxy: true, hasPhonebook: true,
          restorableLatest: true, restorablePhonebook: true, sizeBytes: 18400
        }, ...s.backups];
        resp.backups = s.backups;
        resp.message = "已创建手动备份。";
        break;
      case "restoreBackup":
        resp.backups = s.backups;
        resp.message = "预览模式：已还原备份";
        break;
      case "disconnectNow":
        s.rasStatus.connected = false;
        s.manualPauseActive = true;
        s.daemonState = "已手动断开（点立即拨号恢复）";
        s.sessionStats.lastDisconnectReason = "手动断开";
        s.sessionStats.lastDisconnectTime = new Date().toLocaleTimeString("zh-CN");
        break;
      case "toggleDaemonPause":
        s.manualPauseActive = payload.paused ?? !s.manualPauseActive;
        break;
      case "resetAuthLockout":
        s.authLockoutPaused = false;
        break;
      case "dismissAutoRepairedNotice":
        s.autoRepairedNotice = "";
        break;
      case "resetBoundAdapterToAuto":
        s.config.physicalAdapterName = "";
        s.boundAdapterMissing = false;
        break;
      case "clearCredential":
        s.hasCredential = false;
        s.savedUsername = "";
        break;
      case "resetAppConfig":
        previewState = getPreviewSnapshot();
        previewState.hasCredential = false;
        previewState.savedUsername = "";
        previewState.autostartInstalled = false;
        resp.snapshot = previewState;
        break;
      case "probeConnectivity":
        resp.probe = { directOk: true, directNote: "HTTP 200 · 43 ms", proxyOk: false, proxyNote: "系统代理未启用" };
        break;
    }
    return resp;
  }

  function getPreviewSnapshot() {
    return {
      version: "1.8.0",
      config: {
        connectionName: "Broadband",
        autoDialEnabled: true,
        proxySyncEnabled: false,
        autoRescueDeadProxy: false,
        proxyClientPath: "",
        physicalAdapterName: "",
        skipWhenOtherPhysicalInternet: true,
        autostartDelaySeconds: 5,
        bootMode: "oneshot",
        minimizeToTray: false,
        quietHoursEnabled: false,
        quietHoursStart: "23:30",
        quietHoursEnd: "06:00",
        autoReset691AfterQuietHours: true,
        directProbeUrl: "http://www.msftconnecttest.com/connecttest.txt",
        proxyProbeUrl: "https://www.cloudflare.com/cdn-cgi/trace",
        theme: "light"
      },
      hasCredential: true,
      savedUsername: "20260001",
      windowsHasSavedCred: true,
      windowsSavedUsername: "20260001",
      credentialMode: "dpapi",
      credentialIndependent: true,
      credentialSourceEntry: "",
      credentialSourceMissing: false,
      currentConnectionExists: true,
      rasStatus: { connected: true, stateCode: 8192, stateText: "已连接", ipv4: "100.65.239.50", ipv6: "", connectionName: "Broadband", activeOtherPppoe: "" },
      phonebookEntries: [
        { name: "Broadband", hasNonAscii: false, isPppoe: true, roleTag: "current", canSafeDelete: false, hasSavedCredential: true },
        { name: "宽带连接", hasNonAscii: true, isPppoe: true, roleTag: "safe-delete", canSafeDelete: true, hasSavedCredential: true }
      ],
      chineseEntries: ["宽带连接"],
      adapters: [
        { name: "以太网", status: "Up", isPhysical: true, isWifi: false },
        { name: "WLAN", status: "Down", isPhysical: true, isWifi: true }
      ],
      proxyDiag: {
        systemProxyEnabled: false,
        systemProxyServer: "",
        systemAutoConfigUrl: "",
        hasEffectiveSystemProxy: false,
        proxyPortListening: false,
        pppoeEntryExists: true,
        pppoeProxyEnabled: false,
        pppoeProxyServer: "",
        pppoePacUrl: "",
        isSynced: true,
        syncDetail: "系统未开代理，宽带连接为直连（一致）。",
        mojibakeEntries: [],
        connectionEntries: [
          { name: "DefaultConnectionSettings", flags: 1, proxyEnabled: false, proxyServer: "", isMojibake: false },
          { name: "Broadband", flags: 1, proxyEnabled: false, proxyServer: "", isMojibake: false }
        ],
        hasBackup: true,
        latestBackupTime: "20261204_160000",
        hasPhonebookBackup: true,
        latestPhonebookBackupTime: "20261203_211000"
      },
      autostartInstalled: true,
      autostartPathMismatch: false,
      conflictingDialer: "",
      daemonState: "在线守护中",
      quietHoursActive: false,
      quietHoursSummary: "",
      sessionStats: {
        currentSessionSeconds: 5040, todayReconnects: 2, todayDrops: 1,
        lastDisconnectReason: "线路掉线", lastDisconnectTime: "2026-12-04 14:36:00"
      },
      backups: [
        { id: "20261204_160000", displayTime: "2026-12-04 16:00:00", note: "手动快照",
          hasConfig: true, hasProxy: true, hasPhonebook: false, restorableLatest: true, sizeBytes: 9800 },
        { id: "20261203_211000", displayTime: "2026-12-03 21:10:00", note: "迁移前备份",
          hasConfig: true, hasProxy: true, hasPhonebook: true, restorableLatest: true, restorablePhonebook: true, sizeBytes: 18400 }
      ],
      logs: [
        { time: "16:00:12", level: "INFO", message: "YeLink v1.8.0 启动，检测到 Broadband 已在线。" },
        { time: "14:36:10", level: "WARN", message: "检测到宽带掉线，准备重新连接。" },
        { time: "14:36:02", level: "ERROR", message: "拨号认证失败（691），已进入重试冷却。" }
      ]
    };
  }

  if (isHost) {
    invoke("getSnapshot");
  } else {
    previewState = getPreviewSnapshot();
    snapshot = previewState;
    renderAll();
  }
})();
