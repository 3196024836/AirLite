# 第三方组件 / Third-party components

AirLite 自己的代码用 **GPL-3.0** 发布（见 [LICENSE](LICENSE)）。下面的组件各自保留原来的许可证；它们和 GPL-3.0 都兼容。

| 组件 | 版本 | 怎么用 | 许可证 | 和 GPL-3.0 兼容吗 | 来源 |
|---|---|---|---|---|---|
| YamlDotNet | 16.3.0 | NuGet 库，编进程序 | MIT | 兼容（宽松许可证可以并入 GPL 作品） | https://github.com/aaubry/YamlDotNet |
| Microsoft.Web.WebView2 SDK | 1.0.4370.26 | NuGet 库，编进浏览器外壳 | BSD-3-Clause 式（包内 LICENSE.txt） | 兼容 | https://www.nuget.org/packages/Microsoft.Web.WebView2 |
| .NET 运行时 | 10 | 自包含发布，打进程序 | MIT | 兼容 | https://github.com/dotnet/runtime |
| Mihomo | v1.19.33（windows-amd64-v2） | 独立进程，安装包里带 | GPL-3.0 | 同一许可证 | https://github.com/MetaCubeX/mihomo |
| CLIProxyAPI | v8.0.63 | 独立进程（反代），安装包里带 | MIT | 兼容 | https://github.com/router-for-me/CLIProxyAPI |
| WebView2 固定版运行时 | 158.0.4370.61 | 独立进程；**不打进安装包**，安装时从微软官方地址下载并核对 SHA-256 | 微软许可条款 | 作为独立的系统组件运行，属于"聚合"，不受 GPL 约束 | https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution |

版本、下载地址和 SHA-256 固定写在 `tools/setup/deps.json`，安装包构建和安装时都按它核对。

## 安装包里附带的东西

- `LICENSE`：GPL-3.0 全文（AirLite 和 Mihomo 共用）。
- `licenses/CLIProxyAPI-LICENSE.txt`：CLIProxyAPI 的 MIT 许可证原文。
- Mihomo 的对应源码：<https://github.com/MetaCubeX/mihomo/tree/v1.19.33>（GPL-3.0 第 6 条：提供对应源码的获取方式）。
- YamlDotNet、WebView2 SDK、.NET 运行时的许可证随 NuGet 包分发，构建时可在 NuGet 缓存里找到。

## Mihomo 的许可证说明

Mihomo 仓库 main 分支上有一份 MIT 文件，但内核源码所在的 Alpha / Meta 分支是 GPL-3.0，发布的二进制按 GPL-3.0 对待。
AirLite 只是把它当独立进程启动，通过配置文件和本机端口通信；即便如此，AirLite 本身也选了 GPL-3.0，不存在许可证冲突。

---

AirLite's own code is licensed under **GPL-3.0**. Bundled components keep their licenses, all GPL-3.0-compatible:
YamlDotNet (MIT), WebView2 SDK (BSD-3-style), .NET runtime (MIT), Mihomo (GPL-3.0, source: tag v1.19.33),
CLIProxyAPI (MIT, license text shipped in `licenses/`). The WebView2 Fixed Version runtime is not bundled; the installer
downloads it from Microsoft and verifies its SHA-256. Pinned versions and hashes live in `tools/setup/deps.json`.
