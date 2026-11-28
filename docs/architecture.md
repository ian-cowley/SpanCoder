# SpanCoder Architecture

`SpanCoder` splits UI presentation, text storage/AI execution, extensions, and language/debug servers across isolated processes communicating over binary-framed TCP sockets and stdio pipes.

## Process Topology

```mermaid
graph TD
    UI[SpanCoder.App / Avalonia Shell] <-->|Authenticated TCP IPC + Replay Ledger| Eng[SpanCoder.Engine]
    UI <-->|Authenticated Loopback TCP + SPANCODER_EXT_TOKEN| ExtMgr[ExtensionManager]
    ExtMgr --> Ext1[Languages / Prettier / HtmlPreview Processes]
    Eng <-->|Stdio JSON-RPC 2.0| LSP[LSP Servers]
    Eng <-->|Stdio DAP| DAP[Debug Adapters / GDB]
    UI <-->|WebSocket CRDT| Collab[CollabServer / CollabClient]
```

## 1. Text Storage & SIMD Line Index (`SpanCoder.Engine`)

- **`PieceTable`**: Keeps the original loaded file buffer immutable (`ReadOnlyMemory<char>`) and appends new edits into `ArrayPool<char>.Shared` chunks referenced by compact `Piece` spans (`Source`, `Start`, `Length`). Coalesces contiguous sequential appends and returns pooled buffers on disposal.
- **`Document` & `LineIndex`**: Resolves line slices directly as `ReadOnlySpan<char>` whenever a line lies inside a single piece, and shifts line start offsets after edits using `System.Numerics.Vector<long>` SIMD lanes rather than scalar loops.

## 2. Out-of-Process IPC, Auth & Crash Recovery (`IpcEngineConnection`)

- **Binary Framing**: `BinaryMessageSerializer` frames packets with a fixed 13-byte header and validates frame bounds (`MaxIpcMessageBytes = 100 MB`, `MaxAuthFrameBytes = 4096`).
- **Authenticated Handshake**: Both local spawned engines and remote `--listen` engines exchange a `MessageTypes.AuthHandshake` frame carrying a shared token (`SPANCODER_IPC_TOKEN` or `--token`), verified with SHA-256 and `CryptographicOperations.FixedTimeEquals` within `2000 ms`.
- **Edit Replay Ledger**: `IpcEngineConnection` maintains local document mirrors and an append-only edit history (`DocumentState.EditHistory`) plus `RemotePathMapper` prefix/separator translation. If `SpanCoder.Engine` terminates unexpectedly, a new engine process spawns and replays the recorded edits transparently.

## 3. Compile-Time Command Routing & Avalonia Shell (`SpanCoder.Shell`)

- **`CommandGenerator` (`SpanCoder.Contracts` + Source Generator)**: Scans `[Command]`, `[MenuItem]`, `[SpanCoderPlugin]`, `[CustomPanel]`, `[Setting]`, and `[StatusBarItem]` attributes at compile time to generate zero-reflection Native AOT-safe dispatchers.
- **Custom Text Rendering (`TextEditorCanvas`)**: Uses Avalonia/Skia drawing pipelines with stationary overlay gutters, folded line mapping, ErrorLens/CodeLens/Git blame inline adornments, and caret visibility tracking across split `EditorPane` instances.

## 4. Extension Isolation & Sequence CRDT

- **Extensions (`ExtensionManager`)**: Launches out-of-process plugins via `--port <port>` and `SPANCODER_EXT_TOKEN`, registering commands, menus, custom HTML preview panels, formatters (`3s` timeout guard), and settings descriptors without sharing memory with the UI process.
- **CRDT Convergence (`CrdtDocument`)**: Generates variable-depth integer coordinate arrays between neighboring non-deleted characters (`Base = 10000`, deterministic site suffix from SHA-256 client ID, logical Lamport clock) so concurrent remote edits merge deterministically.

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
