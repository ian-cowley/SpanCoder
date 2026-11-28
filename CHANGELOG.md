# Changelog

## v1.1.0

- **100% Pure C# .NET 10 Architecture**: Removed legacy Python extension host and Python subprocess spawning across all plugins and shell surfaces.
- **Hardware-Safe UF2 Bootloader Firmware Flasher**: Added full 512-byte UF2 block magic, sequence, and payload validation before writing to bootloader mass-storage volumes.
- **Hardened ConPTY Lifecycle & Identifier CodeLens**: Added deterministic Windows pseudo-console cleanup (`DeleteProcThreadAttributeList`, `ClosePseudoConsole` ordering) and whole-word C# identifier reference counting.
- **Upgraded Glacier Ecosystem Dependencies**: Updated `Glacier.Grep`, `Glacier.Graphics`, and `Glacier.Windowing` to `1.1.0` with `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.

## v1.0.2

- **Ambient Pluggable Logging (`SpanCoderDiagnostics`)**: Replaced raw `Console.*` logging with `IGlacierLogger` implementations so engine IPC standard streams stay uncorrupted.
- **`EngineHost` Modularization**: Split `EngineHost` into partial classes alongside `EngineHost.LspDap.cs`.
- **In-Process Roslyn Analysis**: Moved code analysis in-process to eliminate subprocess startup overhead.
