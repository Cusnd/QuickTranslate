# Changelog

All notable changes to **QuickTranslate** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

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
