<p align="center">
  <img src="assets/yelink_512.png" alt="YeLink Icon" width="88" height="88" />
</p>

<h1 align="center">YeLink</h1>

<p align="center">
  Windows 10/11 校园网 PPPoE 自动拨号工具（默认本地宽带直连，可选宽带代理同步修复）
</p>

<p align="center">
  <img alt="Version" src="https://img.shields.io/badge/version-v1.6.0-0d9468?style=flat-square" />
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

## 核心功能（v1.6.0）

### 本地宽带直连优先（默认）
- **默认直连上网，不强走代理**：默认关闭「宽带代理同步」、默认开启「死代理自动恢复直连」。拨号成功后自动保证宽带使用本地直连，并自动拦截/清除未监听的失效代理端口，避免“连上宽带却无法连接 Internet”。
- **独立凭据与防误删保护**：迁移为英文 `Broadband` 时自动重置 `DialParamsUID`，不再与原中文宽带共用 Windows 凭据槽；按连接名隔离 DPAPI 加密存储并同步写入目标宽带。界面明确标出旧宽带是「凭据来源 · 暂勿删除」还是「已解耦 · 可安全删除」，支持软件内备份后安全删除旧连接，并监听 `rasphone.pbk` 外部变动。
- **严格区分 PPPoE 宽带、VPN 与有线网卡**：仅选用真正的 PPPoE 宽带连接（`Type=5` / `PPPoE` 设备），自动模式仅检测在线物理有线网卡，不会把未认证 Wi-Fi 当作网线就绪；旧宽带在线时后台自动礼让，避免抢线报 633/691。
- **两种开机模式**：
  - **拨完即退（默认）**：通过 `--boot-once` 登录后台等待有线网卡就绪 → 自动拨号 → 核对直连状态 → 连上后立刻退出，不留托盘图标、不占后台内存；开机日志自动回显到软件「运行日志」面板。
  - **常驻托盘守护**：适合线路易掉线或需要后台守护的场景，带三色状态托盘图标、掉线指数退避重连、高校 BRAS 踢线假 691 冷却宽容与便携路径移动后的自启路径一键修复。
- **读取系统托管凭据**：调用 `RasGetEntryDialParamsW` 读取系统宽带账号与加密凭据（不篡改当前拨号连接），也支持手动输入并用 DPAPI 按连接独立加密保存。
- **忽略 Wi-Fi 与虚拟网卡**：检测到已连 Wi-Fi 或手机热点时跳过拨号，并自动忽略代理软件创建的虚拟 TUN 网卡。

### 可选：宽带代理同步与修护（按需开启）
- **宽带代理实时同步（默认关闭）**：仅当你需要用本地代理软件且宽带不走代理时在「设置」中开启。同时兼容 HTTP/SOCKS 系统代理与 PAC 脚本，主界面、托盘菜单与桌面快捷方式走同一套同步管线，并带死代理安全门禁。
- **中文宽带无损迁英文 `Broadband`**：一键克隆生成独立英文 `Broadband` 并清理真实注册表乱码项（不误删正常英文项）。每次修改前自动备份电话簿、注册表与软件配置，支持分别回滚最近备份与迁移前电话簿备份。
- **死代理一键救网**：同时重置 Windows 默认网络与宽带连接为直连，快速恢复上网；自动自愈容错 15 秒并在触发时发托盘通知。
- **桌面免常驻同步快捷方式（`--sync-once`）**：在「设置 → 高级工具」生成桌面图标「YeLink 同步代理」，双击静默同步并保持代理模式。
- **关联代理客户端一键联启**：在「设置 → 高级工具」指定代理软件 `.exe` 后，主页顶部显示「启动代理并同步」，支持随时取消关联。
- **一键复制脱敏诊断卡 & 出口测速**：自动隐藏宽带账号、密码与公网 IP 生成排障摘要，实测时如实提示“代理通畅但宽带未同步”。

---

## 快速上手

### 1. 下载便携包
前往右侧 **Releases** 页面下载最新版 `YeLink-v1.6.0-win64.zip`，解压到任意固定文件夹（如 `D:\Tools\YeLink`），双击 `YeLink.exe` 运行。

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

## 常见问题

- **迁移成 `Broadband` 后，原来的中文「宽带连接」什么时候可以删？**
  - 在「设置 → 宽带与账号」中为 `Broadband` 补输并保存一次密码（显示「DPAPI 独立加密 · 已与旧连接完全解耦」）后，旧中文连接会标记为「已解耦 · 可安全删除」，直接点旁边的「安全删除」即可。若仍标记「凭据来源 · 暂勿删除」，请先补输一次密码再删。
- **不小心在系统设置里把旧中文宽带删了，导致无法拨号怎么办？**
  - YeLink 会检测到凭据失效并给出提示（不会误报密码错误），点「去补录密码」重新输入一次宽带账号密码保存即可恢复独立拨号。

## 回滚备份与彻底卸载

- **回滚备份**：每次清理乱码、死代理救网、迁移英文宽带或删除旧连接前，YeLink 都会在 `%LOCALAPPDATA%\YeLink\backups\<时间戳>\` 保存电话簿、注册表与软件配置备份。在「代理修护」页可按需点「回滚备份」或「回滚迁移备份」还原（注意：备份不含 Windows 系统加密密码，还原后如无法拨号补输一次密码即可）。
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
