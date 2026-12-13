# SpanCoder Architecture (`v1.1.12`)

`SpanCoder` splits UI presentation, text storage/AI execution, extensions, terminal PTY hosting, and language/debug servers across isolated processes communicating over binary-framed TCP sockets and stdio pipes.

## Process Topology

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028',
  'fontFamily': 'Inter, Segoe UI, sans-serif'
}}}%%
graph TD
    UI[SpanCoder.App / Avalonia Shell] <-->|Authenticated TCP IPC + Replay Ledger| Eng[SpanCoder.Engine]
    UI <-->|Authenticated Loopback TCP + SPANCODER_EXT_TOKEN| ExtMgr[ExtensionManager]
    UI -->|ConPTY on Windows / script PTY on Unix| Pty[PtyHost]
    ExtMgr --> Ext1[Languages / Prettier / HtmlPreview Processes]
    Eng <-->|Per-Extension Async LSP Channel| LSP[LSP Servers]
    Eng <-->|Symlink-Safe DAP / GDB| DAP[Debug Adapters / GDB]
    UI <-->|WebSocket CRDT| Collab[CollabServer / CollabClient]
```

## 1. Thread-Safe Text Storage & Atomic Saves (`SpanCoder.Engine`)

- **`PieceTable` & `Document` Synchronization (`_syncRoot`)**: `PieceTable` keeps the original file buffer immutable (`ReadOnlyMemory<char>`) and appends new edits into `ArrayPool<char>.Shared` chunks referenced by `Piece` spans (`Source`, `Start`, `Length`). Both `PieceTable` and `Document` synchronize concurrent reads and mutations under `_syncRoot`, providing atomic `GetFullText`, `RentFullText`, and `GetLineAndColumnFromOffset` snapshots so UI rendering, folding recomputation, and LSP updates never observe half-resized `_addedText` buffers.
- **`LineIndex`**: Resolves line slices directly as `ReadOnlySpan<char>` when contiguous inside the immutable original buffer (or rents pooled buffers under lock otherwise), and shifts line start offsets after edits using `System.Numerics.Vector<long>` SIMD lanes.
- **Atomic Deduplicated Engine Save (`EngineHost.HandleSaveFile`)**: Reads the existing on-disk file with `FileShare.ReadWrite | FileShare.Delete` and skips rewriting when disk content already matches `doc.GetFullText()`, avoiding spurious file-watcher churn. When content differs, `EngineHost` writes to a sibling temporary file and atomically swaps via `File.Move(..., overwrite: true)` (with `AtomicFileWriter` providing `WriteThrough`, BOM-free UTF-8, and sharing retries in `SpanCoder.Shell`).

## 2. Out-of-Process IPC, LSP/DAP & Crash Recovery

- **Binary Framing**: `BinaryMessageSerializer` frames packets with a fixed 13-byte header and validates frame bounds (`MaxIpcMessageBytes = 100 MB`, `MaxAuthFrameBytes = 4096`).
- **Authenticated Handshake**: Local spawned engines and remote `--listen` engines exchange a `MessageTypes.AuthHandshake` frame carrying a shared token (`SPANCODER_IPC_TOKEN` or `--token`), verified with SHA-256 and `CryptographicOperations.FixedTimeEquals` within `2000 ms`.
- **Edit Replay Ledger & Explicit Document Lifecycle (`IpcEngineConnection`)**: `IpcEngineConnection` maintains local mirrors, `LoadFileResponse` / `CloseDocument` synchronization, `ShellWindow.DocumentUiSyncVersion` tracking, and an append-only edit history (`DocumentState.EditHistory`) plus `RemotePathMapper` prefix/separator translation. If `SpanCoder.Engine` exits unexpectedly, a new engine spawns and replays recorded edits without offset-0 overwrite drift.
- **Non-Blocking LSP & Symlink-Safe Debugger Validation (`EngineHost.LspDap`)**: `LspExtensionSlot` queues per-extension LSP startup and requests asynchronously without blocking the engine dispatch loop, while `RenameRequest` runs serialized on a worker. Before launching DAP/GDB, `IsSafeDebuggerPath` rejects shell metacharacters, blocks shell names (`sh`, `bash`, `dash`, `ash`, `ksh`, `csh`, `tcsh`, `fish`, etc.) across resolved symlink canonical targets (preventing `/bin/sh -> dash` bypasses), and enforces `AllowedDebuggerNames` on rooted paths.

## 3. Compile-Time Command Routing, Native AOT & Terminal Hosting (`SpanCoder.Shell`)

- **`CommandGenerator` & Native AOT Trim Compatibility (`SpanCoder.App.csproj`)**: Scans `[Command]`, `[MenuItem]`, `[SpanCoderPlugin]`, `[CustomPanel]`, `[Setting]`, and `[StatusBarItem]` attributes at compile time to generate reflection-free dispatchers. `SpanCoder.App.csproj` enables `PublishAot=true`, `IsTrimmable=true`, and `TreatWarningsAsErrors=true`, excluding third-party `Avalonia.Base` trim warnings (`IL2026`, `IL2104`, `IL3053`) so Release Native AOT builds pass cleanly on `win-x64`, `linux-x64`, and `osx-arm64`.
- **CLR-Safe Out-of-Process Unix PTY & Windows ConPTY (`PtyHost`)**: On Windows, `PtyHost` hosts native ConPTY pipes (`CreatePseudoConsole` / `ClosePseudoConsole` / `DeleteProcThreadAttributeList` with `SafeFileHandle` ownership). On Linux and macOS, `PtyHost` avoids unsafe in-process `fork()`/`forkpty()` inside the .NET CLR by launching `/usr/bin/script` out-of-process via `ProcessStartInfo.ArgumentList` (with `FormatPosixShellCommand` POSIX quoting on Linux) and tears down child trees with `Kill(entireProcessTree: true)`.
- **Custom Text Rendering & Split Panes (`TextEditorCanvas` & `SharedDocumentState`)**: Renders stationary overlay gutters, folded line mappings, ErrorLens/CodeLens/Git blame adornments, and shared undo/redo + `IsDirty` state across split `EditorPane` instances.

## 4. Extension Isolation, Sequence CRDT & Secret Storage (`DpapiHelper`)

- **Extensions (`ExtensionManager`)**: Launches out-of-process plugins (`Languages`, `Prettier`, `HtmlPreview`) via `--port <port>` and 256-bit `SPANCODER_EXT_TOKEN` (SHA-256 + `FixedTimeEquals`), serializes formatting per `(ExtensionId, DocumentId)`, and enforces a `3s` timeout guard.
- **CRDT Convergence (`CrdtDocument` / `CollabServer`)**: Uses variable-depth integer coordinate arrays (`Base = 10000`, SHA-256 client ID suffix, Lamport clock), server-bound `ClientId` ownership checks, a `MaxConcurrentClients = 64` cap, and 4 MiB frame limits.
- **Secret Protection (`DpapiHelper`)**: Encrypts secrets on Windows with DPAPI (`CryptProtectData` with `CRYPTPROTECT_UI_FORBIDDEN`) and falls back on Linux/macOS to AES-256-GCM V3 (`"SPN\x03"` magic header bound as AAD) backed by an atomically created `0600` `local.key`. Decryption preserves read-only compatibility for `"SPN\x02"`, fails closed on unauthenticated V1/raw blobs, and zeroizes plaintext and unmanaged DPAPI buffers in `finally`.
