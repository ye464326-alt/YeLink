(function () {
  const isHost = !!(window.chrome && window.chrome.webview);
  let snapshot = null;
  let lastSnapshotSeq = 0;
  let dialInFlight = false;
  let onboardDismissed = false;
  try { onboardDismissed = localStorage.getItem("yelink_onboard_dismissed") === "1"; } catch (_) {}
  const controlLocks = new Map();
  let pending = new Map();

  function lockControl(id, ms) {
    controlLocks.set(id, Date.now() + (ms || 2500));
  }
  function isControlLocked(id) {
    const until = controlLocks.get(id);
    if (!until) return false;
    if (Date.now() > until) { controlLocks.delete(id); return false; }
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
  let previewTheme = "light";
  const selectSignatures = new WeakMap();
  let lastLogsSig = "";
  let lastConnTableSig = "";
  let lastLegacySig = "";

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
      if (action === "setTheme" && payload && payload.theme) {
        previewTheme = payload.theme;
        return Promise.resolve({ ok: true, message: "", snapshot: getPreviewSnapshot() });
      }
      return Promise.resolve({ ok: true, message: "预览模式：已执行 " + action, snapshot: getPreviewSnapshot() });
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
      if (resp.snapshot) {
        applySnapshotIfFresh(resp.snapshot);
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
        applySnapshotIfFresh(resp.snapshot);
      }
      if (resp.message) showToast(resp.message, !resp.ok);
      if (resp.ok && resp.needPasswordUser !== undefined && resp.needPasswordUser !== null && resp.needPasswordUser !== "") {
        openCredentialEditor(resp.needPasswordUser, true);
      }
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

  function openCredentialEditor(prefillUser, focusPassword) {
    switchTab("settings");
    const f = $("dial-form");
    f.style.display = "block";
    $("btn-toggle-cred-edit").textContent = "收起";
    if (prefillUser) $("inp-username").value = prefillUser;
    $("inp-password").value = "";
    setTimeout(() => {
      if (focusPassword && $("inp-username").value.trim()) $("inp-password").focus();
      else $("inp-username").focus();
    }, 60);
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme === "dark" ? "dark" : "light");
  }

  function escapeHtml(str) {
    return String(str || "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  /**
   * 流畅防打断下拉框同步：
   * 1. 用户正在展开/聚焦下拉框时不重建 DOM
   * 2. 选项集合未变化时不重写 innerHTML
   * 3. 后端绑定值缺失时显式渲染“已缺失/未插入”项，杜绝“显示值 ≠ 生效值”
   */
  function syncSelectOptions(selectEl, options, desiredValue, missingLabelFn) {
    if (!selectEl) return;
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
      selectEl.innerHTML = "";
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
    $("brand-version").textContent = "v" + (s.version || "1.6");

    const px = s.proxyDiag || {};
    const proxySyncOn = !!cfg.proxySyncEnabled;
    const hasSysProxy = !!px.hasEffectiveSystemProxy || !!px.systemProxyEnabled || !!px.systemAutoConfigUrl;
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
    const hasSysProxy = !!px.hasEffectiveSystemProxy || !!px.systemProxyEnabled || !!px.systemAutoConfigUrl;
    const deadProxy = !!px.proxyAllRoutesFailed;
    const directResidual = !proxySyncOn && !!px.pppoeProxyEnabled;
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

    const isDialingNow = !!s.isDialing || dialInFlight;
    if (ras.queryFailed) {
      pill.className = "status-chip warn";
      $("home-status-badge").textContent = "RAS 状态不可读";
      $("home-headline").textContent = "系统拨号状态查询失败";
      $("home-subline").textContent = "错误码：" + (ras.queryErrorCode || "未知") + "  ·  已暂停自动重拨以防误判";
      masterBtn.className = "master-pill";
      $("master-btn-text").textContent = isDialingNow ? "取消拨号" : "立即拨号";
      masterBtn.dataset.mode = isDialingNow ? "cancel" : "dial";
    } else if (ras.connected) {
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
      masterBtn.className = "master-pill connected";
      $("master-btn-text").textContent = "断开宽带";
      masterBtn.dataset.mode = "disconnect";
    } else if (isDialingNow) {
      pill.className = "status-chip warn";
      $("home-status-badge").textContent = "正在拨号…";
      $("home-headline").textContent = "正在连接 " + (cfg.connectionName || "Broadband");
      $("home-subline").textContent = "点击右侧可立即取消本次拨号并暂停重连";
      masterBtn.className = "master-pill connected";
      $("master-btn-text").textContent = "取消拨号";
      masterBtn.dataset.mode = "cancel";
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
      masterBtn.className = "master-pill";
      $("master-btn-text").textContent = "立即拨号";
      masterBtn.dataset.mode = "dial";
    }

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

    // Left Card: Boot mode
    const isDaemon = cfg.bootMode === "daemon";
    $("mode-oneshot").classList.toggle("active", !isDaemon);
    $("mode-oneshot").setAttribute("aria-checked", String(!isDaemon));
    $("mode-daemon").classList.toggle("active", isDaemon);
    $("mode-daemon").setAttribute("aria-checked", String(isDaemon));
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

    // Right Card: Network Route & Health Verdict
    const hPill = $("home-health-pill");
    const fixBtn = $("btn-home-fix");
    if (deadProxy) {
      hPill.className = "pill-tag error";
      hPill.textContent = "死代理警报";
      $("home-verdict-title").textContent = "代理端口未监听，可能导致无法上网";
      $("home-verdict-desc").textContent = "系统代理指向 " + sysProxyLabel + " 但代理客户端未运行。";
      fixBtn.textContent = "一键恢复直连";
      fixBtn.dataset.action = "rescueDeadProxy";
    } else if (!proxySyncOn) {
      if (directResidual) {
        hPill.className = "pill-tag warn";
        hPill.textContent = "残留代理";
        $("home-verdict-title").textContent = "宽带连接残留旧代理，建议切回直连";
        $("home-verdict-desc").textContent = "当前为本地宽带直连模式，但宽带条目仍指向 " + (px.pppoeProxyServer || px.pppoePacUrl || "旧代理") + "。";
        fixBtn.textContent = "切回直连";
        fixBtn.dataset.action = "ensureDirectNow";
      } else {
        hPill.className = "pill-tag";
        hPill.textContent = "本地直连";
        $("home-verdict-title").textContent = "当前为本地宽带直连（默认）";
        $("home-verdict-desc").textContent = "拨号后不走代理直接上网，绝不私自改动系统代理设置。";
        fixBtn.textContent = "测连通";
        fixBtn.dataset.action = "probeFromHome";
      }
    } else if (s.chineseEntries && s.chineseEntries.includes(cfg.connectionName)) {
      hPill.className = "pill-tag error";
      hPill.textContent = "中文名风险";
      $("home-verdict-title").textContent = "开启代理同步时，中文宽带名易失效";
      $("home-verdict-desc").textContent = "建议一键克隆为独立英文 Broadband 并清理乱码。";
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

    // Conditional Alert Strip（按风险优先级展示）
    const alertBox = $("home-alert");
    const alertLed = alertBox.querySelector(".node-led");
    const alertBtn = $("home-alert-btn");
    if (s.credentialVaultCorrupted) {
      alertBox.style.display = "flex";
      alertLed.className = "node-led error";
      $("home-alert-text").textContent = s.credentialError || "加密凭据库无法解密或已损坏，已暂停回退旧凭据以防锁号，请前往「设置 → 高级工具」重置配置后重新保存密码。";
      alertBtn.style.display = "inline-flex";
      alertBtn.textContent = "去设置";
      alertBtn.dataset.action = "gotoSettings";
    } else if (s.credentialSourceMissing) {
      alertBox.style.display = "flex";
      alertLed.className = "node-led error";
      $("home-alert-text").textContent = s.credentialSourceEntry
        ? ("原凭据来源「" + s.credentialSourceEntry + "」已删除导致密码失效，请补输一次宽带密码以彻底独立。")
        : "找不到当前宽带的已保存密码（可能原连接被删或尚未补录），请补输一次密码。";
      alertBtn.style.display = "inline-flex";
      alertBtn.textContent = "去补录密码";
      alertBtn.dataset.action = "openCredEditor";
    } else if (!s.credentialIndependent && s.credentialSourceEntry) {
      alertBox.style.display = "flex";
      alertLed.className = "node-led warn";
      $("home-alert-text").textContent = "当前宽带「" + cfg.connectionName + "」的密码仍依赖旧连接「" + s.credentialSourceEntry + "」，暂勿删除旧连接；补输一次密码即可彻底解耦。";
      alertBtn.style.display = "inline-flex";
      alertBtn.textContent = "立即解耦";
      alertBtn.dataset.action = "openCredEditor";
    } else if (!s.currentConnectionExists && cfg.connectionName) {
      alertBox.style.display = "flex";
      alertLed.className = "node-led error";
      $("home-alert-text").textContent = "目标宽带「" + cfg.connectionName + "」已不在系统电话簿中，请前往设置重新选择或新建。";
      alertBtn.style.display = "inline-flex";
      alertBtn.textContent = "去设置";
      alertBtn.dataset.action = "gotoSettings";
    } else if (s.autostartInstalled && s.autostartPathMismatch) {
      alertBox.style.display = "flex";
      alertLed.className = "node-led warn";
      $("home-alert-text").textContent = "检测到 YeLink 文件夹已移动或更新版本，开机自启仍指向旧路径，点击一键修复。";
      alertBtn.style.display = "inline-flex";
      alertBtn.textContent = "修复自启路径";
      alertBtn.dataset.action = "fixAutostartPath";
    } else if (ras.activeOtherPppoe && !ras.connected) {
      alertBox.style.display = "flex";
      alertLed.className = "node-led warn";
      $("home-alert-text").textContent = "旧宽带「" + ras.activeOtherPppoe + "」正占用线路（后台已礼让暂停自动抢拨），点右侧无缝切换到「" + cfg.connectionName + "」。";
      alertBtn.style.display = "inline-flex";
      alertBtn.textContent = "无缝切换";
      alertBtn.dataset.action = "switchPppoeNow";
    } else if (s.conflictingDialer) {
      alertBox.style.display = "flex";
      alertLed.className = "node-led warn";
      $("home-alert-text").textContent = s.conflictingDialer;
      alertBtn.style.display = "none";
    } else {
      alertBox.style.display = "none";
    }
  }

  function renderProxy(s) {
    const px = s.proxyDiag;
    const hasSysProxy = !!px.hasEffectiveSystemProxy || !!px.systemProxyEnabled || !!px.systemAutoConfigUrl;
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
    const showSeparatePbk = !!px.hasPhonebookBackup && px.latestPhonebookBackupTime !== px.latestBackupTime;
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

          const delBtn = document.createElement("button");
          delBtn.className = "g-danger-btn g-btn-xs";
          delBtn.type = "button";
          delBtn.setAttribute("data-del-conn", e.name || "");
          delBtn.title = e.canSafeDelete
            ? "备份后从系统中安全删除此旧连接"
            : "当前宽带仍依赖此连接的密码，请先补输密码解耦";
          delBtn.disabled = !e.canSafeDelete;
          delBtn.textContent = "安全删除";
          item.appendChild(delBtn);

          listEl.appendChild(item);
        });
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
    if (document.activeElement !== $("inp-delay")) {
      $("inp-delay").value = cfg.autostartDelaySeconds != null ? cfg.autostartDelaySeconds : 5;
    }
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

    const logs = s.logs || [];
    $("log-count").textContent = logs.length + " 条日志";
    const logsSig = logs.length > 0 ? (logs.length + "|" + logs[0].time + "|" + logs[0].message) : "empty";
    if (logsSig !== lastLogsSig) {
      lastLogsSig = logsSig;
      const logBox = $("log-box");
      logBox.textContent = "";
      if (logs.length === 0) {
        const empty = document.createElement("div");
        empty.className = "foot-meta";
        empty.textContent = "暂无日志。";
        logBox.appendChild(empty);
      } else {
        logs.forEach((l) => {
          const line = document.createElement("div");
          line.className = "log-line";

          const tSpan = document.createElement("span");
          tSpan.className = "log-time";
          tSpan.textContent = l.time || "";
          line.appendChild(tSpan);

          const lvl = String(l.level || "INFO").replace(/[^A-Z]/g, "");
          const lvlSpan = document.createElement("span");
          lvlSpan.className = "log-lvl-" + lvl;
          lvlSpan.textContent = lvl;
          line.appendChild(lvlSpan);

          const msgSpan = document.createElement("span");
          msgSpan.textContent = l.message || "";
          line.appendChild(msgSpan);

          logBox.appendChild(line);
        });
      }
    }
  }

  // Navigation & Global Events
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
    const m = btn.dataset.mode;
    if (m === "disconnect" || m === "cancel") {
      dialInFlight = false;
      await invoke("disconnectNow", {}, btn);
      return;
    }
    // #8：拨号时不禁用主按钮，立刻切换为「取消拨号」，允许用户随时中断在途拨号
    dialInFlight = true;
    if (snapshot) renderHome(snapshot);
    try {
      await invoke("dialNow", {}, null);
    } finally {
      dialInFlight = false;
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
    await invoke("saveSettings", payload);
  }

  $("mode-oneshot").addEventListener("click", () => saveBootFromHome("oneshot", undefined));
  $("mode-daemon").addEventListener("click", () => saveBootFromHome("daemon", undefined));
  $("home-chk-autostart").addEventListener("change", (e) => {
    lockControl("home-chk-autostart", 3000);
    saveBootFromHome(undefined, e.target.checked);
  });

  function armAndRun(btn, armedText, warnToast, fn) {
    if (btn && btn.dataset.armed !== "1") {
      const origText = btn.textContent;
      btn.dataset.armed = "1";
      btn.dataset.origText = origText;
      btn.textContent = armedText;
      setTimeout(() => {
        if (btn.dataset.armed === "1") {
          btn.dataset.armed = "0";
          btn.textContent = btn.dataset.origText || origText;
        }
      }, 4500);
      showToast(warnToast);
      return;
    }
    if (btn) {
      btn.dataset.armed = "0";
      if (btn.dataset.origText) btn.textContent = btn.dataset.origText;
    }
    fn();
  }

  function handleDynamicAction(act, btn) {
    if (!act) return;
    if (act === "gotoSettings") { switchTab("settings"); return; }
    if (act === "openCredEditor") { openCredentialEditor(snapshot ? snapshot.savedUsername : "", true); return; }
    if (act === "probeFromHome") {
      switchTab("proxy");
      $("btn-probe-net").click();
      return;
    }
    if (act === "switchPppoeNow") {
      const oldName = (snapshot && snapshot.rasStatus && snapshot.rasStatus.activeOtherPppoe) || "当前旧宽带";
      armAndRun(btn, "再点确认切换", "再次点击将先断开「" + oldName + "」，再切换到当前宽带。", () => invoke(act, {}, btn));
      return;
    }
    if (act === "migrateToEnglish") {
      const curCn = (snapshot && snapshot.config && snapshot.config.connectionName) || "中文宽带";
      armAndRun(btn, "再点确认迁移", "再次点击将备份后把「" + curCn + "」克隆为 Broadband 并切换目标。", () => invoke(act, { sourceConnection: curCn, targetConnection: "Broadband" }, btn));
      return;
    }
    if (act === "rescueDeadProxy") {
      armAndRun(btn, "再点确认救网", "再次点击将备份并清空系统代理与 PAC，切回本地直连。", () => invoke(act, {}, btn));
      return;
    }
    invoke(act, {}, btn);
  }

  $("btn-home-cred-action").addEventListener("click", (e) => handleDynamicAction(e.currentTarget.dataset.action, e.currentTarget));
  $("btn-home-fix").addEventListener("click", (e) => handleDynamicAction(e.currentTarget.dataset.action, e.currentTarget));
  $("home-alert-btn").addEventListener("click", (e) => handleDynamicAction(e.currentTarget.dataset.action, e.currentTarget));

  $("btn-proxy-sync").addEventListener("click", (e) => invoke("syncProxyNow", {}, e.currentTarget));
  let rescueConfirmTimer = null;
  $("btn-rescue-proxy").addEventListener("click", (e) => {
    const btn = e.currentTarget;
    if (btn.dataset.armed !== "1") {
      btn.dataset.armed = "1";
      btn.textContent = "再点确认救网";
      clearTimeout(rescueConfirmTimer);
      rescueConfirmTimer = setTimeout(() => {
        btn.dataset.armed = "0";
        btn.textContent = "死代理救网";
      }, 4500);
      showToast("再次点击将备份并清空系统代理与 PAC，切回本地直连。");
      return;
    }
    clearTimeout(rescueConfirmTimer);
    btn.dataset.armed = "0";
    btn.textContent = "死代理救网";
    invoke("rescueDeadProxy", {}, btn);
  });
  $("btn-copy-diag").addEventListener("click", (e) => invoke("copyDiagnosticCard", {}, e.currentTarget));
  let orphanCleanTimer = null;
  $("btn-clean-mojibake").addEventListener("click", (e) => {
    const btn = e.currentTarget;
    const px = snapshot && snapshot.proxyDiag ? snapshot.proxyDiag : {};
    const hasConfirmed = px.mojibakeEntries && px.mojibakeEntries.length > 0;
    const orphans = px.orphanNonAsciiEntries || [];

    if (!hasConfirmed && orphans.length > 0) {
      if (btn.dataset.orphanArmed !== "1") {
        btn.dataset.orphanArmed = "1";
        btn.textContent = "确认清理孤立中文项";
        clearTimeout(orphanCleanTimer);
        orphanCleanTimer = setTimeout(() => {
          btn.dataset.orphanArmed = "0";
          btn.textContent = "清理乱码";
        }, 5000);
        showToast("检测到 " + orphans.length + " 条孤立中文项（" + orphans.join("、") + "），再次点击按钮确认备份后清理。");
        return;
      }
      clearTimeout(orphanCleanTimer);
      btn.dataset.orphanArmed = "0";
      btn.textContent = "清理乱码";
      invoke("cleanMojibake", { includeOrphanNonAscii: true }, btn);
      return;
    }

    invoke("cleanMojibake", { includeOrphanNonAscii: false }, btn);
  });
  $("btn-restore-backup").addEventListener("click", (e) => invoke("restoreBackup", { restoreKind: "latest" }, e.currentTarget));
  $("btn-restore-pbk").addEventListener("click", (e) => invoke("restoreBackup", { restoreKind: "phonebook" }, e.currentTarget));
  $("btn-migrate").addEventListener("click", (e) => {
    const src = $("sel-migrate-src").value;
    const dst = $("inp-migrate-dst").value.trim() || "Broadband";
    if (src) invoke("migrateToEnglish", { sourceConnection: src, targetConnection: dst }, e.currentTarget);
  });

  let probeConfirmed = false;
  let probeArmTimer = null;
  $("btn-probe-net").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    if (!probeConfirmed) {
      if (btn.dataset.probeArmed !== "1") {
        btn.dataset.probeArmed = "1";
        btn.textContent = "确认外连探测";
        clearTimeout(probeArmTimer);
        probeArmTimer = setTimeout(() => {
          btn.dataset.probeArmed = "0";
          btn.textContent = "测出口";
        }, 6000);
        showToast("出口探测将外连 msftconnecttest.com 与 cloudflare.com（可在 config.json 自定义），再次点击开始。");
        return;
      }
      clearTimeout(probeArmTimer);
      btn.dataset.probeArmed = "0";
      probeConfirmed = true;
    }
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
  $("btn-create-broadband").addEventListener("click", () => {
    const form = $("create-conn-form");
    const open = form.style.display === "none";
    form.style.display = open ? "block" : "none";
    if (open) {
      $("inp-new-conn").focus();
      $("inp-new-conn").select();
    }
  });
  $("btn-cancel-create").addEventListener("click", () => { $("create-conn-form").style.display = "none"; });
  $("create-conn-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const targetName = $("inp-new-conn").value.trim() || "Broadband";
    const resp = await invoke("createBroadband", { targetConnection: targetName }, $("btn-confirm-create"));
    if (resp && resp.ok) {
      $("create-conn-form").style.display = "none";
      openCredentialEditor("", false);
    }
  });

  // 安全删除旧宽带（事件委托 + 二次点击防误触）
  $("legacy-conn-list").addEventListener("click", (e) => {
    const btn = e.target.closest("[data-del-conn]");
    if (!btn || btn.disabled) return;
    const name = btn.getAttribute("data-del-conn");
    if (!name) return;
    if (btn.dataset.armed !== "1") {
      btn.dataset.armed = "1";
      btn.textContent = "再点确认";
      setTimeout(() => {
        if (btn.dataset.armed === "1") {
          btn.dataset.armed = "0";
          btn.textContent = "安全删除";
        }
      }, 4500);
      showToast("再次点击将备份后删除旧宽带「" + name + "」。");
      return;
    }
    btn.dataset.armed = "0";
    btn.textContent = "安全删除";
    invoke("deleteConnection", { connectionName: name }, btn);
  });

  $("btn-import-sys-cred").addEventListener("click", async (e) => {
    const resp = await invoke("importSystemCredential", { connectionName: $("sel-connection").value }, e.currentTarget);
    if (resp && resp.ok && resp.snapshot && !resp.needPasswordUser) {
      $("inp-username").value = resp.snapshot.savedUsername || "";
      $("inp-password").value = "";
    }
  });
  $("btn-clear-cred").addEventListener("click", async (e) => {
    const resp = await invoke("clearCredential", {}, e.currentTarget);
    if (resp && resp.ok) {
      $("inp-username").value = "";
      $("inp-password").value = "";
    }
  });

  $("btn-desktop-shortcut").addEventListener("click", (e) => invoke("createDesktopSyncShortcut", {}, e.currentTarget));
  $("btn-pick-proxy-app").addEventListener("click", (e) => invoke("pickProxyClient", {}, e.currentTarget));
  $("btn-clear-proxy-app").addEventListener("click", (e) => invoke("saveSettings", { clearProxyClient: true }, e.currentTarget));
  $("btn-open-win-dial").addEventListener("click", () => invoke("openDialSettings"));
  $("btn-open-folder").addEventListener("click", () => invoke("openDataFolder"));
  let resetConfirmTimer = null;
  $("btn-reset-config").addEventListener("click", async (e) => {
    const btn = e.currentTarget;
    if (btn.dataset.armed !== "1") {
      btn.dataset.armed = "1";
      btn.textContent = "再点确认重置";
      btn.className = "g-danger-btn";
      clearTimeout(resetConfirmTimer);
      resetConfirmTimer = setTimeout(() => {
        btn.dataset.armed = "0";
        btn.textContent = "重置软件配置";
        btn.className = "g-outline-btn";
      }, 4500);
      showToast("再次点击将清空 YeLink 配置与已存凭据（不影响系统宽带和备份）。");
      return;
    }
    clearTimeout(resetConfirmTimer);
    btn.dataset.armed = "0";
    btn.textContent = "重置软件配置";
    btn.className = "g-outline-btn";
    await invoke("resetAppConfig", {}, btn);
  });
  $("btn-quit-app").addEventListener("click", () => invoke("quitApp"));

  $("btn-toggle-cred-edit").addEventListener("click", () => {
    const f = $("dial-form");
    const open = f.style.display === "none";
    f.style.display = open ? "block" : "none";
    $("btn-toggle-cred-edit").textContent = open ? "收起" : "修改";
  });

  // 局部补丁保存：每个控件只提交自身字段，绝不连带覆盖其他未触碰的设置（加短期控件锁防止 5 秒推送回弹）
  $("sel-connection").addEventListener("change", () => invoke("saveSettings", { connectionName: $("sel-connection").value }));
  $("sel-adapter").addEventListener("change", () => invoke("saveSettings", { physicalAdapterName: $("sel-adapter").value }));
  $("chk-autodial").addEventListener("change", () => { lockControl("chk-autodial", 3000); invoke("saveSettings", { autoDialEnabled: $("chk-autodial").checked }); });
  $("chk-skip-other").addEventListener("change", () => { lockControl("chk-skip-other", 3000); invoke("saveSettings", { skipWhenOtherPhysicalInternet: $("chk-skip-other").checked }); });
  $("chk-proxysync").addEventListener("change", () => { lockControl("chk-proxysync", 3000); invoke("saveSettings", { proxySyncEnabled: $("chk-proxysync").checked }); });
  $("chk-auto-rescue").addEventListener("change", () => { lockControl("chk-auto-rescue", 3000); invoke("saveSettings", { autoRescueDeadProxy: $("chk-auto-rescue").checked }); });
  $("chk-min-tray").addEventListener("change", () => { lockControl("chk-min-tray", 3000); invoke("saveSettings", { minimizeToTray: $("chk-min-tray").checked }); });
  $("inp-delay").addEventListener("change", () => {
    const rawDelay = parseInt($("inp-delay").value, 10);
    const safeDelay = Number.isNaN(rawDelay) ? 5 : Math.max(0, Math.min(120, rawDelay));
    invoke("saveSettings", { autostartDelaySeconds: safeDelay });
  });

  $("dial-form").addEventListener("submit", async (e) => {
    e.preventDefault();
    const resp = await invoke("saveSettings", {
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
      version: "1.6.2",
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
        theme: previewTheme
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
        latestBackupTime: "20261201_160000",
        hasPhonebookBackup: true,
        latestPhonebookBackupTime: "20261201_160000"
      },
      autostartInstalled: true,
      autostartPathMismatch: false,
      conflictingDialer: "",
      daemonState: "在线守护中",
      logs: [
        { time: "16:00:12", level: "INFO", message: "YeLink v1.6.2 启动，检测到 Broadband 已在线（独立凭据 · 本地宽带直连）。" }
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
