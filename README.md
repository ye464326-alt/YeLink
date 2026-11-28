<p align="center">
  <img src="assets/yelink_512.png" alt="YeLink Icon" width="88" height="88" />
</p>

<h1 align="center">YeLink</h1>

<p align="center">
  Windows 10/11 校园网 PPPoE 自动拨号工具（默认本地宽带直连，可选宽带代理同步修复）
</p>

<p align="center">
  <img alt="Version" src="https://img.shields.io/badge/version-v1.5.0-0d9468?style=flat-square" />
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0f172a?style=flat-square" />
  <img alt="License" src="https://img.shields.io/badge/license-MIT-475569?style=flat-square" />
  <img alt="Zero SDK" src="https://img.shields.io/badge/build-.NET%20Framework%204%20%7C%20WebView2-1e293b?style=flat-square" />
</p>

整包不到 **1 MB**，直接调用 Windows 自带的 `.NET Framework` 和 `Edge WebView2` 运行，免装运行库、不装驱动、无需管理员权限常驻，解压后双击即可使用。

---

## 界面预览

<table>
  <tr>
    <td width="50%" align="center" valign="top">
      <img src="docs/images/01_home_light.png" alt="主页（浅色）" /><br />
      <sub>主页 · 本地宽带直连与开机模式（浅色）</sub>
    </td>
    <td width="50%" align="center" valign="top">
      <img src="docs/images/04_home_dark.png" alt="主页（深色）" /><br />
      <sub>主页 · 深色模式与 Win11 原生深色标题栏</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top">
      <img src="docs/images/02_proxy_light.png" alt="代理修护" /><br />
      <sub>代理修护 · 死代理救网、宽带迁移与脱敏诊断卡</sub>
    </td>
    <td width="50%" align="center" valign="top">
      <img src="docs/images/03_settings_light.png" alt="设置" /><br />
      <sub>设置 · 默认宽带直连、死代理自愈与可选代理同步</sub>
    </td>
  </tr>
</table>

---

## 解决什么问题

宿舍插网线使用 Windows 宽带拨号（PPPoE）时，常见三个麻烦：

1. **每次开机都要手动拨号**：平时只想插上网线直连上网，不想为了自动拨号在托盘挂一个常驻软件占内存。
2. **自动连上宽带却提示无 Internet**：系统里残留了失效的本地代理端口（如 `127.0.0.1:7897`）或软件误把代理/VPN 配置带到宽带连接上，表现成“宽带已连接但所有网页都打不开”。
3. **进阶用户开了本地代理软件却不走代理**：Windows 默认建的宽带叫中文「宽带连接」，不少代理软件改系统代理时会漏写拨号项或在注册表里写出乱码键名（如 `瀹藉甫杩炴帴`、`锟斤拷...`），导致浏览器依然全部直连。

---

## 核心功能（v1.5.0）

### 本地宽带直连优先（默认）
- **默认直连上网，不强走代理**：默认关闭「宽带代理同步」、默认开启「死代理自动恢复直连」。拨号成功后自动保证宽带使用本地直连，并自动拦截/清除未监听的失效代理端口，避免“连上宽带却无法连接 Internet”。
- **严格区分 PPPoE 宽带与 Windows VPN**：仅选用真正的 PPPoE 宽带连接（`Type=5` / `PPPoE` 设备），自动过滤电脑里已有的 VPN 条目，不会误拨 VPN。
- **两种开机模式**：
  - **拨完即退（默认）**：通过 `--boot-once` 登录后台等待有线网卡就绪 → 自动拨号 → 核对直连状态 → 连上后立刻退出，不留托盘图标、不占后台内存。
  - **常驻托盘守护**：适合线路易掉线或需要后台守护的场景，带三色状态托盘图标、掉线指数退避重连、休眠唤醒与插线重连、高校 BRAS 踢线假 691 冷却宽容。
- **读取系统托管凭据**：调用 `RasGetEntryDialParamsW` 绑定 Windows 已保存的宽带账号与系统加密密码，不用重复输密码；也支持手动输入并用 DPAPI 加密保存。
- **忽略 Wi-Fi 与虚拟网卡**：检测到已连 Wi-Fi 或手机热点时跳过拨号，并自动忽略代理软件创建的虚拟 TUN 网卡。

### 可选：宽带代理同步与修护（按需开启）
- **宽带代理实时同步（默认关闭）**：仅当你需要用本地代理软件且宽带不走代理时在「设置」中开启。开启后同样带死代理安全门禁，端口未监听时拒绝写入死代理。
- **中文宽带无损迁英文 `Broadband`**：一键克隆生成纯英文 `Broadband` 并清理注册表乱码项。每次修改前自动备份电话簿与注册表，随时可一键回滚。
- **死代理一键救网**：同时重置 Windows 默认网络与宽带连接为直连，快速恢复上网。
- **桌面免常驻同步快捷方式（`--sync-once`）**：在「设置 → 高级工具」生成桌面图标「YeLink 同步代理」，平时零后台，开代理后双击约 0.2 秒静默同步完自动退出。
- **关联代理客户端一键联启**：在「设置 → 高级工具」指定代理软件 `.exe` 后，主页顶部显示「启动代理并同步」。
- **一键复制脱敏诊断卡 & 出口测速**：自动隐藏宽带账号、密码与公网 IP 生成排障摘要，并支持直连 / 代理延迟对比实测。

---

## 快速上手

### 1. 下载便携包
前往右侧 **Releases** 页面下载最新版 `YeLink-v1.5.0-win64.zip`，解压到任意固定文件夹（如 `D:\Tools\YeLink`），双击 `YeLink.exe` 运行。

> 开源软件未购买商业代码签名，Windows SmartScreen 首次弹窗时点「更多信息 → 仍要运行」即可，也可以按文末方法在本地自行编译。

### 2. 三步完成配置（本地直连用户）
1. **确认宽带连接**：YeLink 会自动识别本机 PPPoE 宽带（无宽带时可在「设置」页点「新建」生成 `Broadband`）。纯直连用户无需迁移中文宽带名。
2. **绑定账号凭据**：在「设置」页点「一键读取」直接复用系统已存宽带凭据，或点「修改」手动输入一次账号密码。
3. **打开开机直连**：在「主页」打开「开机直连」开关，保持默认的「拨完即退」即可。

> 如需配合本地代理软件使用，再按需前往「设置」打开「宽带代理同步」，并在「代理修护」页把中文宽带迁移为 `Broadband`。

---

## 适用范围

- **适用**：Windows 10 / 11（64 位）+ PPPoE 宽带拨号环境（宿舍插网线拨号、光猫桥接拨号）。
  - *较老的精简版 Win10 如缺少 Edge WebView2 Runtime，启动时会引导前往微软官网下载。*
- **不适用**：纯网页认证（Web Portal）或 802.1X 专有客户端校园网。

---

## 命令行参数

| 参数 | 说明 |
| :--- | :--- |
| `--boot-once` | 静默等待有线网卡就绪 → 自动拨号 → 执行直连保护/出口策略后立即退出（开机计划任务默认使用） |
| `--sync-once` | 静默同步当前系统代理到宽带连接（死代理时自动切回直连）后立即退出（桌面快捷方式使用） |
| `--background` / `--tray` | 启动后直接最小化到系统托盘守护运行 |
| `--selftest` | 运行内置离线自检（DPAPI、乱码识别、电话簿克隆、VPN 过滤、默认直连策略、死代理门禁、快照与前端资源），通过返回退出码 `0` |

---

## 回滚备份与彻底卸载

- **回滚备份**：每次清理乱码、死代理救网或迁移英文宽带前，YeLink 都会在 `%LOCALAPPDATA%\YeLink\backups\<时间戳>\` 保存完整备份。在「代理修护」页点「回滚备份」即可还原电话簿与注册表。
- **彻底卸载**：在主页关闭「开机直连」→ 退出 YeLink → 删除程序目录和 `%LOCALAPPDATA%\YeLink`（不会删除系统已有的宽带连接）。

---

## 从源码自行编译

无需安装 Visual Studio 或 .NET SDK，直接用 Windows 10/11 自带的 `.NET Framework` 编译器即可构建：

```powershell
powershell -ExecutionPolicy Bypass -File .\Build-YeLink.ps1
.\outputs\YeLink\YeLink.exe --selftest
```

编译产物会输出到 `outputs\YeLink\`。

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
