<div align="center">

<img src="assets/brand/airlite.ico" width="72" alt="AirLite" />

# AirLite

**Windows 上的多账号隔离浏览器：每个账号走自己的节点，线路不对就不让进。**

[![Release](https://img.shields.io/github/v/release/3196024836/AirLite?label=%E4%B8%8B%E8%BD%BD)](https://github.com/3196024836/AirLite/releases/latest)
[![License: GPL-3.0](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)
![Windows 10/11 x64](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D4)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

[中文](#中文) · [English](#english)

</div>

## 中文

### 它是什么

AirLite 在本机管理多个网站账号。每个账号绑定一个代理节点，打开的是一个独立的浏览器窗口（独立登录状态），流量只能从这个节点出去。

- **首页**：导入订阅并有节点通过检测后，打开「环境防护」，本机检查全部通过后自动开启反代。可以单独暂停反代；关闭防护会同时停止反代和浏览器。网络变化后自动重新检测。
- **Claude 检测**：每个账号在自己的线路上后台检测出口 IP、纯净度、地区、DNS / WebRTC 泄露、claude.ai 可达、时区一致，不弹窗口；账号详情里有进度条和五步 + 七项明细（实测 · 要求 · 修法）。检测通过就自动认下这个出口，不用再点确认。隔离浏览器的时区自动跟出口所在地对齐。
- **账号**：卡片上可以启停账号、打开浏览器。详情页可查看额度、切换或隐藏浏览器。节点检测通过不代表符合账号的出口策略；固定 IP 发生变化时暂停连接，不会自动换绑。
- **浏览器**：控制台里的子界面，不弹新窗口；可以收起、再展开、关闭，收起时照常走专属线路，隔离和断线锁不变。
- **订阅**：粘贴 Clash 订阅链接后点「导入」（粘贴不会自动导入）；订阅加密保存，只显示开头。「完整检测」多个节点并行，检测时账号检测照常进行；有总进度条，每个节点实时显示在测哪一步、没过的原因，点开看五步和七项。
- **反代**：本机 Claude 反代（CLIProxyAPI），地址和打码 key、一键复制客户端配置、SDK 示例；额度用到设定比例自动停用该账号。
- **进入前检测**：打开浏览器前先核对隔离规则、物理网卡、专属线路、出口、Claude 环境，任何一项不过都不放行；用完记得关掉。

> 状态：早期版本（0.7.0），没有经过第三方安全审计。请先在不重要的环境里试用。

### 已知限制（0.7.0）

- **升级安装的浏览器槽位**：从旧版本升级上来的，同一时间只能开一个账号的浏览器（节点检测不受影响）。

- **开机自启**：没有实测过。
- **GitHub 备份**：需要先注册 GitHub App，目前不可用。
- **真实睡眠唤醒、换网、TUN 模式**：逻辑已写，还没在真机上验证过。

### 截图

截图里是开发测试数据。

| 首页 | 账号 |
|---|---|
| ![首页](docs/screenshots/home.png) | ![账号](docs/screenshots/accounts.png) |
| **浏览器（子界面）** | **账号详情** |
| ![浏览器](docs/screenshots/browser.png) | ![账号详情](docs/screenshots/account-detail.png) |
| **反代** | **订阅 · 完整检测** |
| ![反代](docs/screenshots/relay.png) | ![订阅 · 完整检测](docs/screenshots/full-check.png) |

订阅页（节点展开）：[docs/screenshots/subscription.png](docs/screenshots/subscription.png) · 网络检测七项：[docs/screenshots/home-claude.png](docs/screenshots/home-claude.png)

### 下载和安装

1. 打开 [Releases 最新版](https://github.com/3196024836/AirLite/releases/latest)，下载 `AirLite-Setup-<版本>.exe` 和同名的 `.sha256`。
2. （建议）核对文件没被篡改：
   ```powershell
   (Get-FileHash .\AirLite-Setup-0.7.0.exe -Algorithm SHA256).Hash.ToLower()
   Get-Content .\AirLite-Setup-0.7.0.exe.sha256
   ```
   两行的哈希值一样才继续。
3. 双击运行，弹出管理员确认时点"是"。安装器会：
   - 校验自身内容包（被截断或改过就停止）；
   - 从微软官方地址下载 WebView2 固定版运行时（约 440 MB，核对 SHA-256）；
   - 装好防护服务 `AirLiteGuard` 和程序，默认目录 `C:\Program Files\AirLite`，创建开始菜单和桌面快捷方式；
   - 任何一步失败都会回滚，不留半装状态。日志在 `%TEMP%\AirLite-Setup-<时间>.log`。

系统要求：Windows 10/11 x64，管理员权限（装服务和防火墙规则要用）。

常用参数（在命令行里跟在 exe 后面）：

| 参数 | 作用 |
|---|---|
| `--root <目录>` | 新装时换安装目录 |
| `--webview2-dir <目录>` | 不下载 WebView2，用已解压好的固定版运行时目录（离线安装） |
| `--verify` | 只校验安装包完整性，不安装 |
| `--extract-only <空目录>` | 只解出内容，不安装（不需要管理员） |
| `--quiet` | 结束时不等回车 |

### 更新

下载新版 `AirLite-Setup-<版本>.exe` 直接运行即可。安装器认出已装的位置后走升级：停服务、换程序、按需更新 Mihomo / CLIProxyAPI / WebView2，失败自动回滚到旧版。你的账号、订阅和浏览器登录状态都保留。

不会装比当前旧的版本；确实要降级，加 `--allow-downgrade`。

### 卸载

"设置 → 应用 → 已安装的应用"里找 AirLite 卸载。会删掉服务、防火墙规则、程序、快捷方式和数据目录。

要保留数据（账号、订阅、浏览器登录状态，在 `<安装目录>\Data`），用管理员 PowerShell 运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\AirLite\uninstall.ps1" -KeepData
```

### 从 AirLock 导入

在"设置 → 从 AirLock 导入"里选择 AirLock 数据目录。AirLock 只读：先预览，你确认后才写入，写完读回核对；AirLock 那边的数据不会被修改。

### 安全设计

一句话：**每个账号的流量只有两种结局——从它自己的节点出去，或者出不去。**

1. **系统防火墙（WFP）**：开机即生效的"默认拒绝"规则。浏览器只能连本机代理端口，代理内核只能连批准过的节点。程序崩溃、断网、睡眠都不会让流量改走直连。
2. **浏览器**：只用内置代理；本地 DNS 查询一律失败；WebRTC 只走代理；IPv6 不外泄。
3. **进程**：浏览器和代理内核挂在防护服务名下，服务停了它们一起结束。
4. **核对**：进入前核对出口 IP 和国家；换节点、换网络、睡眠唤醒后重新核对。

订阅链接和 API key 存在服务的加密保管库里（只有 SYSTEM 能读的目录 + Windows DPAPI 加密）。安装和卸载只动 AirLite 自己的服务、防火墙规则、目录、快捷方式和卸载项，**不改系统代理，也不改系统 DNS**。

**不防的**：本机已经有管理员权限的恶意程序或内核被攻破（AirLite 和系统共用一个 Windows，比虚拟机隔离弱）；节点本身记录你的流量；网站自己的行为风控。

### 常见问题

**安装器下载 WebView2 很慢或失败？**
可以先从 [微软 WebView2 页面](https://developer.microsoft.com/microsoft-edge/webview2) 下载 x64 固定版 `.cab`，用 `expand <文件>.cab -F:* <目录>` 解压，再用 `--webview2-dir <目录>` 运行安装器。

**为什么要管理员权限？**
防护服务要以 SYSTEM 运行，防火墙规则要写进系统 WFP。这两样普通权限做不到。

**会影响我电脑上已有的 Clash / 代理软件吗？**
不会。AirLite 用自己的代理内核和端口，不改系统代理和系统 DNS。

**Windows 提示"已保护你的电脑"？**
安装包没有代码签名证书。点"更多信息 → 仍要运行"；运行前建议按上面的方法核对 SHA-256。

**卸载后数据还在吗？**
默认不在。要保留就按上面"卸载"一节加 `-KeepData`。

### 从源码构建

需要 Windows 10/11 x64 和 [.NET 10 SDK](https://dotnet.microsoft.com/download)。

```powershell
# 构建全部项目并跑单元测试（不需要管理员、不联网）
Get-ChildItem src, tests, tools -Recurse -Filter *.csproj | ForEach-Object { dotnet build $_.FullName }
dotnet run --project tests\Airlite.Unit
dotnet run --project tests\Airlite.GuardUnit
dotnet run --project tests\Airlite.ConsoleUnit

# 生成安装包 artifacts\AirLite-Setup-<版本>.exe 和 .sha256
powershell -NoProfile -ExecutionPolicy Bypass -File tools\setup\build-setup.ps1 -Version 0.7.0
```

Releases 里的安装包用的就是这个脚本，在本机打包后上传。

| 目录 | 作用 |
|---|---|
| `src/Airlite.Guard` | 防护服务（SYSTEM）：防火墙规则、代理内核、出口核对、加密保管库 |
| `src/Airlite.Console` | 界面（WPF），通过命名管道和服务通信 |
| `src/Airlite.Browser` | 浏览器外壳（WebView2 固定版运行时） |
| `src/Airlite.Core` | 公共库：订阅/节点解析、配置校验 |
| `tools/setup` | 安装器（`AirLite-Setup.exe`）和打包脚本，第三方版本和哈希固定在 `deps.json` |
| `tools/install` | 安装、升级、卸载脚本（安装器内部调用） |
| `tools/migrate` | AirLock 导入用的辅助脚本 |
| `tests/Airlite.*Unit` | 单元测试 |

### 许可证

[GPL-3.0](LICENSE)：可以自由使用、修改、再发布；发布修改版时也必须以 GPL-3.0 公开源码。
第三方组件及其许可证见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

---

## English

AirLite is a Windows app for running multiple website accounts in isolation. Each account is bound to its own proxy node and opens in its own browser window; its traffic can only leave through that node.

- **Home**: two big switches. Turn on "Network protection" first: it expands a checklist that checks and repairs the local environment automatically and only turns on when everything passes. Then turn on "Relay", which stays locked until protection passes. Turning off always works; turning protection off also stops the relay and all browsers. Re-checks when the network changes.
- **Claude check**: runs in the background on each account's own line (exit IP, IP quality, region, DNS / WebRTC leaks, claude.ai reachability, time zone), no window. The account page shows a progress bar plus every step and item. A passing check binds the exit automatically; the isolated browser's time zone follows the exit.
- **Accounts**: one node per account, fully separated; compact cards with an enable switch, 5-hour / 7-day quota and an "Open browser" button. If the provider rotates the exit IP within the same country, the Claude check re-runs and the new exit is bound when it passes; a country change still locks the account.
- **Browser**: a sub-view inside the console (no pop-up window) that can be collapsed, expanded again or closed; isolation and lock-on-disconnect stay in force while collapsed.
- **Subscription**: paste a Clash subscription link and click Import (pasting alone does not import). Subscriptions are stored encrypted. Full check shows overall progress and live per-node status with failure reasons.
- **Relay**: local Claude relay (CLIProxyAPI) with masked key, one-click client config, SDK snippets and per-account auto-disable thresholds.
- **Pre-entry check**: before a browser opens, isolation rules, physical adapter, dedicated line, exit and Claude environment must all pass.

> Status: early release (0.7.0), not independently audited. Known limits: installs upgraded from older versions can open one account browser at a time; start-on-boot not tested; GitHub backup needs a registered GitHub App and is not available yet; real sleep/resume, network switching and TUN mode not yet verified on real hardware.

**Install**: download `AirLite-Setup-<version>.exe` from [Releases](https://github.com/3196024836/AirLite/releases/latest), verify it against the `.sha256` file, and run it (admin prompt). It verifies its own payload, downloads the WebView2 Fixed Version runtime from Microsoft (SHA-256 checked), installs the `AirLiteGuard` service and the app to `C:\Program Files\AirLite`, and rolls back on any failure.

**Update**: run the newer Setup; it detects the existing install, upgrades in place, keeps your data, and rolls back on failure. Downgrades need `--allow-downgrade`.

**Security model**: traffic either leaves through the account's own node or not at all — persistent default-deny WFP filters active from boot, proxy-only browser settings (no local DNS, WebRTC via proxy), processes owned by the service, and exit IP/country checks re-run after node/network changes or sleep. System proxy and DNS are never modified. Out of scope: admin-level malware on the host, a malicious proxy node, and site-side risk checks.

**Build**: .NET 10 SDK, then `tools\setup\build-setup.ps1 -Version x.y.z` (see the Chinese section for commands). Release assets are built with this same script.

**License**: [GPL-3.0](LICENSE). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
