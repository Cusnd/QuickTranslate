# QuickTranslate

<p align="center">
  <strong>轻量级 Windows 系统托盘翻译工具 — 按下快捷键，流式翻译，再按一次回车直接粘贴或替换回原窗口</strong>
</p>

<p align="center">
  <a href="https://github.com/Cusnd/QuickTranslate/actions/workflows/ci.yml"><img src="https://github.com/Cusnd/QuickTranslate/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/Cusnd/QuickTranslate/releases/latest"><img src="https://img.shields.io/github/v/release/Cusnd/QuickTranslate?display_name=tag" alt="Latest Release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6" alt="Windows 10/11 x64">
  <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4" alt=".NET 8 WPF">
</p>

<p align="center">
  <strong>简体中文</strong> | <a href="README.en.md">English</a>
</p>

---

**QuickTranslate** 是一个常驻 Windows 系统托盘的轻量级翻译工具（基于 .NET 8 WPF，**零外部 NuGet 依赖**）。在任意正在输入的应用中按 **Alt+Q** 呼出鼠标旁浮窗，输入中文并按 **Enter**，译文会实时流式呈现在下方预览区，光标始终留在原文框；想微调译文时直接改原文再按 **Enter** 即可重译；看到「就绪」后，原文未改动时再按一次 **Enter** 就会通过 `Ctrl+V` 将译文粘贴回原窗口（若无目标输入窗口，则复制到剪贴板）。聊天消息仍由你自己决定是否发送。

## 核心特性

- **极速输入翻译流**：呼出 → 输入 → `Enter` 流式翻译 → `Enter` 自动粘贴回原窗口，双手不离键盘。
- **划词翻译并原地替换**：按 **Alt+Q** 时若检测到选中文字（最多 4000 个 UTF-16 代码单元），浮窗会自动抓取选区正文并立即请求翻译；按 **Enter** 替换原选区时自动保留首尾空白。
- **零外部依赖 & 轻量低占**：纯 .NET 8 + Windows 原生互操作实现，内置空闲内存回收，无任何第三方 NuGet 包或后台遥测。
- **安全与隐私优先**：
  - 支持直接填写 API Key（通过 Windows 当前用户 **DPAPI** 加密保存）或从 `.env.local` 按需读取。
  - 内置 Prompt 注入隔离边界（动态随机标签防碰撞），防止将待翻译的提问或指令误当作对话执行。
  - 优先通过 Windows UI Automation 读取选区，仅在支持的普通应用中且 UIA 不可用时回退 `Ctrl+C`，并自动跳过 VS Code 与已识别的终端窗口。
- **灵活模型与外观配置**：默认接入 DeepSeek（`deepseek-flash`，兼容任意 OpenAI Chat Completions 接口），支持自定义系统提示词、Temperature、推理强度（`reasoning_effort`）及外观主题（跟随系统 / 浅色 / 深色）。

## 下载与快速开始

### 1. 下载预编译版本（推荐）

前往 [GitHub Releases](https://github.com/Cusnd/QuickTranslate/releases/latest) 下载适用于 Windows 10/11 (x64) 的发布包：

| 发布包 | 说明 | 是否需要 .NET 8 运行库 |
| --- | --- | --- |
| `QuickTranslate-*-win-x64-standalone.zip` | **免安装单文件版**（推荐普通用户，解压即用） | 不需要（已内嵌） |
| `QuickTranslate-*-win-x64-framework-dependent.zip` | **轻量便携版**（体积仅数百 KB） | 需要 [.NET 8 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) |

> [!TIP]
> 1. 请先解压压缩包，再双击 `QuickTranslate.exe`。两个版本默认都将设置保存在当前 Windows 用户的配置目录。
> 2. 下载后可通过 `SHA256SUMS.txt` 校验压缩包完整性。
> 3. 本项目目前未购买商业代码签名证书，首次启动如遇 Windows Defender SmartScreen 提示，点击「更多信息」→「仍要运行」即可。

### 2. 配置 API Key

双击右下角系统托盘图标（或右键 → **设置…**），在「API Key 来源」中选择一种方式：

- **直接填写 API Key**：粘贴密钥，可点击「显示」核对输入。保存时由 Windows 当前用户 DPAPI 加密，`config.json` 中仅保存密文。更换电脑或 Windows 账户后若提示无法解密，重新输入并保存即可。
- **从 `.env` 文件读取**（新安装和旧配置默认）：参考 [.env.example](.env.example)，在 `.env.local` 中设置 `DEEPSEEK_API_KEY`。路径留空时默认读取 Windows 桌面的 `.env.local`，也可指定其他路径。支持空行、注释、`export` 前缀与单/双引号；每次翻译都会重新读取文件。切换回此方式并保存后，先前直接填写的密文会从配置中清除。

> [!WARNING]
> 分享程序时请使用原始发布压缩包。本地运行目录和构建备份可能包含个人配置、密文或明文密钥文件。

## 快捷键与交互

| 操作 | 效果 |
| --- | --- |
| `Alt+Q`（可自定义） | 在鼠标旁打开浮窗；再按一次取消并回到原窗口。从托盘菜单呼出时输入框为空 |
| `Enter` | 首次输入或修改原文后开始翻译；译文「就绪」且原文未改动时，松开按键自动粘贴回原窗口（或复制到剪贴板） |
| `Shift+Enter` | 在原文框内换行 |
| `Ctrl+R` | 取消进行中的翻译，按当前原文重新翻译 |
| `Esc` | 取消并回到原窗口（不改动原选区） |
| 点击浮窗外 | 收起浮窗，保留新点击窗口的焦点 |
| 仅复制 | 复制预览区中已完成的译文，不关闭浮窗，可继续编辑原文 |

> **保留组合键**：`Ctrl+C`、`Ctrl+V`、`Ctrl+R` 和 `Shift+Enter` 为保留键，不能设为全局快捷键。
>
> **语境与中式英语提示**：默认提示词支持直接输入中文、中英混排或 Chinglish（按真实表达意图地道重写，而非逐字直译或机械润色）；如需补充语境或语气，可在原文后加 `|||` 说明（例如 `I am thinking abot why you are 痴迷于 没有实际价值的事情|||开玩笑的语气`），`|||` 及其后内容仅作语境参考，不会出现在译文中。

## 设置与配置文件

右键托盘图标可呼出翻译、打开设置、打开配置文件、切换开机自启或退出。

- **模型与参数**：默认 API 地址为 `https://api.deepseek.com`（支持任意 OpenAI 兼容 HTTPS 接口及本地 `http://localhost` 调试接口），默认模型为 `deepseek-flash`，Temperature 为 `0.5`，粘贴延迟为 `90` 毫秒。旧配置中官方 DeepSeek 地址下的 `deepseek-chat` 会在加载时自动迁移为 `deepseek-flash`。
- **推理强度（`reasoningEffort`）**：默认为「关闭（最快，默认）」（`"none"`），也可选 `low` / `high` / `max`；选择「跟随服务端默认」会保存为空字符串并在请求中省略 `reasoning_effort` 字段。
- **外观主题（`theme`）**：默认跟随 Windows 应用主题（`system`），也可固定为浅色（`light`）或深色（`dark`）。设置界面切换后立即预览，保存生效，取消则恢复原主题。
- 默认配置位于 `%LOCALAPPDATA%\QuickTranslate\config.json`。该文件不存在时，程序会从当前可执行文件旁导入旧 `config.json`，并保留原件。删除用户配置后，下次启动可能再次导入。升级旧安装时，可先在原安装目录运行一次新版程序。
- 需要便携配置时，在可写的程序目录创建名为 `.portable` 的空文件。也可用 `QUICKTRANSLATE_CONFIG_PATH` 指定绝对 `.json` 文件路径，或用 `QUICKTRANSLATE_CONFIG_DIR` 指定绝对目录。优先顺序为文件变量、目录变量、便携标记、用户配置。仅默认用户配置会导入旧文件。
- 相对密钥路径以当前配置文件所在目录为基准。导入时会把旧相对路径转换为指向原位置的绝对路径。移动密钥文件后请更新设置。留空仍读取 Windows 桌面的 `.env.local`。
- 手动编辑配置后重启生效。配置损坏时，可从托盘打开出错的文件检查，或从设置保存修复。修复旧配置会写入用户配置目录。遇到更高的配置版本时，请先升级程序再翻译或保存。
- **开机自启**：默认关闭，通过当前用户注册表 `Run` 项管理（仅匹配带引号的当前可执行文件路径）。
- **粘贴保护**：若焦点已切换或系统阻止模拟输入，可手动 `Ctrl+V` 粘贴；若期间其他程序改写了剪贴板，请重新复制译文。

## 从源码构建与测试

环境要求：Windows 10/11 + [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（无外部 NuGet 依赖，可离线构建）。

### 本地构建与运行

```powershell
# 克隆仓库
git clone https://github.com/Cusnd/QuickTranslate.git
cd QuickTranslate

# 编译与运行单元测试
dotnet build QuickTranslate.sln -c Release
dotnet run --project tests/QuickTranslate.Tests -c Release --no-build

# 发布轻量便携版到 dist\ 并运行
cmd /c build.bat
cmd /c run.bat
```

`build.bat` 会停止本仓库 `dist\` 中运行的程序，在新的暂存目录发布，再更新 `dist\` 中的程序文件。个人配置、密钥文件和 `.portable` 标记保留在原位置。脚本也会将本地非发布文件复制到 `dist-backups\` 下的时间戳目录。请妥善保管这两个目录。

### 构建免安装单文件版

```powershell
dotnet publish src/QuickTranslate/QuickTranslate.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish/standalone
```

### 测试模式说明

- **默认单元测试**（模拟剪贴板与离屏 WPF，CI 自动执行）：
  ```powershell
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build
  ```
- **真实剪贴板测试**（仅在可覆盖剪贴板的独立 Windows 会话中使用）：
  ```powershell
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build -- --clipboard
  ```
- **真实 API 冒烟测试**（默认读取桌面 `.env.local`，也可在参数后指定文件路径）：
  ```powershell
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build -- --live
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build -- --live-injection
  ```

## 自动发布（CI/CD）

本项目使用 GitHub Actions 实现持续集成与自动发版：

- **持续集成**（[.github/workflows/ci.yml](.github/workflows/ci.yml)）：在每次向 `main` / `master` 推送或提交 Pull Request 时，自动在 `windows-latest` 上执行 `Release` 编译与完整单元测试。
- **自动发布**（[.github/workflows/release.yml](.github/workflows/release.yml)）：推送形如 `v1.0.0`（或预发布标签 `v1.0.0-beta.1`）的 Git Tag，或在 Actions 页面手动触发 `workflow_dispatch`，自动完成：
  1. 编译并运行全套单元测试（测试失败则中断发布）；
  2. 将版本号注入程序集，分别打包 **免安装单文件版** 与 **轻量便携版**（附带 `docs/使用说明.txt` 与 `LICENSE`）；
  3. 生成 `SHA256SUMS.txt` 校验文件；
  4. 自动从 [CHANGELOG.md](CHANGELOG.md) 提取对应版本说明（若未找到匹配章节，则回退使用 GitHub 自动生成的 Release Notes）并创建 GitHub Release。

发布新版本步骤示例：

```powershell
# 1. 更新 CHANGELOG.md，添加 ## [1.0.0] - YYYY-MM-DD 章节并提交
# 2. 打标签并推送触发自动发版
git tag v1.0.0
git push origin v1.0.0
```

## 安全与许可

- 安全架构与漏洞反馈流程请见 [SECURITY.md](SECURITY.md)。
- 版本变更记录请见 [CHANGELOG.md](CHANGELOG.md)。
- 本项目基于 [MIT License](LICENSE) 开源。
