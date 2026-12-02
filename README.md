<p align="center">
  <img src="assets/yelink_512.png" alt="YeLink Icon" width="88" height="88" />
</p>

<h1 align="center">YeLink</h1>

<p align="center">
  Windows 10/11 校园网 PPPoE 自动拨号工具（默认本地宽带直连，可选宽带代理同步修复）
</p>

<p align="center">
  <img alt="Version" src="https://img.shields.io/badge/version-v1.6.1-0d9468?style=flat-square" />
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

## 核心功能（v1.6.1）

### 本地宽带直连优先（默认）
- **默认直连上网，不私改系统代理**：默认关闭「宽带代理同步」与「死代理自动恢复直连」。拨号成功或运行 `--sync-once` 遇到未监听的失效代理时，只将宽带连接本身保持为本地直连，不会静默清空你的全局系统代理；如需自动救网可在「设置」手动开启（连续 15 秒端口未监听才触发，并完整备份系统代理根值供一键还原）。
- **独立凭据与防误删保护**：迁移为英文 `Broadband` 时自动重置 `DialParamsUID`，不再与原中文宽带共用 Windows 凭据槽；按连接名隔离 DPAPI 加密存储（原子替换落盘），凭据库损坏或无法解密时显式报错并阻断回退/覆盖，防止误用旧密码或抹掉其他连接凭据。界面明确标出旧宽带是「凭据来源 · 暂勿删除」还是「已解耦 · 可安全删除」，支持软件内备份后安全删除旧连接，并监听 `rasphone.pbk` 外部变动。
- **严格区分 PPPoE 宽带、VPN 与有线网卡**：仅选用真正的 PPPoE 宽带连接（`Type=5` / `PPPoE` 设备）；自动选择网卡时仅匹配在线物理有线网卡，手动绑定网卡时尊重用户指定条目；旧宽带在线时后台自动礼让，避免抢线报 633/691。
- **可靠状态判定与锁边界**：RAS 枚举失败上报独立错误态，不把查询失败当成“未连接”或“已断开”；手动断开与自动拨号共享同一互斥锁，并在锁内双次复查暂停状态，不会出现点完断开被后台拨回的情况；拨号与断开均采用轮询终态替代固定时延等待。
- **两种开机模式**：
  - **拨完即退（默认）**：通过 `--boot-once` 登录后台等待有线网卡就绪 → 自动拨号 → 核对直连状态 → 连上后立刻退出，不留托盘图标、不占后台内存；开机日志自动回显到软件「运行日志」面板。
  - **常驻托盘守护**：适合线路易掉线或需要后台守护的场景，带三色状态托盘图标、掉线指数退避重连、高校 BRAS 踢线假 691 冷却宽容与便携路径移动后的自启路径一键修复。
- **读取系统托管凭据**：调用 `RasGetEntryDialParamsW` 读取系统宽带账号与加密凭据（不篡改当前拨号连接），也支持手动输入并用 DPAPI 按连接独立加密保存。
- **忽略 Wi-Fi 与虚拟网卡**：检测到已连 Wi-Fi 或手机热点时跳过拨号，并自动忽略代理软件创建的虚拟 TUN 网卡。

### 可选：宽带代理同步与修护（按需开启）
- **宽带代理实时同步（默认关闭）**：仅当你需要用本地代理软件且宽带不走代理时在「设置」中开启。同时兼容 HTTP/SOCKS 系统代理与 PAC 脚本，主界面、托盘菜单与桌面快捷方式走同一套同步管线，并带死代理安全门禁与写入后回读校验。
- **中文宽带无损迁英文 `Broadband`**：一键克隆生成独立英文 `Broadband`（电话簿采用临时文件 + `File.Replace` 原子写入），仅清理明确乱码特征项，孤立中文项需二次确认，电话簿读失败或为空时零删除。每次修改前先验证备份成功再执行写操作，回滚电话簿采用分段合并，自动保留备份后新建的连接。
- **死代理一键救网（带完整根值备份）**：手动点击或手动开启自愈触发时，同时备份 `Connections` 与 `Internet Settings` 根值（`ProxyEnable` / `ProxyServer` / `ProxyOverride` / `AutoConfigURL` / `AutoDetect`），重置后逐项回读核验，并可随时一键回滚还原。
- **桌面免常驻同步快捷方式（`--sync-once`）**：在「设置 → 高级工具」生成桌面图标「YeLink 同步代理」，双击静默同步（遇死代理时仅保持宽带直连，不改动系统全局代理）。
- **关联代理客户端一键联启**：在「设置 → 高级工具」指定代理软件 `.exe` 后，主页顶部显示「启动代理并同步」，支持随时取消关联。
- **一键复制脱敏诊断卡 & 出口测速**：自动隐藏宽带账号、密码与公网 IP 生成排障摘要；出口测速仅在点击时外连可配置探测地址（默认微软/Cloudflare，可在 `config.json` 修改 `directProbeUrl` / `proxyProbeUrl`），实测时如实提示“代理通畅但宽带未同步”。

---

## 快速上手

### 1. 下载便携包
前往右侧 **Releases** 页面下载最新版 `YeLink-v1.6.1-win64.zip`，解压到任意固定文件夹（如 `D:\Tools\YeLink`），双击 `YeLink.exe` 运行。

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
| `--sync-once` | 静默同步当前系统代理到宽带连接（遇死代理仅保持宽带直连，不改动系统全局代理）后立即退出（桌面快捷方式使用） |
| `--background` / `--tray` | 启动后直接最小化到系统托盘守护运行 |
| `--selftest` | 运行内置离线自检（DPAPI 三态防回退防覆盖、乱码空集保护、电话簿克隆与合并还原、VPN 过滤、默认安全配置、备份轮转基线保留、快照与前端资源），通过返回退出码 `0` |

---

## 常见问题

- **迁移成 `Broadband` 后，原来的中文「宽带连接」什么时候可以删？**
  - 在「设置 → 宽带与账号」中为 `Broadband` 补输并保存一次密码（显示「DPAPI 独立加密 · 已与旧连接完全解耦」）后，旧中文连接会标记为「已解耦 · 可安全删除」，直接点旁边的「安全删除」即可。若仍标记「凭据来源 · 暂勿删除」，请先补输一次密码再删。
- **不小心在系统设置里把旧中文宽带删了，导致无法拨号怎么办？**
  - YeLink 会检测到凭据失效并给出提示（不会误报密码错误），点「去补录密码」重新输入一次宽带账号密码保存即可恢复独立拨号。

## 回滚备份与彻底卸载

- **回滚备份**：每次清理乱码、死代理救网、迁移英文宽带或删除旧连接前，YeLink 都会在 `%LOCALAPPDATA%\YeLink\backups\<时间戳>\` 保存电话簿、代理注册表（含 `Internet Settings` 根值快照）与软件配置备份；备份轮转始终保留最早基线、每日首份、最近 2 份含电话簿备份与最近 20 份记录。在「代理修护」页可按需点「回滚备份」或「回滚迁移备份」还原（电话簿采用分段合并，自动保留备份后新建的连接；备份不含 Windows 系统加密密码，还原后如无法拨号补输一次密码即可）。
- **彻底卸载**：在主页关闭「开机直连」→ 退出 YeLink → 删除程序目录、`%LOCALAPPDATA%\YeLink` 以及桌面快捷方式「YeLink 同步代理.lnk」（如曾创建；卸载不会删除系统已有的宽带连接）。
- **权限说明**：日常使用无需管理员权限；若系统存在“所有用户共享”的宽带条目（位于 `ProgramData\...\rasphone.pbk`），直接修改或删除它需要管理员权限，克隆迁移时会自动降级写入当前用户电话簿。

---

## 预置依赖校验（WebView2 `1.0.2903.40`）

为实现零 SDK 直接编译，`src/lib/` 中内置了微软官方 NuGet 包 `Microsoft.Web.WebView2` `1.0.2903.40` 的 3 个未修改 DLL（仅 64 位）：

| 文件 | 大小 | SHA-256 |
| :--- | :--- | :--- |
| `Microsoft.Web.WebView2.Core.dll` | 603,712 B | `88A3B62F45225A811CDB85DF6DFD95C2BFF9A0E43E3B04F813B125EACA56CC9F` |
| `Microsoft.Web.WebView2.WinForms.dll` | 38,488 B | `29FC954C3FDE1749817D158F3DD5EBE9EFD3B3CE9708D86092FB1E9F023A1CB0` |
| `WebView2Loader.dll` | 165,968 B | `462B36FD1BE6CA9F7563466A89E57C41EF4A4DEF3E0A84FA885D203AEA4A3AAF` |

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
