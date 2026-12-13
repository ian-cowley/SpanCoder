![Glacier.SpanCoder Banner](assets/banner.jpg)

# SpanCoder IDE

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Build & Release](https://github.com/ian-cowley/Glacier.SpanCoder/actions/workflows/release.yml/badge.svg)](https://github.com/ian-cowley/Glacier.SpanCoder/actions/workflows/release.yml)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.SpanCoder` (**SpanCoder IDE**, `v1.1.12`) is a cross-platform code editor and IDE built on `.NET 10+` and Avalonia UI. It isolates UI rendering, text buffer indexing, AI tool execution, and extensions into separate processes over authenticated binary TCP IPC sockets.

Because large files, language servers, and formatters execute outside the Avalonia UI process (`SpanCoder.Engine` and plugin hosts), editing multi-megabyte source files stays fluid, and an engine crash automatically respawns and replays buffered edits from `IpcEngineConnection`.

![Glacier.SpanCoder Overview](assets/overview.jpg)

![SpanCoder IDE Interface](docs/images/spancoder_ide_interface.png)

## Quick Start

```powershell
git clone https://github.com/ian-cowley/Glacier.SpanCoder.git
cd Glacier.SpanCoder
dotnet build SpanCoder.slnx -c Release
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj
```

Connect the UI client to a headless remote engine over TCP or SSH tunnel:

```powershell
$env:SPANCODER_IPC_TOKEN = "replace-with-shared-secret"
./SpanCoder.Engine --listen --port 5001
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj -- --connect 127.0.0.1:5001 --map-path "C:\local\repo=/remote/repo"
```

Run tests (`dotnet test src/SpanCoder.Tests/SpanCoder.Tests.csproj -c Release`) or publish Native AOT (`dotnet publish src/SpanCoder.App/SpanCoder.App.csproj -c Release -r win-x64 --self-contained -p:PublishAot=true -p:OptimizationPreference=Speed -p:TrimMode=link`).

## Key Capabilities

| Area | Core Components | Engineering Edge |
| :--- | :--- | :--- |
| **Editing & Split Panes** | `PieceTable`, `LineIndex`, `TextEditorCanvas`, `EngineHost` | `Vector<long>` SIMD line indexing, atomic deduplicated saves, `{}`/`#region` folding, Vim & Zen modes |
| **Workspace, LSP & DAP** | `SidebarFileTree`, `LspClient`, `PtyHost`, `IsSafeDebuggerPath` | `.sln`/`.slnx` tree, ErrorLens/CodeLens, Windows ConPTY / out-of-process Unix `/usr/bin/script` PTY, symlink-safe GDB/DAP |
| **AI, Extensions & Collab** | `AiChatPanel`, `ExtensionManager`, `CrdtDocument`, `DpapiHelper` | OpenAI/Gemini/Ollama completions, DPAPI / AES-256-GCM V3 (`"SPN\x03"`) keys, out-of-process plugins, WebSocket CRDT |
| **Help & Live UI QA** | `HelpWindow` (`F1`), `SpanCoder.LiveUiRunner` | 18 offline help topics with 14 mini-diagrams; 56 Windows UIA3 + 32 Linux Mutter live UI scenarios |

## Platform & Compatibility

`SpanCoder` targets `.NET 10.0` with Avalonia 11.1 (`SkiaSharp` rendering) across Windows (ConPTY + DPAPI), Linux, and macOS (`/usr/bin/script` PTY + AES-256-GCM V3 AAD). Native AOT publishing is verified on `win-x64`, `linux-x64`, and `osx-arm64`.

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — build the solution, open a workspace, and use split panes, terminal, and `F1` Help
- [User Manual](docs/manual.md) — editor workflows, shortcuts, workspace, LSP/DAP, terminal, Git, and settings
- [AI Agent & Extensions Guide](docs/manual/ai-and-extensions.md) — AI tool calls, API key encryption, Ollama ghost text, and `plugin.json` plugins
- [Remote Host, CRDT Collaboration & Hardware Guide](docs/manual/remote-collab-and-hardware.md) — remote engine flags, CRDT server, Serial REPL, UF2 flashing, and GDB DAP
- [Architecture](docs/architecture.md) and [Changelog](CHANGELOG.md) — process boundaries, `PieceTable`, Native AOT setup, and release history (`v1.0.2`–`v1.1.12`)

## Part of the Glacier Ecosystem

`Glacier.SpanCoder` applies zero-allocation buffer design and Native AOT discipline across the [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem):

- [Glacier.Studio](https://github.com/ian-cowley/Glacier.Studio) — sibling Photino.Blazor desktop AI IDE and cluster cockpit
- [Glacier.Notebook](https://github.com/ian-cowley/Glacier.Notebook) — interactive Roslyn C# + SQL + `Polaris` notebook IDE
- [Glacier.Remote](https://github.com/ian-cowley/Glacier.Remote) — zero-allocation Avalonia P2P LAN remote workstation client
- [Glacier.Desktop](https://github.com/ian-cowley/Glacier.Desktop) — retained-mode GPU desktop UI and virtualized grid engine

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · MIT License ([LICENSE](LICENSE))  
Developed with Antigravity (Google DeepMind) and Claude.

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
