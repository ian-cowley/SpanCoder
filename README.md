![Glacier.SpanCoder Banner](assets/banner.jpg)

# SpanCoder IDE

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Compatible-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.SpanCoder` (SpanCoder IDE, `v1.1.12`) is a cross-platform code editor and integrated development environment built on .NET 10+ and Avalonia UI. It separates UI rendering, text buffer indexing, AI tool execution, and extensions into isolated processes communicating over authenticated TCP IPC sockets.

Because heavy files, plugins, and language servers run outside the UI process (`SpanCoder.Engine` and plugin host processes), editing multi-megabyte files or running tools and formatters does not freeze the Avalonia UI thread, and an engine restart replays buffered edits automatically.

![SpanCoder IDE Interface](docs/images/spancoder_ide_interface.png)

## Install

Clone and run from source with the .NET 10 SDK:

```bash
git clone https://github.com/ian-cowley/Glacier.SpanCoder.git
cd Glacier.SpanCoder
dotnet build SpanCoder.slnx -c Release
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj
```

To publish a Native AOT desktop binary (with `SpanCoder.App.csproj` excluding third-party `Avalonia.Base` trim warnings `IL2026`, `IL2104`, and `IL3053` from `TreatWarningsAsErrors`):

```bash
dotnet publish src/SpanCoder.App/SpanCoder.App.csproj -c Release -r win-x64 --self-contained -p:PublishAot=true -p:OptimizationPreference=Speed -p:TrimMode=link
```

## Quick Start

```bash
# 1. Open the desktop IDE locally (spawns SpanCoder.Engine automatically)
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj

# 2. Or start a headless remote engine and connect the UI client over TCP/SSH tunnel
export SPANCODER_IPC_TOKEN="replace-with-shared-secret"
./SpanCoder.Engine --listen --port 5001
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj -- --connect 127.0.0.1:5001 --map-path "C:\local\repo=/remote/repo"
```

Inside the IDE, press `Ctrl+Shift+O` to open a folder or `Ctrl+Shift+L` for a `.sln`/`.slnx` solution, `Ctrl+Shift+P` for Search Everywhere, `F5` to start debugging, and `Ctrl+,` for Settings.

## What You Can Do

- **Built-In Offline Help Center (`F1`)**: Press `F1` anywhere (or click **Help** / `?` in the toolbar and dialogs) for context-aware, searchable documentation with 18 topics, 14 illustrated mini-diagrams, live shortcut chips, and **Try It Now** actions.
- **Large-File Editing & Split Views**: Edit thread-safe `Document` and `PieceTable` buffers backed by SIMD-accelerated line indexing (`LineIndex`), share undo/redo and dirty state across split panes (`Ctrl+E, H`, `Ctrl+E, V`, `Ctrl+E, U`), save atomically with deduplicated disk writes (`EngineHost.HandleSaveFile` and `AtomicFileWriter`), fold `{}`/`#region` blocks and LSP ranges, or toggle Vim mode (`Ctrl+Alt+V`) and Zen Mode (`Ctrl+K, Z`).
- **Workspace, LSP, and DAP Debugging**: Browse `.sln`, `.slnx`, and `.csproj` projects, manage NuGet packages, connect non-blocking per-extension stdio LSP servers (`clangd`, `jdtls`, `csharp-ls`), inspect ErrorLens diagnostics and C# CodeLens reference counts, run embedded Windows ConPTY or CLR-safe out-of-process Unix `/usr/bin/script` PTY terminals (`PtyHost`), and debug via `.spancoder/launch.json` with symlink-safe `gdbPath` validation (`IsSafeDebuggerPath`).
- **Git & Diff Inspection**: View gutter change markers, inline Git blame annotations, branch/commit controls, and side-by-side diffs.
- **Embedded AI Agent & Local Ollama Completions**: Chat with OpenAI, Gemini, or local Ollama models with workspace tool calls, manual command approval or YOLO mode, DPAPI or AES-256-GCM V3 AAD (`"SPN\x03"`) encrypted API keys (`DpapiHelper`), and offline Fill-in-the-Middle ghost text.
- **Out-of-Process Extensions**: Bundle `Languages` (`.py`, `.cpp`, `.rs`, `.go`, `.c`, `.h`, `.java`), `Prettier`, and `HtmlPreview` plugins over authenticated loopback sockets.
- **Remote Engine, CRDT Collaboration & Microcontroller Tooling**: Attach the UI to remote headless engines (`--connect` / `--map-path`), co-edit files over sequence CRDT WebSockets (`Collab`), open a Serial REPL, flash verified 512-byte `.uf2` images, and deploy/debug via GDB DAP (`HardwareDeployWindow`).

## Platform & Compatibility

- **Runtime**: .NET 10.0 (`net10.0`) with Avalonia 11.1 (`SkiaSharp` canvas rendering) across Windows (ConPTY + DPAPI), Linux, and macOS (out-of-process `/usr/bin/script` PTY + AES-256-GCM V3 AAD fallback). Native AOT publishing is verified on `win-x64`, `linux-x64`, and `osx-arm64`.
- **Optional Local Services**: Ollama (`http://localhost:11434`, defaults to `qwen2.5-coder:1.5b` / `qwen2.5-coder:7b`) for offline ghost text, plus external LSP/DAP executables (`clangd`, `jdtls`, `gdb-multiarch`) when used.

## Testing

Run the unit and Avalonia Headless UI test suites (`SpanCoder.Tests`):

```bash
dotnet test src/SpanCoder.Tests/SpanCoder.Tests.csproj -c Release
```

For real, non-headless OS desktop UI testing (driving actual window launches, mouse clicks/drags, keystrokes, responsiveness checks, and screenshots), see `tools/SpanCoder.LiveUiRunner/`:
- **Windows (`SpanCoder.LiveUiRunner.csproj`)**: 56-scenario UIA3 + Win32 `SendInput` runner (`net10.0-windows`).
- **Linux (`run_linux_live_ui_tests.py`)**: 32-scenario Mutter + Xwayland (`libX11` / `libXtst`) runner.

## Documentation

- [User Manual](docs/manual.md) — Core editor workflows, shortcuts, workspace, LSP/DAP, terminal, Git, and settings
- [AI Agent & Extensions Guide](docs/manual/ai-and-extensions.md) — AI tool calls, API key encryption, Ollama ghost text, and `plugin.json` extensions
- [Remote Host, CRDT Collaboration & Hardware Guide](docs/manual/remote-collab-and-hardware.md) — Remote engine CLI flags, collaboration server, Serial REPL, UF2 flashing, and GDB DAP
- [Architecture](docs/architecture.md) — Process boundaries, thread-safe `PieceTable`, atomic save, out-of-process PTY, Native AOT trim setup, and `DpapiHelper` V3 AAD
- [Changelog](CHANGELOG.md) — Release history (`v1.0.2` through `v1.1.12`)

## License & Credits

Licensed under the [MIT License](LICENSE). Copyright (c) 2026 Ian Cowley.

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
