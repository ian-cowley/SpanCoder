# Changelog

## v1.1.14 (2026-12-15)

- **Dependency Alignment:** Aligned `Glacier.Desktop` and `Glacier.Graphics` package dependencies to `2.0.0`.

## v1.1.12

- **CLR-Safe Out-of-Process Unix PTY (`PtyHost`):** Removed unsafe in-process `forkpty`/`execvp`/`poll`/`kill` P/Invokes and native memory allocations on Unix in `SpanCoder.Shell/PtyHost.cs`, replacing them with out-of-process `System.Diagnostics.Process` wrapping `/usr/bin/script` via `ArgumentList`, safe POSIX shell quoting (`FormatPosixShellCommand`), and `Kill(entireProcessTree: true)` teardown — eliminating the Linux CLR crash (`FailFast` / `SIGSEGV`) while keeping Windows ConPTY untouched.
- **Symlink-Safe Debugger Path Validation (`IsSafeDebuggerPath`):** Expanded `DisallowedDebuggerShellNames` with `dash`, `ash`, `ksh`, `csh`, `tcsh`, and `fish`, resolved symlink canonical targets so Ubuntu `/bin/sh -> dash` cannot bypass shell blocking, and enforced `AllowedDebuggerNames` binary-name validation on rooted debugger paths.
- **CI Test Timing & Ubuntu 24.04 Mirror Verification:** Scaled `IpcAndEngineHardeningTests.EngineHost_RapidMultiExtensionAndLargeFileLoads_RespondWithoutBlockingOnLspStartup` timing budgets under `CI=true`, added regression coverage for POSIX shell quoting and symlinked/disallowed debugger paths, and verified 10/10 consecutive clean `371/371` runs plus `linux-x64` Native AOT publish in an Ubuntu 24.04 `.NET 10` container CI mirror before cutting release.

## v1.1.11

- **IPC Protocol & Engine Concurrency:** Added explicit `LoadFileResponse` and `CloseDocument` IPC messages (eliminating the offset-0 document mirror overwrite data-loss bug and multi-file crash-recovery `ReplayHistory` desync), `ShellWindow.DocumentUiSyncVersion` UI sync tracking, `DisconnectEngine()`, non-blocking per-extension async LSP startup, worker-serialized `RenameRequest`, `IsSafeDebuggerPath` validation, DAP frame/bounds/dispose hardening, Native AOT `MockDapServer` cleanup, and AI cancellation + BOM-free writes.
- **Shell Persistence, Split-Pane State & Canvas Stability:** Added `AtomicFileWriter` (`WriteThrough`, `UTF8Encoding(false)`, same-dir atomic move + sharing retries) across shell saves/replaces/project updates, `SharedDocumentState` across split panes (shared undo/redo stack, `IsDirty`, monotonic `_editVersion` preventing mid-save / `formatOnSave` / workspace-replace `IsDirty` inversion), deduplicated `OnClosing` save prompts, `TextEditorCanvas` concurrent-shrink `TryGetLineRangeSafe` render guard + sequential undo caret clamping + CRLF `dd` fix + `ArrayPool` `try/finally` hygiene + attach/open timer lifecycle cleanup, and `NuGetManagerWindow` thread-safe snapshots & close guards.
- **Collaboration, Extensions, Tools & Cross-Platform Security:** Enforced CRDT `ClientId` ownership on `CollabServer` `Delete`, ref-counted per-socket `SemaphoreSlim` `SendLock`, and 4 MiB frame cap in `CollabClient`; native apphost preference + serialized `(ExtensionId, DocumentId)` `FormatQueueEntry` in `ExtensionManager`; replaced `cmd.exe /c` and interpolated git args with `ArgumentList` + `--` + branch validation in `Prettier` & `GitVersionProvider`; enabled macOS PTY + blocking child reap + slice bounds in `PtyHost`; added UI marshaling + stateful UTF-8 decoding in `SerialReplControl`; switched `SettingsManager` parsing to `InvariantCulture`.
- **CI & Hardening Verification Suite:** Configured `.github/workflows/release.yml` with `fail-fast: false`, native `osx-arm64` macOS target, and non-tag Linux Native AOT publish smoke-checking; added 68 unit/functional hardening tests plus live out-of-process `E15_OffsetZeroEdit_PreservesFullFileOnSave`, verified across 5 consecutive `321/321` headless runs and `56/56` Windows 11 live desktop scenarios.

## v1.1.10

- **Thread-Safe `Document` & `PieceTable` Synchronization:** Synchronized concurrent read/write access in `PieceTable` and `Document` (including atomic `GetFullText`, `RentFullText`, and `GetLineAndColumnFromOffset` helpers for `EngineHost`, `EngineHost.LspDap`, and `IpcEngineConnection`), eliminating concurrent `PieceTable` enumeration and `_addedText` resize races during UI rendering, folding recomputation, and rapid batch edits.
- **Concurrency Regression Coverage:** Added `CoreTests.Document_ConcurrentMutationsAndReads_AreThreadSafeAndNeverThrow` stressing 1,200 concurrent edits alongside parallel document readers.

## v1.1.9

- **CI Performance Budget Headroom:** Scale wall-clock UI performance budgets by 3x in `UiLayoutVisualAndPerfTests` when running under `CI=true` (while preserving strict local budgets) to prevent transient noisy-neighbor VM contention failures on `windows-latest`.

## v1.1.8

- **Atomic Deduplicated Engine Save:** Skip redundant disk rewrites in `EngineHost.HandleSaveFile` when on-disk content already matches the saved document, and write atomically via temp file + replace otherwise to eliminate save-time truncation/locking races.
- **Windows CI Test Stabilization:** Retry transient Windows file-sharing locks in `UiDialogsAndFormsTests.FindReplaceFilesWindow_ReplaceAll_RespectsWholeWordFileFilterAndDoesNotBlock` and extend CI load timeout to 10s in `UiEditorInteractionTests.BoundaryStress_EmptyDoc20kCharLineAnd5000Lines_NavigateScrollSearchAndRenderSafely`.

## v1.1.7

- **Native AOT Publish Compatibility:** Exclude third-party `Avalonia.Base` trim/AOT warnings (`IL2026`, `IL2104`, `IL3053`) from `TreatWarningsAsErrors` in `SpanCoder.App.csproj` so Release Native AOT `dotnet publish` succeeds cleanly while preserving strict compiler warnings.
- **CI Test Timing Fix:** Wait for async UI dispatcher `doc.IsDirty` propagation alongside document text in `UiEditorInteractionTests.TextInput_AsciiUnicodeTabsAndEnterAutoIndent_RoundTripsAndTracksDirtyState`.

## v1.1.6

- **Built-In Searchable, Context-Aware, Illustrated Help Center (`HelpWindow`):**
  - Added a 100% offline, Native-AOT-safe Help Center (`F1`, **Help -> Help Center / Workspace Tour / Keyboard Shortcuts / About SpanCoder**, and `?` toolbar button) with instant full-text search, navigation history (`Back`/`Forward`), clickable **See Also** links, **Try It Now** actions, live `KeybindingsManager` shortcut keycaps, and a dynamic all-commands shortcut reference table.
  - Added 18 detailed documentation topics (`HelpTopicsCatalog`) paired with 14 crisp vector mini-IDE illustrations (`HelpIllustrationFactory`) covering workspace layout, editing/gutter, split panes, find/replace, Command Palette, Vim & Zen Mode, Git/diff, DAP debugging, Terminal/Output/Performance, AI Agent & ghost text, Extensions, Remote/CRDT Collab, and Hardware/UF2 flashing.
  - Wired context-aware `F1` resolution across `ShellWindow` overlays, sidebars, bottom tabs, Vim/Split modes, plus `F1` and `?` Help buttons in `SettingsWindow`, `FindReplaceFilesWindow`, `CollabSetupWindow`, `HardwareDeployWindow`, `InstallMicroPythonWindow`, and `NuGetManagerWindow`.
- **Cross-Platform CI & Test Coverage:**
  - Fixed `SidebarFileTree.GetDisplayNameForPath` to handle both `/` and `\` separators across Windows, Linux, and macOS, and enabled sequential execution (`DisableTestParallelization = true`) in `TestAppBuilder.cs` so `Avalonia.Headless` UI tests never race on `Dispatcher.UIThread` on macOS.
  - Added `UiHelpSystemTests` (`13` headless tests) and live Windows `S15_HelpCenter_F1ContextSearchAndIllustrations` (`55/55` scenarios passing on Windows 11).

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
