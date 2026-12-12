<div align="center">
  <picture>
    <img src="docs/assets/airlite.svg" width="100%" alt="AirLite · Windows 隔离浏览器。每个账号，各走各的线路。" />
  </picture>
  <p><strong>Windows 多账号隔离浏览器。登录状态分开存，线路异常时阻断连接。</strong></p>
  <img src="docs/assets/badges.svg" width="360" alt="Windows 10 或 11 x64 · .NET 10 · GPL-3.0" />
  <p>
    <a href="https://github.com/3196024836/AirLite/releases/latest"><strong>下载 ↗</strong></a> ·
    <a href="#快速开始">快速开始</a> ·
    <a href="docs/guide-claude.md"><strong>Claude 教程</strong></a> ·
    <a href="CHANGELOG.md">更新记录</a>
  </p>
</div>

[![AirLite 深色首页，已导入订阅，下一步是开启环境防护。](docs/screenshots/setup-home.png)](docs/screenshots/setup-home.png)

*开发版实机截图，使用演示数据。图中防护尚未开启，右侧反代处于锁定状态。*

## 从导入节点到打开浏览器

<table>
  <tr>
    <td width="50%" valign="top"><strong>01　先筛线路</strong><br />导入 Clash 订阅或 YAML，并行检查节点。展开失败项，能看到实测结果和没通过的原因。</td>
    <td width="50%" valign="top"><strong>02　分开登录</strong><br />每个账号有独立的浏览器资料和专属节点。浏览器嵌在控制台里，收起后仍在运行。</td>
  </tr>
  <tr>
    <td valign="top"><strong>03　打开前再核对</strong><br />检查隔离规则、出口、DNS 和 WebRTC 等项目。节点通过初筛后，账号仍要单独检查。</td>
    <td valign="top"><strong>04　异常时暂停</strong><br />出口国家变了或无法确认时锁定连接。同一国家内轮换出口，也要重新检查通过才继续。</td>
  </tr>
</table>

## 快速开始

以下按 0.7 系列开发界面说明。部分版本把「环境防护」叫作「网络防护」。安装包以 [Releases](https://github.com/3196024836/AirLite/releases) 为准。

1. **安装。** 在 Windows 10 / 11 x64 上下载 `AirLite-Setup-<版本>.exe` 和同名 `.sha256`。核对哈希后再运行安装包。安装防护服务和防火墙规则需要管理员权限。
2. **导入。** 打开「订阅」，粘贴自己的订阅链接并点「导入」，也可以选择 YAML。等自动筛选结束；需要重测时点「完整检测」。至少有一个节点出现在「合格节点」里再继续。
3. **开启防护。** 回首页打开「环境防护」，等逐项检查通过。部分版本会同时打开「反代」总开关，其他版本需要手动打开。**总开关打开，不代表任何账号已授权。**
4. **创建隔离环境。** 当前界面要求防护和反代总开关都已开启，才能进入「账号 → 添加账号」。填昵称，确认专属节点，点「创建账号」。等账号网络检测通过后再打开浏览器。仅在服务允许的范围内使用。

> [!TIP]
> **从 Android 到 Windows** · [查看完整教程](docs/guide-claude.md)<br />
> ① 筛选节点 → ② 确认手机连接 → ③ [让 Agent 只读自检](docs/phone-agent-prompt.md) → ④ 核对 Google Play → ⑤ 订阅 Pro → ⑥ 手机收尾 → ⑦ [电脑登录](docs/guide-claude.md#7-回到电脑使用同一个-claude-账号) → ⑧ [授权反代](docs/guide-claude.md#8-在-airlite-中授权反代)。<br />
> 只用 Claude Pro，完成第 7 步即可。第 8 步是 AirLite 的本地权限设置，只适用于已获得相应许可的接入。

<details>
<summary><strong>安装包怎么验？WebView2 下载失败怎么办？</strong></summary>

在下载目录打开 PowerShell，把示例文件名换成实际版本。两处 SHA-256 必须一致；不一致就不要运行。

```powershell
$file = '.\AirLite-Setup-0.7.0.exe'
(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
Get-Content -LiteralPath "$file.sha256"
```

哈希用于比对文件，不等于发布者签名。安装器还会校验内置内容包，并按需下载微软的固定版 WebView2。下载失败可从 [微软官网下载](https://developer.microsoft.com/microsoft-edge/webview2/) x64 固定版，解压后指定 `--webview2-dir <目录>`。安装日志在 `%TEMP%\AirLite-Setup-<时间>.log`。

| 参数 | 用途 |
|---|---|
| `--verify` | 只校验安装包，不安装 |
| `--root <目录>` | 首次安装时指定目录 |
| `--extract-only <空目录>` | 只解包，不需要管理员权限 |
| `--quiet` | 结束时不等回车 |

</details>

<details>
<summary><strong>节点有延迟，为什么还是不合格？</strong></summary>

刷新延迟只说明线路有响应。点「完整检测」，再展开「未合格和待检测」。下图里第一个节点延迟只有 16 ms，但没达到检测要求；其余节点没能完成出口核对。不要把「已测完」当作「已通过」。

<img src="docs/screenshots/check-result.png" width="620" alt="订阅页实机局部：四个节点全部没过，其中一个有延迟但评分不达标。" />

</details>

## 安全边界

AirLite 用 Windows 筛选平台（WFP）限制受管浏览器和代理进程的连接，目标是**专属线路不可用时阻断流量，而不是直连**。订阅和密钥由本机服务加密保存。程序使用自己的代理内核，不替换系统代理或系统 DNS。

- **只管受保护的进程。** 手机、其他浏览器和电脑上的其他程序不会因此获得保护。它也无法阻止节点运营者记录流量，或防御已取得本机管理员权限的恶意软件。
- **检测有范围。** 通过只反映本次采样，不保证永不泄露，也不能预测网站的身份验证或支付结果。请遵守当地法律和服务条款，遇到验证请按官方流程完成。
- **反代有单独的权限边界。** 本地界面有反代功能，不代表上游允许接入。按 [Anthropic 的授权说明](https://code.claude.com/docs/en/legal-and-compliance)，第三方应用不得代接 Claude.ai 登录或转发个人订阅凭据对应的请求。不要把 Pro 订阅当作第三方 API 授权。
- **早期版本，未经第三方安全审计。** 0.7.0 开发版的模拟线路测试不代表真实账号、正式 WFP 防护或授权后流量已通过真机验收。请先用非关键环境试用。真实睡眠唤醒、换网、TUN 和开机自启还缺少完整实机验证；旧版升级后可能只能同时打开一个账号浏览器。GitHub 备份暂不可用。

## 常见问题

<details>
<summary><strong>出口核对报 HTTP 502，能直接跳过吗？</strong></summary>

不能。先在原线路重试，仍失败就保留脱敏后的错误信息和时间。开发版曾出现这个现象，原因尚未确认。

</details>

<details>
<summary><strong>收起浏览器就是断开连接吗？</strong></summary>

不是。收起只隐藏界面。要结束当前浏览器，请点「关闭浏览器」；关闭首页防护会同时停掉受管浏览器、专属线路和反代。

</details>

<details>
<summary><strong>更新、从 AirLock 迁移和卸载，会保留哪些数据？</strong></summary>

- **更新：** 运行新版安装包。升级流程保留账号、订阅和浏览器资料。重要数据请先备份。
- **迁移：** 从「设置」里的旧版导入入口选择 AirLock 数据目录。先预览，再确认；源目录只读。哪些项目会导入，以预览清单为准。
- **卸载：** Windows「设置 → 应用 → 已安装的应用」默认连数据一起删除。若要保留资料，在管理员 PowerShell 中按实际安装路径运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\AirLite\uninstall.ps1" -KeepData
```

</details>

<details>
<summary><strong>怎样从源码构建？</strong></summary>

在 Windows x64 上安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，从仓库根目录运行：

```powershell
Get-ChildItem src, tests, tools -Recurse -Filter *.csproj | ForEach-Object { dotnet build $_.FullName }
dotnet run --project tests\Airlite.Unit
dotnet run --project tests\Airlite.GuardUnit
dotnet run --project tests\Airlite.ConsoleUnit
```

`Airlite.Guard` 是防护服务，`Airlite.Console` 是控制台，`Airlite.Browser` 是浏览器外壳，`Airlite.Core` 负责解析和校验。安装包由 `tools\setup\build-setup.ps1` 生成。

</details>

<details>
<summary><strong>English overview</strong></summary>

AirLite is a Windows desktop browser that keeps profiles and proxy routes separate. It checks each route before use and is designed to block traffic if the approved route fails. These controls apply to managed processes only. This early release has not been independently audited. Follow each provider’s terms; a Claude Pro subscription does not authorize third-party relays.

[Download for Windows](https://github.com/3196024836/AirLite/releases/latest) · [Changelog](CHANGELOG.md) · [Report an issue](https://github.com/3196024836/AirLite/issues)

</details>

## 许可证

[GPL-3.0](LICENSE) · [第三方组件与许可证](THIRD-PARTY-NOTICES.md) · [反馈问题](https://github.com/3196024836/AirLite/issues)

提交问题时请附版本、复现步骤和脱敏截图，遮住邮箱、真实 IP、订阅地址、授权链接和密钥。
