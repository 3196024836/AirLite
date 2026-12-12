[← AirLite 首页](../README.md)　/　使用指南　/　[手机自检提示词](phone-agent-prompt.md)

# 在 Android 上订阅 Claude Pro，回到电脑继续用

最容易弄混的是两个账号：**Google Play 账号负责扣款，Claude 账号决定在哪儿看到 Pro。** 付款前先核对两处。回到电脑时，登录的是手机里已经升级的那个 Claude 账号。

| 你现在在哪一步？ | 从这里开始 |
|---|---|
| 想先确认电脑和手机能正常联网 | [检查两端的网络](#1-在-airlite-里筛选线路) |
| 网络正常，准备订阅 | [核对 Google Play](#4-核对-google-play-账号和付款方式) |
| 手机已显示 Pro，准备换电脑 | [手机收尾](#6-手机收尾与续订) · [在电脑上核对套餐](#7-回到电脑使用同一个-claude-账号) |
| 已有接入许可，要确认 AirLite 的本地权限 | [授权反代](#8-在-airlite-中授权反代) |

> [!IMPORTANT]
> 先确认你的**实际所在地**在 [Claude 支持范围](https://www.anthropic.com/legal/supported-regions)内，并遵守当地法律及服务条款。节点地区不等于实际所在地。服务不可用时请停下，不要通过改地区、时区或定位规避限制。遇到身份验证，请本人按官方流程完成。

## 1. 在 AirLite 里筛选线路

**怎么做**　在「订阅」里选「订阅」或「YAML」。前者粘贴自己的订阅链接，再点「导入」；后者使用服务商提供的配置文件或文本。等自动筛选结束，必要时点右上角「完整检测」。

**怎么确认**　展开「合格节点」，记下准备使用的节点名称。点开一行看出口核对、DNS、WebRTC 和网站连通性等结果。只在本机核对具体地址。

**容易踩坑**　「刷新延迟」不等于「完整检测」。下图里进度已经是 4/4，但通过数为 0。先看失败原因，不要继续添加账号。线路评分也不能预测会不会要求身份验证。

<details>
<summary>看实机截图：有延迟，为什么还没通过？</summary>

<img src="screenshots/check-result.png" width="620" alt="节点检测结果：第一个节点延迟 16 ms，但评分未达标；其余节点出口核对失败。" />

</details>

## 2. 在 Android 上确认连接

如果手机用日常网络就能正常使用服务，可以直接去第 4 步。**AirLite 只管理电脑上的受管程序，不会把网络设置同步到手机。**

1. 如需使用自己有权使用的代理配置，从可信发布渠道获取维护中的 Clash 兼容客户端。下方是常见菜单名，不同客户端略有差异。
2. 打开「配置 / Profiles → ＋」，选择「从 URL 导入」或「从文件导入」。只在本机填入服务商提供的地址或选取 YAML，保存后选中这份配置。
3. 打开「代理 / Proxies」，在相应策略组里选择准备核对的节点。回首页启动连接。Android 如提示建立 VPN，先确认应用名称和来源再允许。

**怎么确认**　客户端显示已连接。用手机浏览器打开正常使用的网站，再看客户端的连接记录，确认这个请求实际走了哪条线路。记录里如有私人域名，不要截图外发。

**容易踩坑**　同名节点可能轮换出口；浏览器连通也不能证明所有 App 都走同一路径。作者使用的客户端没有额外开启 TUN。这是个人经验，不是通用要求。有的 Android 客户端本身就依赖系统 VPN 接口，不一定另有 TUN 开关。

## 3. 可选：让 Agent 帮你做一次只读检查

先复制 [手机自检提示词](phone-agent-prompt.md) 给 Claude Code 或 Codex。只想检查联网，不需要开放调试权限。需要进一步诊断、且你信任这台电脑时，才按下面的方法配对。

<details>
<summary><strong>无线调试（Android 11 及以上手机）</strong></summary>

1. 在可信的同一 Wi-Fi 下连接手机和电脑。电脑需有 [Android SDK Platform-Tools](https://developer.android.com/tools/releases/platform-tools)。在其目录打开 PowerShell。
2. 在手机「设置 → 关于手机」连续点「版本号」七次，按提示解锁开发者选项。路径因厂商而异，可以在设置里搜索「无线调试」。
3. 打开「开发者选项 → 无线调试 → 使用配对码配对设备」。在电脑本地把下面的占位符替换为**配对弹窗**中的地址和端口。运行后只在本机终端输入一次性配对码，不要发进聊天。

```powershell
.\adb.exe pair <手机局域网地址>:<配对端口>
.\adb.exe devices
```

4. 如果已出现一行状态为 `device` 的目标设备，就不用再连接。如果配对成功却没列出设备，回到**无线调试主页面**，用那里显示的连接端口运行：

```powershell
.\adb.exe connect <手机局域网地址>:<连接端口>
.\adb.exe devices
```

配对端口和连接端口通常不同。只在自己的电脑上操作；公共 Wi-Fi、访客网络或开启了设备隔离的网络不适合配对。

</details>

<details>
<summary><strong>USB 调试（替代方式）</strong></summary>

在「开发者选项」打开 USB 调试，用支持数据传输的线连接电脑。核对手机弹出的调试授权提示，只允许自己的电脑。在 Platform-Tools 目录运行 `.\adb.exe devices`。显示 `unauthorized` 时检查手机上的确认框；显示 `offline` 时先检查连接，不要让 Agent 盲选设备。

</details>

**怎么确认**　报告逐项区分「通过、异常、未验证、仅供参考」，并附脱敏证据。系统语言、时区、SIM 或定位权限与节点所在地不同，不能单独判为网络故障。

**容易踩坑**　配对成功只表示电脑能调试手机。检查完先断开调试，在手机「无线调试 → 已配对的设备」里忘记本次电脑，关闭不再使用的无线或 USB 调试，再做登录和付款。不要让 Agent 代填密码、验证码或银行卡。

## 4. 核对 Google Play 账号和付款方式

**怎么做**　已有本人 Google 账号就直接用；没有再按 [Google 官方步骤](https://support.google.com/accounts/answer/27441?hl=zh-Hans)注册。打开 Play 商店，点头像切到准备付款的账号，再进「付款和订阅 → 付款方式」，按提示添加本人名下、当地支持的付款方式，填写真实账单信息。

**怎么确认**　核对 Play 账号、实际居住地区、付款资料和结算币种。付款方式须符合 Google Play 账号所在地区的要求。设置新 Play 地区时，本人要在当地，并持有当地可用的付款方式。具体支持哪些卡，以 [Google Play 地区规则](https://support.google.com/googleplay/answer/7431675?hl=zh-Hans) 和[付款页面](https://support.google.com/googleplay/answer/4646404?hl=zh-Hans)为准。

**容易踩坑**　不要把「节点、账号、银行卡三者同区」当作一定能扣款的公式。若显示地区不符或付款被拒，先找 Google Play 或发卡行核对，不要连续提交订单。

## 5. 在官方 Claude App 里订阅 Pro

1. 从 [Google Play 下载 Claude by Anthropic](https://play.google.com/store/apps/details?id=com.anthropic.claude)，核对开发者是 Anthropic。
2. 如果使用 Google 登录，选「Continue with Google」，确认选中想要升级的账号。进入 Claude 设置，再核对一次账号。已显示 Pro 就不用重新购买。
3. 打开侧边栏，点底部齿轮、头像或姓名首字母。在设置里找到「Want more Claude? → Upgrade → Pro」。如果看到「Claude Pro」卡片，直接点以「Get Pro plan」开头的按钮。
4. 选择月付或年付，核对总价、币种、续订日期和 Google Play 扣款账号，再由本人完成购买。界面变动以 [Claude 的 Android 订阅说明](https://support.claude.com/en/articles/9612892-how-do-i-sign-up-for-claude-pro-on-claude-for-android)为准。

**怎么确认**　Claude 设置里显示 Pro；在付款用的 Google Play 账号下，打开「付款和订阅 → 订阅」也能找到对应记录。两处作用不同，建议都看一眼。

**容易踩坑**　已扣款但 Claude 仍显示免费版时，先核对登录的 Claude 账号和 Play 订单状态。不要再买一次。按 [Claude 账单帮助](https://support.claude.com/en/articles/8325618-paid-plan-billing-faqs)联系支持，订单详情只交给官方客服。

## 6. 手机收尾与续订

**怎么做**　如果排查期间改过手机语言或时区，可以恢复原设置。一般不必先退出 Claude；如应用要求重新验证，按官方提示处理。不需要手机端时，可以保留、退出或卸载 App。

**怎么确认**　检查日期、时间和日常网络恢复正常，确认调试已关闭。需要停止续费时，用**原付款账号**到 Google Play「付款和订阅 → 订阅 → Claude」取消，并核对页面显示的到期日。

**容易踩坑**　[卸载 App 不会取消订阅](https://support.google.com/googleplay/answer/7018481?hl=zh-Hans)。不要仅凭手机上没有图标判断已经停扣。

## 7. 回到电脑使用同一个 Claude 账号

手机上用 Google 登录的，回到电脑仍然选 **Continue with Google**，并选择第 5 步里登录 Claude 的 Google 账号。它不一定是 Google Play 扣款用的账号。

- **直接使用 Claude**：打开 [Claude 官网](https://claude.ai/) 或[官方桌面版](https://claude.com/download)，在官方页面完成登录和验证。
- **在 AirLite 里使用独立浏览器**：按[快速开始](../README.md#快速开始)开启防护，进入「账号 → 添加账号」，填昵称，核对第 1 步选好的专属节点，点「创建账号」。等账号网络检测通过，打开该账号的浏览器，进入 Claude 官网登录。已有隔离环境就直接打开，不用再建一个。

**怎么确认**　在 Claude 设置里核对账号和套餐。看到同一账号显示 Pro 就完成了，不用重新绑卡或付费。AirLite 的「创建账号」只创建本机浏览环境，不会注册 Claude 账号。

## 8. 在 AirLite 中授权反代

> [!IMPORTANT]
> 请遵守 Claude/Anthropic 的服务条款，仅限本人账号使用。**Pro 订阅不包含第三方反代许可。** [Anthropic 的授权规则](https://code.claude.com/docs/en/legal-and-compliance)禁止第三方应用代接 Claude.ai 登录或代用户通过个人套餐凭据转发请求。没有另行取得适用许可，请停在第 7 步。开发集成可使用[官方 API](https://platform.claude.com/docs/en/home)，单独计费。

在 AirLite 左侧点「账号」，打开目标账号卡片，找到「账号详情 → 开始使用」。首页的「反代」是总开关，这里设置的是**哪一个账号可以参与**。

<img src="screenshots/account-steps.png" width="760" alt="账号详情的开始使用区域。第一行是登录账号，第二行是授权反代，第三行是启用账号。图中尚未登录或授权。" />

1. **核对账号。** 看第 ① 行「登录 Claude」是否显示「已登录：」和预期账号。它与浏览器里的网页登录状态分开显示。当前版本点「登录账号」会先打开该账号的反代权限；只想访问官网时，请用第 7 步的「打开浏览器」。
2. **授权反代。** 确认是本人账号且接入已获许可后，看第 ② 行。若按钮是「授权反代」，点一次；若已经是「取消授权」，说明本地权限已打开，不用再点。按钮不可用时，先确认首页「环境防护」已通过、第一行已显示登录成功。
3. **确认结果。** 手动开启后会提示「这个账号的反代已开」。第 ② 行显示「已允许反代使用这个账号的额度。」且按钮变为「取消授权」，就说明本地授权已保存。要撤回时，点「取消授权」。

第 ③ 行「启用账号」单独显示账号是否启用。**已授权不等于已启用，也不代表请求已经成功。** 上图只用于找按钮，展示的是授权前的状态。

---

[返回首页](../README.md) · [Android 官方 ADB 文档](https://developer.android.com/tools/adb?hl=zh-cn) · [Claude 支持中心](https://support.claude.com/)
