# Remote Engine, CRDT Collaboration & Hardware Tooling

This chapter covers headless remote execution, sequence CRDT live collaboration, Serial REPL, UF2 flashing, and silicon GDB debugging in `SpanCoder`.

## 1. Remote Development Engine (`--listen` / `--connect`)

Run `SpanCoder.Engine` headless on a Linux VM, container, or WSL host while driving the Avalonia `SpanCoder.App` UI locally.

### Starting the Remote Engine

```bash
export SPANCODER_IPC_TOKEN="replace-with-strong-token"
./SpanCoder.Engine --listen --port 5001 [--bind 127.0.0.1] [--token <token>]
```

- `--listen` / `-l`: Starts the TCP listener instead of connecting outward to a UI-owned port.
- `--port` / `-p <port>`: TCP port to listen on (or connect to in spawned mode).
- `--bind <ip>`: Interface address to bind (defaults to `127.0.0.1` loopback; tunnel remote hosts over SSH).
- `--token <token>` (or `SPANCODER_IPC_TOKEN`): Shared secret hashed with SHA-256 and verified in constant time (`CryptographicOperations.FixedTimeEquals`) during the `AuthHandshake` frame (2-second timeout). If omitted in `--listen` mode, the engine generates a 32-byte random hex token automatically.

Diagnostic mock modes on `SpanCoder.Engine`:
- `--mock-lsp`: Runs `MockLspServer` over stdio.
- `--mock-dap`: Runs `MockDapServer` over stdio.
- `--mock-silicon-dap`: Runs `MockSiliconDapServer` simulating Cortex-M registers (`pc`, `sp`, `lr`, `r0-r3`).

### Connecting the Local UI Client

```bash
export SPANCODER_IPC_TOKEN="replace-with-strong-token"
dotnet run --project src/SpanCoder.App/SpanCoder.App.csproj -- \
  --connect 127.0.0.1:5001 \
  --map-path "C:\local\workspace=/remote/workspace" \
  [--token <token>]
```

`RemotePathMapper` rewrites path separators and prefixes dynamically in both directions (`ToRemote` / `ToLocal`) as well as inside debugger stack trace frames (`TranslateFrame`).

---

## 2. Real-Time CRDT Collaboration (`Collab`)

Multiple developers can co-edit the same buffer concurrently over WebSockets backed by `CrdtDocument` (`CollabServer`, `CollabClient`, `CollabSetupWindow`):

1. **Host**: Open **Collab -> Host Collaboration Session**, set your username, listening port (default `5080`), and token, then click **Host**.
2. **Join**: Open **Collab -> Join Collaboration Session**, enter your username, host `IP:Port` (default `127.0.0.1:5080`), and token, then click **Join**.
3. **Editing & Presence**: `CrdtDocument` assigns fractional-index integer coordinate arrays (`Base = 10000` with site suffixes) so concurrent insertions and deletions converge identically without central locking. Remote carets and selections display with per-user labels.
4. **Disconnect**: Leave or close the session at any time via **Collab -> Disconnect**.

---

## 3. Microcontroller Tooling & Silicon Debugging

### Serial REPL (`SerialReplControl`)

Connect directly to COM/TTY serial ports from the bottom panel:
- Refresh active ports, choose baud rate, and click **Connect**.
- Type interactive commands to transmit directly over serial; board output streams into the console.
- Use **Stop (`Ctrl+C`)** and **Reboot (`Ctrl+D`)** toolbar controls for MicroPython/CircuitPython sessions.

### Verified UF2 Firmware Flashing (`InstallMicroPythonWindow`)

Flash `.uf2` bootloader images onto USB drives (such as Raspberry Pi Pico `RPI-RP2` volumes):
1. Connect the device in bootloader mode (`BOOTSEL`).
2. Open **Flash UF2 Firmware** from the Serial toolbar, select the detected target volume and local `.uf2` file.
3. Click **Flash UF2** — every 512-byte UF2 block is validated against `Uf2MagicStart0` (`0x0A324655`), `Uf2MagicStart1` (`0x9E5D5157`), and `Uf2MagicEnd` (`0x0AB16F30`) before writing.

### Hardware Deploy & GDB DAP (`HardwareDeployWindow`)

Open **Tools -> Hardware Debug Configuration** (`Ctrl+Shift+D`) or trigger **Deploy to Hardware** (`F6`):
- **Board Presets**: `Raspberry Pi Pico (RP2040)`, `Raspberry Pi Pico 2 (RP2350)`, `STM32F4 Discovery`, `ESP32 DevKit`, or `Custom Target`.
- **Probe Presets**: `Raspberry Pi Debug Probe (CMSIS-DAP)`, `Segger J-Link`, `ST-Link v2 / v3`, `ESP-Prog`, or `Custom Probe`.
- **Paths & Commands**: Configure GDB path (default `gdb-multiarch`), target `.elf`, probe connection, and deploy command, saved per workspace to `spancoder_debug.json`. When no physical hardware is connected, `MockSiliconDapServer` provides simulated Cortex-M stepping, variables, and register views.

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
