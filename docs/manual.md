# SpanCoder IDE User Manual

This manual covers core editing workflows, keyboard shortcuts, workspace management, LSP/DAP integration, embedded terminals, Git tooling, and configuration in `SpanCoder.App`, `SpanCoder.Shell`, and `SpanCoder.Engine`.

See also:
- [AI Agent & Extensions Guide](manual/ai-and-extensions.md)
- [Remote Host, CRDT Collaboration & Hardware Guide](manual/remote-collab-and-hardware.md)

## Table of Contents

1. [Core Editor, Split Panes, and Folding](#1-core-editor-split-panes-and-folding)
2. [Keyboard Shortcuts and Remapping (`KeybindingsManager`)](#2-keyboard-shortcuts-and-remapping-keybindingsmanager)
3. [Search Everywhere & Find/Replace (`CommandPalette`)](#3-search-everywhere--findreplace-commandpalette)
4. [Solutions, Projects, NuGet, and Build/Hot Reload](#4-solutions-projects-nuget-and-buildhot-reload)
5. [LSP Diagnostics, ErrorLens, and CodeLens](#5-lsp-diagnostics-errorlens-and-codelens)
6. [Interactive Debugging (DAP & `launch.json`)](#6-interactive-debugging-dap--launchjson)
7. [Embedded PTY Terminal & Git Tooling](#7-embedded-pty-terminal--git-tooling)
8. [Settings (`SettingsManager`) & Vim Mode](#8-settings-settingsmanager--vim-mode)

---

## 1. Core Editor, Split Panes, and Folding

- **Piece-Table Buffer & Undo/Redo**: Edits append into pooled buffers (`PieceTable`) while `LineIndex` updates line offsets with SIMD `Vector<long>` shifts so large files remain responsive, backed by per-document Undo/Redo history (`Ctrl+Z` / `Ctrl+Y`) and editor zoom (`Ctrl++`, `Ctrl+-`, `Ctrl+0`, or `Ctrl+Wheel`).
- **Stationary Line-Number Gutter & Unsaved Indicators**: Line numbers and Git diff indicators stay pinned while code scrolls underneath; modified tabs display an `*` indicator (mirrored across split panes) and prompt via `SaveChangesDialog` on close.
- **Multi-Pane Splits**: Divide the active workspace horizontally (`Ctrl+E, H`) or vertically (`Ctrl+E, V`), drag the split handle at the top of the editor pane, or remove splits (`Ctrl+E, U`). Shared documents synchronize across open panes and highlight the focused pane (`#007ACC` border).
- **Structural Code Folding**: Automatically detects brace (`{` / `}`) and `#region` / `#endregion` blocks as well as LSP `textDocument/foldingRange` spans, updating gutter toggle arrows (`▾` / `▸`) and skipping folded lines during caret movement.
- **Zen / Focus Mode**: Press `Ctrl+K, Z` to collapse sidebars, status bar, and chrome for full-canvas editing, restoring your exact prior panel layout on exit.

---

## 2. Keyboard Shortcuts and Remapping (`KeybindingsManager`)

Built-in `[Command]` defaults verified in `SpanCoder.Shell`:

| Command ID | Action | Default Shortcut |
| :--- | :--- | :--- |
| `View.CommandPalette` | Search Everywhere / Command Palette | `Ctrl+Shift+P` |
| `File.Open` | Open File | `Ctrl+O` |
| `File.Save` | Save File | `Ctrl+S` |
| `File.OpenFolder` | Open Folder | `Ctrl+Shift+O` |
| `File.OpenSolution` | Open `.sln` / `.slnx` Solution | `Ctrl+Shift+L` |
| `File.Settings` | Open Settings / Options | `Ctrl+,` |
| `File.Exit` | Exit IDE | `Alt+F4` |
| `Edit.Undo` / `Redo` | Per-document Undo / Redo | `Ctrl+Z` / `Ctrl+Y` |
| `Edit.Cut` / `Copy` / `Paste` | Clipboard operations | `Ctrl+X` / `Ctrl+C` / `Ctrl+V` |
| `Edit.Find` / `Replace` | Quick Find / Quick Replace | `Ctrl+F` / `Ctrl+H` |
| `Edit.FindInFiles` / `ReplaceInFiles` | Find / Replace in Files | `Ctrl+Shift+F` / `Ctrl+Shift+H` |
| `Edit.ToggleLineComment` / `BlockComment` | Comment toggles | `Ctrl+/` / `Ctrl+Shift+/` |
| `Edit.FormatDocument` | Format Document | `Alt+Shift+F` |
| `Edit.ToggleVim` | Toggle Vim Emulation | `Ctrl+Alt+V` |
| `View.SplitEditorHorizontal` / `Vertical` / `Unsplit` | Split pane management | `Ctrl+E, H` / `Ctrl+E, V` / `Ctrl+E, U` |
| `View.ToggleMenu` / `Toolbar` / `StatusBar` | Chrome visibility toggles | `Ctrl+Alt+M` / `Ctrl+Alt+T` / `Ctrl+Alt+S` |
| `View.ToggleSidebar` / `ToggleBottomPanel` | Toggle explorer / bottom pane | `Ctrl+B` / `Ctrl+J` |
| `View.ToggleZenMode` | Toggle Zen Mode | `Ctrl+K, Z` |
| `Debug.Start` / `Stop` | Start/Continue / Stop Debugging | `F5` / `Shift+F5` |
| `Debug.StepOver` / `StepInto` / `StepOut` | Step execution controls | `F10` / `F11` / `Shift+F11` |
| `Build.HotReload` | Hot Reload | `F4` |
| `Build.DeployToHardware` | Deploy to Hardware | `F6` |
| `Tools.HardwareConfig` | Hardware Debug Configuration | `Ctrl+Shift+D` |
| `Collab.Host` / `Join` / `Disconnect` | Host, join, or leave CRDT session | Menu (`Collab`) |
| `Help.Open` / `WorkspaceTour` / `Shortcuts` | Open context-aware Help Center / Tour / Shortcuts | `F1` / Menu (`Help`) |

Inside the IDE, press `F1` (or click `?` in the toolbar and dialogs) to open the searchable, illustrated **Help Center** directly to the active feature, or browse [the documentation](README.md#documentation).

Custom keybindings persist in `%APPDATA%/SpanCoder/keybindings.json` (or the file path set in `SPANCODER_KEYBINDINGS_PATH`) via `SettingsWindow`.

---

## 3. Search Everywhere & Find/Replace (`CommandPalette`)

Press `Ctrl+Shift+P` to open `CommandPalette` at the top center of the shell:

- **Tabs**: Switch across `All`, `Files`, `Actions`, `Symbols` (`@` prefix), and `Find`.
- **Workspace Indexing**: Indexes workspace paths in the background for fast prefix and substring filtering.
- **Project-Wide & In-File Find/Replace**: Use `Ctrl+F` / `Ctrl+H` for the in-editor `FindReplaceOverlay` (with **Match Case `Aa`**, **Whole Word `ab`**, and **Regex `.*`** toggles), `Ctrl+Shift+F` (`FindReplaceFilesWindow`) to inspect grouped match results in `FindResultsPanel`, or `Ctrl+Shift+H` to apply non-blocking batch replacements across workspace files.

---

## 4. Solutions, Projects, NuGet, and Build/Hot Reload

- **Solution Explorer (`SidebarFileTree`)**: Loads `.sln`, `.slnx`, and `.csproj` structures and resolves default C# namespaces relative to project roots.
- **NuGet Package Manager (`NuGetManagerWindow` / `NuGetApiClient`)**: Search NuGet packages and add or inspect package references without leaving the IDE.
- **Live Output & Profiler**: Monitor build stdout/stderr and real-time CPU (%) and Working Set RAM charts (`PerformanceGraphsControl`) in the bottom panel (`Ctrl+J`).

---

## 5. LSP Diagnostics, ErrorLens, and CodeLens

- **Language Server Client (`LspClient`)**: Launches external language servers (`clangd` for C/C++, `jdtls` for Java, `csharp-ls` for C#, or mock LSP via `SpanCoder.Engine --mock-lsp`) over stdio JSON-RPC 2.0. Synchronizes incremental document edits (`textDocument/didOpen`, `didChange`) and handles completions, hover tooltips, folding ranges, and go-to-definition.
- **ErrorLens Inline Feedback**: Displays full diagnostic messages inline at the end of affected source lines alongside gutter squiggles.
- **C# CodeLens**: Computes whole-word reference counts across the active buffer above classes, structs, interfaces, enums, and methods.

---

## 6. Interactive Debugging (DAP & `launch.json`)

Create `.spancoder/launch.json` in your workspace root to configure `coreclr`, `python`, or attached debug adapters:

```json
{
  "version": "0.2.0",
  "configurations": [
    {
      "name": ".NET Core Launch (Console)",
      "type": "coreclr",
      "request": "launch",
      "program": "${workspaceFolder}/bin/Debug/net10.0/MyApp.dll",
      "cwd": "${workspaceFolder}",
      "stopAtEntry": false
    }
  ]
}
```

Click in the editor gutter to toggle breakpoints (with right-click condition/hit-count configuration), press `F5` to launch/continue, inspect Threads/Call Stack/Variables in the Debug sidebar, and hover identifiers while paused to evaluate expressions. You can also test debugger workflows without external binaries via `SpanCoder.Engine --mock-dap`.

---

## 7. Embedded PTY Terminal & Git Tooling

- **Embedded Terminal (`TerminalControl` / `PtyHost`)**: Spawns native interactive shells inside the bottom pane using ConPTY on Windows (`DeleteProcThreadAttributeList` + `ClosePseudoConsole` cleanup) or `/dev/ptmx` on Linux/macOS.
- **Git Integration (`GitDiffControl` / `GitVersionProvider`)**: Shows added/modified/deleted markers in the gutter, inline Git blame at the cursor line, side-by-side diffs, branch management, staging, and commits.

---

## 8. Settings (`SettingsManager`) & Vim Mode

Open Settings with `Ctrl+,` (stored at `%APPDATA%/SpanCoder/settings.json` or `SPANCODER_SETTINGS_PATH`). Built-in settings keys:

| Key | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `editor.fontSize` | `integer` | `14` | Editor canvas font size |
| `editor.fontFamily` | `string` | `Consolas` | Editor monospace font family |
| `editor.tabSize` | `integer` | `4` | Tab display and indentation width |
| `editor.vimEnabled` | `boolean` | `false` | Enables Normal/Insert modal Vim navigation (`h/j/k/l`, `w/b`, `x`, `dd`, `o`) |
| `editor.formatOnSave` | `boolean` | `false` | Runs active formatter extension on `Ctrl+S` |
| `workbench.theme` | `string` | `Dark` | Workbench color theme (`Dark` / `Light`, applied live) |
| `workbench.statusBarVisible` | `boolean` | `true` | Shows or hides the bottom status bar (applied live; displays Git branch, file path/caret, `UTF-8`, and language mode) |
| `liveUnitTesting.enabled` | `boolean` | `true` | Toggles live test and coverage updates (`CoberturaParser`) |
| `ai.provider` | `string` | `OpenAI` | Active chat provider (`OpenAI`, `Gemini`, `Ollama`) |
| `ai.openai.apikey` / `model` | `string` | `""` / `gpt-4o` | OpenAI credentials and model |
| `ai.gemini.apikey` / `model` | `string` | `""` / `gemini-1.5-pro` | Gemini credentials and model |
| `ai.ollama.apikey` / `model` | `string` | `""` / `qwen2.5-coder:7b` | Local Ollama endpoint key and chat model |

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
