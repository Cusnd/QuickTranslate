# Changelog

All notable changes to **QuickTranslate** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.2.0] - 2026-12-07

### Added
- **同二进制双角色省内存架构**：默认以纯 Win32 消息循环托盘宿主常驻（零 WPF/D3D9/显卡驱动/输入法模块注入），呼出或打开设置时通过限当前用户的本地命名管道按需驱动 `--ui-worker` 子进程；活跃期保持亚毫秒 IPC 与热开体验，深度空闲 120 秒后子进程自动优雅退出归还全部原生内存与线程（支持 `--in-process` 回退与 `QUICKTRANSLATE_WORKER_IDLE_SECONDS` 环境变量）
- **持久化用户配置存储**：默认将配置保存至 `%LOCALAPPDATA%\QuickTranslate\config.json`，首次启动自动从程序目录导入旧配置并转换相对密钥路径；支持 `.portable` 便携标记、`QUICKTRANSLATE_CONFIG_PATH` / `QUICKTRANSLATE_CONFIG_DIR` 覆盖与配置版本保护
- 默认系统提示词新增 `|||` 语境/语气分隔符及中式英语/中英混排意图重写支持

### Changed
- **热开响应全面提速**：移除原本多层人为帧栅栏与 `DwmFlush` 等待，隐藏态清理分层窗口表面后直接以平滑首帧呈现，实测热开到桌面可见延迟从 ~89 ms 降至 ~13 ms
- **流式渲染与笔记本节能优化**：增量维护预览文本长度与非空白状态，消除流式期间反复读取 `TextBox.Text` 引发的全文拷贝与 `GetRectFromCharacterIndex` 布局风暴；首 token 改为 `Render` 优先级即时刷新（~14 ms → ~0.5 ms）；将呼吸点/流光/光标装饰限制在 30 Hz 节拍，等待与流式阶段 CPU 与渲染唤醒显著下降
- **按需阴影烘焙与样式拆分**：`ShadowNineSlice` 改为同步仅烘焙当前命中的 1 档、其余 5 档后台异步预热冻结，大幅降低首开与跨 DPI 切换卡顿；移除 `Theme.xaml` 重复调色板合并，并将设置页专用样式拆至按需加载的 `Themes/SettingsTheme.xaml`
- **选区捕获、粘贴与 SSE 流解析提速**：新增标准 Win32 `Edit` 限时极速选区通道（自动拦截密码框），在复制/粘贴短窗内启用高精度计时器并重叠焦点与组合键释放等待；SSE 单行事件改用 `Utf8JsonReader` 零对象树解析，并启用 HTTP/2 连接复用

### Fixed
- 修复冷开浮窗第一键直接输入中文拼音时因 WPF 文本服务尚未挂载触发 `TextStore.GrantLock` 崩溃的问题
- 修复退出动画期间再次按下热键误触发二次选区捕获、以及等待选区期间切换前台窗口导致目标窗口被篡改的竞态问题
- 修复 `build.bat` 与发布工作流对 `.portable` 及本地配置文件的排除和备份保护

## [1.1.0] - 2026-12-06

### Changed
- 全新 **轻盈浮岛（Airy Island）** 极简浮窗视觉设计：空态 `22px` 柔和胶囊与展开态 `16px` 卡片弹簧形变、深/浅色双层质感译文托盘、宽柔双层弥散投影与顶部 `1px` 内高光描边
- 优化全状态微交互与视觉层级：左侧状态呼吸点与柔光光晕、右侧 `↵ Enter / ↵ 翻译` 微缩键帽、流式分割线流光与尾部闪烁光标、译文就绪后原文微退暗、`就绪 [↵ 粘贴]` 快捷键徽章及无框胶囊图标按钮
- 精校中英文混排光学对齐（`≤ 0.5px` 精度）、多行行高与选中高亮透明度，并同步优化设置窗口深色标题栏配色与浅色主按钮对比度

### Fixed
- 修复装饰性阴影扩展区域拦截外部鼠标点击的问题（通过 `WM_NCHITTEST` 对卡片圆角轮廓外返回 `HTTRANSPARENT` 穿透点击）
- 修复长原文突破 `MaxLines="4"` 上限挤压译文区、矮屏高度受限时底栏被挤出可视区，以及流式尾光标在右边缘与悬浮滚动条重叠的问题
- 修复单行原文向上展开时轻微跳动、重开浮窗时 `Enter` 键帽文字裁切、以及修改原文后点击「复制」误将左侧状态点标绿的状态联动问题
- 补齐图标按钮与状态快捷键的无障碍名称（UI Automation）播报，并扩充阴影点击穿透、多 DPI 阴影采样、向上展开与流式尾光标回归测试

## [1.0.0] - 2026-12-06

### Added
- 全局快捷键（默认 `Alt+Q`）呼出鼠标旁浮窗，支持流式翻译与二次 `Enter` 自动粘贴回原窗口
- 划词翻译并原地替换，支持优先 Windows UI Automation 读取与安全 `Ctrl+C` 回退（自动跳过终端与 VS Code），替换时保留首尾空白
- 双重 API Key 来源支持：设置内直接填写（Windows DPAPI 当前用户加密保存）或从 `.env.local` 按需读取
- DeepSeek / OpenAI 兼容接口支持，默认模型 `deepseek-flash`，支持自定义 API 地址、模型、Temperature、系统提示词与推理强度（`reasoning_effort`）
- Prompt 注入隔离边界（动态随机标签防碰撞）与重定向凭据防泄漏保护
- 外观主题支持跟随 Windows 系统、浅色与深色模式，并在设置中即时预览
- 系统托盘常驻、自定义全局快捷键录制、开机自启开关与空闲内存回收
- GitHub Actions 持续集成与 Tag 自动发布工作流（支持免安装单文件版与轻量便携版 + SHA256 校验）
