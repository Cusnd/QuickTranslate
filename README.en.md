# QuickTranslate

<p align="center">
  <strong>Lightweight Windows system tray translator — press a hotkey, stream translations, press Enter again to paste or replace in place</strong>
</p>

<p align="center">
  <a href="https://github.com/Cusnd/QuickTranslate/actions/workflows/ci.yml"><img src="https://github.com/Cusnd/QuickTranslate/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/Cusnd/QuickTranslate/releases/latest"><img src="https://img.shields.io/github/v/release/Cusnd/QuickTranslate?display_name=tag" alt="Latest Release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT"></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6" alt="Windows 10/11 x64">
  <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4" alt=".NET 8 WPF">
</p>

<p align="center">
  <a href="README.md">简体中文</a> | <strong>English</strong>
</p>

---

**QuickTranslate** is a lightweight Windows system tray translation utility built on .NET 8 WPF with **zero external NuGet dependencies**. Press **Alt+Q** in any app you are typing in, type Chinese text, and press **Enter**. The English translation streams into the read-only preview below while your cursor stays in the input box. Need a tweak? Edit the source text and press **Enter** again to re-translate. Once ready, pressing **Enter** without edits pastes the translation back into the original window via `Ctrl+V` (or copies it to the clipboard if no target window can receive paste). Sending the message always remains under your control.

## Highlights

- **Keyboard-first streaming workflow**: Summon → type → `Enter` to stream → `Enter` to paste back into the active window.
- **Selection-to-replace**: When pressing **Alt+Q** with selected text (up to 4,000 UTF-16 code units), QuickTranslate captures the selection and translates it immediately. Pressing **Enter** replaces the selection while preserving leading/trailing whitespace.
- **Zero NuGet dependencies & low footprint**: Pure .NET 8 WPF + Win32 interop, built-in idle memory reclamation, and no telemetry.
- **Security & privacy by design**:
  - Store your API key either directly in Settings (encrypted with current-user **Windows DPAPI**) or load it on demand from a `.env.local` file.
  - Prompt-injection isolation boundary (`<translate_input>` tags with randomized nonce collision avoidance) keeps questions or commands inside source text strictly as text to translate.
  - Selection capture prefers Windows UI Automation (UIA) and only falls back to `Ctrl+C` in eligible non-terminal apps, explicitly skipping VS Code and recognized terminal windows.
- **Customizable API & appearance**: Defaults to DeepSeek (`deepseek-flash`) and supports any OpenAI-compatible Chat Completions endpoint, custom system prompt, temperature, `reasoning_effort`, and system/light/dark themes.

## Download & Quick Start

### 1. Download a Prebuilt Release (Recommended)

Grab the latest Windows 10/11 (x64) package from [GitHub Releases](https://github.com/Cusnd/QuickTranslate/releases/latest):

| Package | Description | .NET 8 Runtime Required? |
| --- | --- | --- |
| `QuickTranslate-*-win-x64-standalone.zip` | **Self-contained single-file edition** (recommended, ready to run) | No (bundled) |
| `QuickTranslate-*-win-x64-framework-dependent.zip` | **Lightweight portable edition** (~few hundred KB) | Yes — [.NET 8 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) |

> [!TIP]
> 1. Extract the archive and launch `QuickTranslate.exe`. Both editions save settings in your Windows user profile by default.
> 2. Verify archive integrity with `SHA256SUMS.txt` included in each release.
> 3. Because release binaries are not commercially code-signed, Windows Defender SmartScreen may prompt on first launch — click **More info** → **Run anyway**.

### 2. Configure Your API Key

Double-click the tray icon (or right-click → **Settings…**) and pick an **API Key Source**:

- **Direct API Key**: Paste your key (click Show to double-check). On save, Windows encrypts it with current-user DPAPI so only ciphertext is stored in `config.json`. If you move to another machine or Windows account and decryption fails, simply re-enter and save your key.
- **Read from `.env` file** (default for fresh installs and legacy configs): See [.env.example](.env.example). Define `DEEPSEEK_API_KEY` in `.env.local`. Leaving the path blank defaults to `.env.local` on your Windows Desktop, or specify a custom file path. Blank lines, `#` comments, `export`, and single/double quotes are supported, and the file is re-read on every translation. Switching back to `.env` mode removes any previously stored direct key from `config.json`.

> [!WARNING]
> Share the clean release archive. A local installation or build backup can contain personal settings, encrypted credentials, and plaintext key files.

## Shortcuts & Interactions

| Action | Behavior |
| --- | --- |
| `Alt+Q` (customizable) | Open popup near cursor; press again to cancel and return to the previous window. Opening from the tray menu starts with an empty input box |
| `Enter` | Translate on first input or after editing. When ready and unmodified, release to paste back (or copy to clipboard) |
| `Shift+Enter` | Insert a newline in the source input box |
| `Ctrl+R` | Cancel any in-flight request and retry translation with the current source text |
| `Esc` | Cancel and return focus to the previous window without altering the original selection |
| Click outside popup | Dismiss popup while keeping focus on the newly clicked window |
| Copy only | Copy the finished translation to the clipboard while keeping the popup open for edits |

> **Reserved combinations**: `Ctrl+C`, `Ctrl+V`, `Ctrl+R`, and `Shift+Enter` cannot be bound as the global hotkey.
>
> **Chinglish & Context Hints**: The default prompt accepts Chinese, mixed Chinese-English, or rough Chinglish and rewrites from the speaker's underlying intent into natural American English (instead of literal translation or light grammar polishing). Append `|||` followed by a tone or context note (for example, `I am thinking abot why you are 痴迷于 没有实际价值的事情|||joking tone`) to guide phrasing—neither `|||` nor the note appears in the output.

## Settings & Configuration

Right-click the tray icon to summon translation, open Settings, open `config.json`, toggle Start with Windows, or exit.

- **API & Model**: Defaults to `https://api.deepseek.com` (accepts HTTPS endpoints or local loopback HTTP such as `http://localhost`), model `deepseek-flash`, temperature `0.5`, and paste delay `90 ms`. Legacy configs targeting the official DeepSeek origin with `deepseek-chat` migrate in memory to `deepseek-flash`.
- **Reasoning Effort (`reasoningEffort`)**: Defaults to `"none"` (off, fastest). Also supports `low`, `high`, `max`, or server default (saved as empty string, omitting `reasoning_effort` from the API payload).
- **Theme (`theme`)**: Defaults to `system` (follows Windows app theme), or fixed `light` / `dark`. Preview updates immediately in Settings and reverts on cancel.
- The default config is `%LOCALAPPDATA%\QuickTranslate\config.json`. On the first launch without a profile file, QuickTranslate imports `config.json` from beside the running executable. The original stays in place, so deleting the profile file can import it again. To migrate from an older installation, run the updated executable once in that installation directory.
- To use portable storage, create an empty file named `.portable` beside the executable in a writable directory. For a separate configuration, set `QUICKTRANSLATE_CONFIG_PATH` to an absolute `.json` file or `QUICKTRANSLATE_CONFIG_DIR` to an absolute directory. The file override takes priority over the directory override, followed by the marker and then the user profile. Only profile mode imports legacy settings.
- Relative credential paths resolve from the active config directory. Import converts an old relative path to its absolute location. Keep that key file there or update its path in Settings. A blank path still uses the Windows Desktop.
- Manual edits take effect on restart. If a config is damaged, use the tray to open the affected file or save a repair in Settings. A repaired legacy config is saved to the profile. A newer schema requires upgrading QuickTranslate before translating or saving.
- **Launch at Startup**: Off by default; managed via the current user's Registry `Run` key (matched strictly against the quoted current executable path).

## Building from Source & Testing

Prerequisites: Windows 10/11 + [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (no external NuGet packages required).

### Build & Run Locally

```powershell
git clone https://github.com/Cusnd/QuickTranslate.git
cd QuickTranslate

# Build and run unit tests
dotnet build QuickTranslate.sln -c Release
dotnet run --project tests/QuickTranslate.Tests -c Release --no-build

# Publish framework-dependent portable build to dist\ and launch
cmd /c build.bat
cmd /c run.bat
```

`build.bat` stops the executable running from this checkout’s `dist\`, publishes into a fresh staging directory, and updates the shipped files in `dist\`. Local files, including `config.json`, credential files, and `.portable`, stay in place. The script also copies local files to a timestamped folder under `dist-backups\`. Keep both directories private.

### Build Self-Contained Single-File Binary

```powershell
dotnet publish src/QuickTranslate/QuickTranslate.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish/standalone
```

### Test Modes

- **Unit & offscreen WPF tests** (simulated clipboard, run automatically in CI):
  ```powershell
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build
  ```
- **Real clipboard test** (only run in an isolated session where overwriting clipboard content is acceptable):
  ```powershell
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build -- --clipboard
  ```
- **Live API smoke tests** (reads Desktop `.env.local` by default, or pass a custom file path):
  ```powershell
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build -- --live
  dotnet run --project tests/QuickTranslate.Tests -c Release --no-build -- --live-injection
  ```

## CI/CD & Automated Releases

This repository uses GitHub Actions for continuous integration and automated releases:

- **CI** ([.github/workflows/ci.yml](.github/workflows/ci.yml)): Runs on every push/PR to `main` or `master` on `windows-latest`, building `QuickTranslate.sln` in `Release` and running the full test suite.
- **Release** ([.github/workflows/release.yml](.github/workflows/release.yml)): Triggered by pushing a `v*` tag (e.g. `v1.0.0`, or `v1.0.0-beta.1` which is automatically flagged as a pre-release) or manually via `workflow_dispatch`:
  1. Builds and executes the full unit test suite (aborts release on failure);
  2. Injects the tag version into assembly/file metadata and packages both **standalone** and **framework-dependent** `win-x64` zip archives (with `docs/使用说明.txt` and `LICENSE`, guaranteed free of local secrets/configs);
  3. Generates `SHA256SUMS.txt`;
  4. Extracts release notes for the matching version from [CHANGELOG.md](CHANGELOG.md) (falling back to GitHub auto-generated release notes via [.github/release.yml](.github/release.yml)) and publishes the GitHub Release.

To publish a release:

```powershell
# 1. Update CHANGELOG.md with a `## [1.0.0] - YYYY-MM-DD` section and commit
# 2. Tag and push
git tag v1.0.0
git push origin v1.0.0
```

## Security & License

- See [SECURITY.md](SECURITY.md) for the security architecture and vulnerability reporting policy.
- See [CHANGELOG.md](CHANGELOG.md) for release history.
- Licensed under the [MIT License](LICENSE).
