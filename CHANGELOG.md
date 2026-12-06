# Changelog

## v1.1.5

- **P0 Real-Desktop Stability & Cross-OS Rendering Fixes:**
  - Fixed an infinite loop in `AiChatPanel.ParseInlineMarkdown` on unclosed `*`, `_`, or `` ` `` tokens (such as `snake_case` identifiers).
  - Fixed blank editor/gutter rendering on Fedora and non-Debian Linux distributions in `TextEditorCanvas.TryLoadSystemTrueTypeFont` by adding Fedora/RHEL/Arch monospace paths, a depth-bounded `/usr/share/fonts` & `~/.local/share/fonts` scan, and `HasGlyfTable && NumGlyphs > 50` font validation before fallback.
  - Removed the global `SpanCoder.App` / `SpanCoder.Engine` process kill loop in `ShellWindow.CleanupOnWindowClosing` so closing one IDE window cleans up only its own child processes without terminating sibling SpanCoder instances.
- **UI, UX & Non-Blocking Responsiveness Polish:**
  - Fixed Line 1 top-clipping in `RenderToGlacierCanvas`, removed UTF-8 mojibake across chrome/tabs/extensions, added the `Collab` top-level menu (`Collab.Host`, `Collab.Join`, `Collab.Disconnect`), moved bottom panel tabs to `Dock.Top`, synced Activity Bar + `ToggleSidebar()` + Zen Mode prior-state restoration, and moved `html-preview.show` from `Ctrl+Shift+H` to `Ctrl+Shift+V` to avoid colliding with `Edit.ReplaceInFiles`.
  - Added per-document Undo/Redo (`Ctrl+Z` / `Ctrl+Y` / `Ctrl+Shift+Z`), `FindReplaceOverlay` `Aa` / `ab` / `.*` toggles, editor zoom (`Ctrl++` / `Ctrl+-` / `Ctrl+0` / `Ctrl+Wheel`), status bar encoding (`UTF-8`) & language mode blocks, live `workbench.statusBarVisible` / `workbench.theme` updates, inactive split-pane click focus + dirty `*` mirroring, `AiChatPanel` Clear button, and Source Control `Refresh` + unborn-HEAD unstage fallback.
  - Eliminated UI-thread blocking calls (`ReplaceWorkspaceMatchesAsync`, window close, Collab disconnect, `InstallMicroPythonWindow`, `SerialReplControl`, deferred startup PTY/workspace scan), masked `.apikey` inputs (`PasswordChar`) and widened category/vector icons in `SettingsWindow` / `FindReplaceFilesWindow` / `CollabSetupWindow`, fixed timer/event/handler leaks, and buffered split ANSI escapes in `TerminalControl`.
- **UI Automation & Cross-OS Testing:**
  - Added UIA3 `AutomationProperties.AutomationId` and `ControlAutomationPeer` hooks across `SpanCoder.Shell`.
  - Added 5 Avalonia Headless UI test suites (`94` UI tests in `SpanCoder.Tests`) and non-headless desktop UI test runners in `tools/SpanCoder.LiveUiRunner/` (54 Windows 11 UIA3/`SendInput` scenarios + 32 Linux Mutter/Xwayland `libX11`/`libXtst` scenarios).

## v1.1.4

- Aligned `Glacier.Desktop` package dependency to `1.2.5`.

## v1.1.3

- Aligned `Glacier.Desktop` package dependency to `1.2.4`.

## v1.1.2

- **Secret Protection Hardening (`DpapiHelper`):** Removed legacy V1 deterministic-key / static-IV CBC fallback (fail-closed on unauthenticated V1/raw blobs); upgraded AES-256-GCM fallback to `"SPN\x03"` with header magic bound as AAD (preserving read-only `"SPN\x02"` compatibility); added atomic `0600` (`FileStreamOptions` + `File.Move(..., overwrite: false)` with race re-read) `local.key` creation and corrupt keyfile rejection; zeroized plaintext and unmanaged DPAPI buffers in `finally`.
- **Extension IPC & CRDT Collab Hardening (`ExtensionManager` & `CollabServer`):** Switched extension tokens to 256-bit `RandomNumberGenerator.GetBytes(32)` verified via SHA-256 + `FixedTimeEquals` with bounded/expiring pending tokens and zero token logging; added `CollabServer.MaxConcurrentClients = 64` connection gate, bounded handshake writes, CRDT `Position`/`Clock`/`ClientId` validation, and server-side `ClientId` binding.
- **Subprocess Argument Isolation:** Migrated `SidebarFileTree`, `NuGetManagerWindow`, `ExtensionManager`, and `ShellWindow.RunHardwareDeploymentCommand` from interpolated `ProcessStartInfo.Arguments` / `cmd.exe /c` to validated `ArgumentList` invocations.

## v1.1.0

- **100% Pure C# .NET 10 Architecture**: Removed legacy Python extension host and Python subprocess spawning across all plugins and shell surfaces.
- **Hardware-Safe UF2 Bootloader Firmware Flasher**: Added full 512-byte UF2 block magic, sequence, and payload validation before writing to bootloader mass-storage volumes.
- **Hardened ConPTY Lifecycle & Identifier CodeLens**: Added deterministic Windows pseudo-console cleanup (`DeleteProcThreadAttributeList`, `ClosePseudoConsole` ordering) and whole-word C# identifier reference counting.
- **Upgraded Glacier Ecosystem Dependencies**: Updated `Glacier.Grep`, `Glacier.Graphics`, and `Glacier.Windowing` to `1.1.0` with `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.

## v1.0.2

- **Ambient Pluggable Logging (`SpanCoderDiagnostics`)**: Replaced raw `Console.*` logging with `IGlacierLogger` implementations so engine IPC standard streams stay uncorrupted.
- **`EngineHost` Modularization**: Split `EngineHost` into partial classes alongside `EngineHost.LspDap.cs`.
- **In-Process Roslyn Analysis**: Moved code analysis in-process to eliminate subprocess startup overhead.
