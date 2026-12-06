# SpanCoder AI Agent & Extensions Guide

This chapter covers the embedded AI chat/tool agent, encrypted credential storage, local Ollama ghost text, and out-of-process `ExtensionManager` plugins.

## 1. Embedded AI Agent (`AiAgentCoordinator` & `AiToolsRegistry`)

All LLM API calls and tool executions run asynchronously inside `SpanCoder.Engine` so the Avalonia UI remains responsive (`AiChatPanel` in the sidebar).

### Supported Providers & Encrypted API Keys (`DpapiHelper`)

Configure `ai.provider` (`OpenAI`, `Gemini`, or `Ollama`), model name, and masked API key (`PasswordChar`) in **File -> Settings** (`Ctrl+,`), and use the **Clear** button in `AiChatPanel` to reset the conversation:

- **Windows**: Keys are encrypted using Windows DPAPI (`CryptProtectData` with `CRYPTPROTECT_UI_FORBIDDEN`) before saving to `settings.json`.
- **Linux / macOS / WSL**: Falls back to AES encryption with a random IV and magic header in `DpapiHelper`.
- **Ollama**: Runs locally on port `11434` and does not require a cloud API key.

### Agent Tooling & Safety Boundaries

`AiToolsRegistry` exposes 7 workspace-scoped tools to the model:

| Tool | Purpose | Safeguards |
| :--- | :--- | :--- |
| `read_file` | Read full file or line range (`startLine`..`endLine`) | Canonical workspace root boundary check + null-byte binary detection |
| `write_file` | Create or overwrite workspace text files | Rejects paths resolving outside workspace root |
| `edit_file_replace` | Exact unique block replacement | Workspace boundary check + binary guard |
| `list_workspace_files` | List workspace paths (skips `bin`, `obj`, `.git`, `.vs`) | Scoped to canonical workspace root |
| `search_grep` | Regex search across workspace text files | Workspace boundary check |
| `execute_terminal_command` | Run a workspace shell command | Interactive Approve/Reject gate when YOLO Mode is off; rejects chained shell metacharacters (`;`, `|`, `&`, `$(`, backticks, `iex`, encoded flags, nested shells) |
| `run_build_and_test` | Compile solution and run test suite | Executed inside workspace directory |

Outputs are truncated safely (`MaxOutputChars = 256 * 1024`) and sensitive environment variable names (`KEY`, `TOKEN`, `SECRET`, `PASSWORD`, `CREDENTIAL`, `PASSPHRASE`) are filtered. Tool log boxes collapse automatically on completion and can be expanded in `AiChatPanel`.

## 2. Local Offline Ghost Text (Ollama FIM)

On startup, SpanCoder probes local Ollama (`http://localhost:11434`). When enabled and `qwen2.5-coder:1.5b` (or your configured model) is available—pulling `qwen2.5-coder:1.5b` automatically in the background if missing—pausing typing sends Fill-in-the-Middle prefix/suffix context around the caret and renders faded gray inline suggestions (`#707070`).

- Press `Tab` to accept and insert the completion.
- Press `Esc` or continue typing to dismiss it.

## 3. Out-of-Process Extension Host (`ExtensionManager`)

`ExtensionManager` scans `<AppBase>/plugins/<plugin-dir>/plugin.json`, spawns each `.dll` (via `dotnet "<entryPoint>" --port <port>`) or native executable in its own process, passes a unique per-session `SPANCODER_EXT_TOKEN` environment variable, and authenticates socket connections back to `SpanCoder.App`.

### `plugin.json` Manifest Schema

All fields sit at the JSON root matching the C# `ExtensionManifest` loader:

```json
{
  "id": "example-extension",
  "displayName": "Example Extension",
  "version": "1.0.0",
  "entryPoint": "ExampleExtension.dll",
  "languages": [
    {
      "extension": ".py",
      "lineComment": "#",
      "keywords": ["def", "class", "return"],
      "types": ["int", "str", "list"]
    }
  ],
  "formatters": [".js", ".json", ".css"],
  "commands": [
    {
      "id": "example.run",
      "displayName": "Run Example",
      "category": "Tools",
      "defaultShortcut": "Ctrl+Shift+E"
    }
  ],
  "menuItems": [
    {
      "commandId": "example.run",
      "menuPath": "Tools/Run Example",
      "orderPriority": 50
    }
  ],
  "panels": [
    {
      "id": "example-panel",
      "title": "Example Panel"
    }
  ],
  "toolbarItems": [
    {
      "commandId": "example.run",
      "displayName": "Example",
      "orderPriority": 200
    }
  ],
  "settings": [
    {
      "id": "example-extension.enabled",
      "displayName": "Enable Example",
      "type": "boolean",
      "defaultValue": "true"
    }
  ],
  "statusBarItems": [
    {
      "id": "example-status",
      "text": "Example: Ready",
      "tooltip": "Example status",
      "alignment": 1,
      "orderPriority": 200
    }
  ]
}
```

Extensions can be inspected, installed, uninstalled, and configured dynamically from the Extensions tab; setting changes sync immediately to `settings.json` and active plugin processes (`SettingChanged`).

### Bundled Extensions

1. **`SpanCoder.Extensions.Languages` (`languages-extension`)**: Registers syntax rules (`keywords`, `types`, `lineComment`, `blockCommentStart`/`End`) for `.py`, `.cpp`, `.rs`, `.go`, `.c`, `.cc`, `.h`, `.hpp`, and `.java`, plus the `languages.cargoBuild` command, status bar item (`languages-status`), and `languages-extension.enableFormatting` setting.
2. **`SpanCoder.Extensions.Prettier` (`prettier-extension`)**: Registers `.js`, `.json`, and `.css` document formatting (`prettier.format` command and `prettier-extension.prettierPath` setting) over a 3-second TCP timeout guard, invoking `npx prettier` when available or a built-in brace indenter fallback. Trigger manually (`Alt+Shift+F`) or enable `editor.formatOnSave`.
3. **`SpanCoder.Extensions.HtmlPreview` (`html-preview`)**: Registers the `html-preview.show` command (`Ctrl+Shift+V` / `View -> Show HTML Preview`), `html-preview-panel` workspace pane, and toolbar button to live-render the active HTML buffer as you type.

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
