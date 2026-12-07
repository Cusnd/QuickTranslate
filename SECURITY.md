# 安全策略 / Security Policy

## 支持的版本 / Supported Versions

安全修复默认提供给最新的正式发布版本（[Releases](https://github.com/Cusnd/QuickTranslate/releases)）。

Security fixes are provided for the latest official release.

## 漏洞反馈 / Reporting a Vulnerability

如果你发现了安全漏洞（例如凭据泄露、剪贴板/选区越权读取、Prompt 注入绕过或任意代码执行等），**请勿**在公开 Issue 中直接披露细节。

请通过以下任一私密渠道反馈：

1. **GitHub Security Advisories（推荐）**：前往本仓库的 **Security → Advisories → Report a vulnerability** 提交私密报告。
2. **邮件联系**：发送漏洞详情、复现步骤与影响范围至维护者邮箱（见 Git 提交记录或 GitHub 主页）。

If you discover a security vulnerability, please **do not** open a public issue. Instead, report it privately via **GitHub Security Advisories** (`Security → Advisories → Report a vulnerability`) or by contacting the maintainer directly.

我们会在收到报告后尽快确认、评估并安排修复。

## 安全与隐私设计说明 / Security & Privacy Design

QuickTranslate 在本地运行，直接与用户配置的 API 端点通信，不包含任何遥测或第三方中转服务：

- **API Key 保护**：
  - 「直接填写 API Key」模式使用 Windows 当前用户作用域的 **DPAPI** 加密，仅密文写入 `config.json`，换设备或 Windows 账户后无法解密。
  - 「从 `.env` 文件读取」模式在设置中检测密钥，并在每次翻译时读取。配置中只记录文件路径。
  - 默认配置位于 `%LOCALAPPDATA%\QuickTranslate\config.json`。该文件缺失时会导入可执行文件旁的旧 `config.json`，保留旧文件和密钥文件。迁移直接保留 DPAPI 密文。删除用户配置后，保留的旧文件可能再次被导入。
  - 在程序旁创建 `.portable` 可启用便携配置。`QUICKTRANSLATE_CONFIG_PATH`（绝对 `.json` 文件）优先于 `QUICKTRANSLATE_CONFIG_DIR`（绝对目录），两者都优先于便携标记。请为这些位置选择仅可信用户可写的目录，配置中的 API 地址决定密钥和原文的接收方。
  - 本地 `build.bat` 从干净的暂存目录更新程序，在 `dist\` 保留本地文件，并将非发布文件备份到 `dist-backups\`。分享程序请使用发布压缩包。运行目录和备份可能含个人配置、DPAPI 密文或明文密钥。发布包排除 `config.json`、`.env*` 和 `.portable`。
- **网络与凭据边界**：
  - 仅允许 `https://` API 地址（以及用于本地调试的回环地址 `http://localhost` / `http://127.0.0.1`），拒绝带 URL 凭据、查询参数或片段的地址。
  - 禁用带 Authorization 头请求的自动 HTTP 重定向（如 307/308），防止凭据被转发到第三方域名。
  - 服务端错误响应会脱敏，不在 UI 中回显原始响应体。
- **Prompt 隔离**：
  - 待翻译文本始终被 `<translate_input>` 边界标签包裹；当原文包含同名标签时，自动生成随机十六进制后缀标签，防止提示词注入。
- **选区读取与剪贴板保护**：
  - 划词读取优先使用 Windows UI Automation（UIA），仅在支持的普通应用中且 UIA 不可用时才回退 `Ctrl+C`，并主动跳过 VS Code 与终端窗口。
  - 选区和剪贴板读取均有长度上限（4000 个 UTF-16 代码单元）及空字符边界检查。
  - 自动粘贴前会校验剪贴板序列号与归属窗口，避免在其他程序覆盖剪贴板后误粘贴。
