# Changelog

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
