# Tutorial: Getting Started with SpanCoder IDE

This walkthrough covers building `Glacier.SpanCoder`, running the Avalonia desktop IDE, opening a workspace, and connecting optional AI or remote engine workflows.

## Prerequisites

- **.NET 10 SDK** installed on Windows, Linux, or macOS.
- Optional: Ollama (`http://localhost:11434`) for offline ghost-text completions, or external language servers (`clangd`, `jdtls`, `csharp-ls`).

## Step 1: Build, Test, and Launch

From the `Glacier.SpanCoder` root directory:

```powershell
dotnet build SpanCoder.slnx -c Release
dotnet test src/SpanCoder.Tests/SpanCoder.Tests.csproj -c Release
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj
```

`SpanCoder.App` automatically spawns `SpanCoder.Engine` as a separate authenticated IPC process.

## Step 2: Open a Workspace and Navigate

Inside the IDE:

1. Press `Ctrl+Shift+O` to open a folder, or `Ctrl+Shift+L` to open a `.sln` / `.slnx` solution.
2. Press `Ctrl+Shift+P` for Search Everywhere across files, actions, and `@` symbols.
3. Split the editor horizontally (`Ctrl+E, H`) or vertically (`Ctrl+E, V`). Edits and undo/redo history stay synchronized across panes.
4. Press `F1` anywhere (or click `?`) to open the searchable offline Help Center.

## Step 3: Optional — Connect to a Headless Remote Engine

Start `SpanCoder.Engine` on a remote host with a shared token, then connect your local UI client:

```powershell
$env:SPANCODER_IPC_TOKEN = "replace-with-shared-secret"
./SpanCoder.Engine --listen --port 5001
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj -- --connect 127.0.0.1:5001 --map-path "C:\local\repo=/remote/repo"
```

## Step 4: Next Stops

- Read [`docs/manual.md`](../manual.md) for Vim mode, LSP diagnostics, DAP debugging, and embedded PTY terminals.
- Read [`docs/manual/ai-and-extensions.md`](../manual/ai-and-extensions.md) and [`docs/manual/remote-collab-and-hardware.md`](../manual/remote-collab-and-hardware.md) for plugins, CRDT collaboration, and UF2 flashing.
