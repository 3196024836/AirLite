# 更新记录 / Changelog

格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

## [0.3.0] - 2026-12-10

第一个公开版本。

### 新增
- 四个页面：环境检测（含修复）、账号与反代、订阅与节点、进入前检测；设置里可从 AirLock 导入、检查更新。
- 安装器 `AirLite-Setup-<版本>.exe`：一个文件同时负责新装和升级；自动申请管理员；内容包带 SHA-256 自检；失败回滚。
- WebView2 固定版运行时改为安装时从微软官方下载并核对 SHA-256，安装包不再自带。
- Mihomo、CLIProxyAPI 版本和哈希固定在 `tools/setup/deps.json`。
- 每个版本在 Releases 附带安装包和 `.sha256`。

### 已知限制
- 开机自启未实测。
- GitHub 备份需要先注册 GitHub App，目前不可用。
- 真实睡眠唤醒、换网、TUN 模式还没在真机上验证。

### 许可证
- 以 GPL-3.0 发布。
