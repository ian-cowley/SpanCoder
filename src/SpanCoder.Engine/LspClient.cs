using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Engine
{
    public readonly struct LspContentChange
    {
        public int StartLine { get; }
        public int StartCharacter { get; }
        public int EndLine { get; }
        public int EndCharacter { get; }
        public string NewText { get; }

        public LspContentChange(int startLine, int startCharacter, int endLine, int endCharacter, string newText)
        {
            StartLine = startLine;
            StartCharacter = startCharacter;
            EndLine = endLine;
            EndCharacter = endCharacter;
            NewText = newText ?? "";
        }
    }

    public class LspClient : IDisposable
    {
        private static readonly ConcurrentDictionary<string, bool> _commandOnPathCache = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private Process? _process;
        private readonly string _workspacePath;
        private readonly Action<string, DiagnosticItem[]> _onDiagnostics;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _writeLock = new object();
        private readonly object _lifecycleLock = new object();
        private volatile bool _disposed;
        private int _nextRequestId = 1;
        private int _initializeRequestId;
        private int _textDocumentSyncKind = 1; // 1 = Full, 2 = Incremental
        private readonly TaskCompletionSource<bool> _initializedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pendingRequests = new();
        private readonly ConcurrentDictionary<string, int> _documentVersions = new(StringComparer.OrdinalIgnoreCase);

        public bool SupportsIncrementalSync
        {
            get
            {
                if (!_initializedTcs.Task.IsCompleted)
                {
                    _initializedTcs.Task.Wait(250);
                }
                return Volatile.Read(ref _textDocumentSyncKind) == 2;
            }
        }

        public async Task<bool> GetSupportsIncrementalSyncAsync(CancellationToken cancellationToken = default)
        {
            if (!_initializedTcs.Task.IsCompleted)
            {
                try
                {
                    await _initializedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
            return Volatile.Read(ref _textDocumentSyncKind) == 2;
        }

        private void Log(string message)
        {
            SpanCoder.Contracts.LogHelper.Log($"[LspClient] {message}");
        }

        public LspClient(string workspacePath, Action<string, DiagnosticItem[]> onDiagnostics)
        {
            _workspacePath = workspacePath;
            _onDiagnostics = onDiagnostics;
            Log("LspClient initialized.");
        }

        public static bool IsCommandOnPath(string cmd)
        {
            if (string.IsNullOrWhiteSpace(cmd))
                return false;

            return _commandOnPathCache.GetOrAdd(cmd, ProbeCommandOnPath);
        }

        private static bool ProbeCommandOnPath(string cmd)
        {
            var isWindows = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);
            var psi = new ProcessStartInfo
            {
                FileName = isWindows ? "where" : "which",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(cmd);
            try
            {
                using var p = Process.Start(psi);
                if (p == null) return false;
                if (!p.WaitForExit(1000))
                {
                    try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
                    return false;
                }
                return p.ExitCode == 0;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                return false;
            }
        }

        public void Start()
        {
            Log("LspClient.Start called.");
            string executable = "";
            string arguments = "";

            if (IsCommandOnPath("csharp-ls"))
            {
                executable = "csharp-ls";
                arguments = "";
            }
            else
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                executable = Path.Combine(baseDir, "SpanCoder.Engine.exe");
                if (!File.Exists(executable))
                {
                    executable = Path.Combine(baseDir, "SpanCoder.Engine"); // Linux
                }

                arguments = "--mock-lsp";

                if (!File.Exists(executable))
                {
                    executable = "dotnet";
                    string dllPath = Path.Combine(baseDir, "SpanCoder.Engine.dll");
                    arguments = $"\"{dllPath}\" --mock-lsp";
                }
            }

            Start(executable, arguments);
        }

        public void Start(string executable, string arguments)
        {
            Log($"Starting LSP process: {executable} {arguments}");
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            try
            {
                Process? startedProcess;
                lock (_lifecycleLock)
                {
                    if (_disposed || _cts.IsCancellationRequested)
                    {
                        _initializedTcs.TrySetResult(false);
                        return;
                    }

                    startedProcess = Process.Start(psi);
                    if (startedProcess == null) throw new IOException("Failed to start LSP subprocess.");
                    _process = startedProcess;
                }

                Log($"LSP process started with PID {startedProcess.Id}");

                Task.Run(() => ReadLoop(startedProcess.StandardOutput.BaseStream));
                Task.Run(() => ReadErrorLoop(startedProcess.StandardError));

                int initId = Interlocked.Increment(ref _nextRequestId);
                _initializeRequestId = initId;
                byte[] initBytes = SerializeJson(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("jsonrpc", "2.0");
                    writer.WriteNumber("id", initId);
                    writer.WriteString("method", "initialize");
                    writer.WriteStartObject("params");
                    writer.WriteNumber("processId", Process.GetCurrentProcess().Id);
                    writer.WriteString("rootPath", _workspacePath);
                    writer.WriteStartObject("capabilities");
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                });
                SendRawBytes(initBytes);
            }
            catch (Exception ex)
            {
                _initializedTcs.TrySetResult(false);
                Log($"Failed to start LSP process: {ex.ToString()}");
                SpanCoderDiagnostics.LogError($"[LspClient] Failed to start LSP client: {ex.Message}", ex);
            }
        }

        private static byte[] SerializeJson(Action<Utf8JsonWriter> writeAction)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writeAction(writer);
            }
            return buffer.WrittenSpan.ToArray();
        }

        public void NotifyDidOpen(string filePath, string text)
        {
            string uri = FilePathToUri(filePath);
            _documentVersions[uri] = 1;
            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("method", "textDocument/didOpen");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteString("languageId", "csharp");
                writer.WriteNumber("version", 1);
                writer.WriteString("text", text);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);
        }

        public void NotifyDidChange(string filePath, string text)
        {
            NotifyDidChange(filePath, text.AsSpan());
        }

        public void NotifyDidChange(string filePath, ReadOnlySpan<char> text)
        {
            string uri = FilePathToUri(filePath);
            int version = _documentVersions.AddOrUpdate(uri, 2, (_, v) => v + 1);

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("method", "textDocument/didChange");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteNumber("version", version);
                writer.WriteEndObject();
                writer.WriteStartArray("contentChanges");
                writer.WriteStartObject();
                writer.WriteString("text", text);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            SendRawSpan(buffer.WrittenSpan);
        }

        public void NotifyDidChangeIncremental(string filePath, ReadOnlySpan<LspContentChange> changes)
        {
            if (changes.IsEmpty) return;

            string uri = FilePathToUri(filePath);
            int version = _documentVersions.AddOrUpdate(uri, 2, (_, v) => v + 1);

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("method", "textDocument/didChange");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteNumber("version", version);
                writer.WriteEndObject();
                writer.WriteStartArray("contentChanges");
                for (int i = 0; i < changes.Length; i++)
                {
                    ref readonly var change = ref changes[i];
                    writer.WriteStartObject();
                    writer.WriteStartObject("range");
                    writer.WriteStartObject("start");
                    writer.WriteNumber("line", change.StartLine);
                    writer.WriteNumber("character", change.StartCharacter);
                    writer.WriteEndObject();
                    writer.WriteStartObject("end");
                    writer.WriteNumber("line", change.EndLine);
                    writer.WriteNumber("character", change.EndCharacter);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    writer.WriteString("text", change.NewText);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            SendRawSpan(buffer.WrittenSpan);
        }

        public async Task<AutocompleteItem[]> RequestCompletionAsync(string filePath, int line, int character)
        {
            string uri = FilePathToUri(filePath);
            int id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>();
            _pendingRequests[id] = tcs;

            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WriteString("method", "textDocument/completion");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteStartObject("position");
                writer.WriteNumber("line", line);
                writer.WriteNumber("character", character);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);

            try
            {
                var response = await tcs.Task;
                if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("items", out var itemsEl))
                {
                    int len = itemsEl.GetArrayLength();
                    var list = new AutocompleteItem[len];
                    for (int i = 0; i < len; i++)
                    {
                        var el = itemsEl[i];
                        string label = el.GetProperty("label").GetString() ?? "";
                        string detail = el.TryGetProperty("detail", out var dEl) ? (dEl.GetString() ?? "") : "";
                        list[i] = new AutocompleteItem { Label = label, Detail = detail };
                    }
                    return list;
                }
            }
            catch (Exception ex)
            {
                Log($"Completion request failed: {ex.Message}");
                SpanCoderDiagnostics.LogError($"[LspClient] Completion request failed: {ex.Message}", ex);
            }
            return Array.Empty<AutocompleteItem>();
        }

        public struct HoverResult
        {
            public string Contents;
            public int StartChar;
            public int EndChar;
            public int Line;
        }

        public async Task<HoverResult?> RequestHoverAsync(string filePath, int line, int character)
        {
            string uri = FilePathToUri(filePath);
            int id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>();
            _pendingRequests[id] = tcs;

            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WriteString("method", "textDocument/hover");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteStartObject("position");
                writer.WriteNumber("line", line);
                writer.WriteNumber("character", character);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);

            try
            {
                var response = await tcs.Task;
                if (response.ValueKind == JsonValueKind.Object)
                {
                    string contents = "";
                    if (response.TryGetProperty("contents", out var contentsEl))
                    {
                        contents = contentsEl.GetString() ?? "";
                    }

                    int startChar = character;
                    int endChar = character;
                    if (response.TryGetProperty("range", out var rangeEl))
                    {
                        var startEl = rangeEl.GetProperty("start");
                        startChar = startEl.GetProperty("character").GetInt32();
                        var endEl = rangeEl.GetProperty("end");
                        endChar = endEl.GetProperty("character").GetInt32();
                    }

                    return new HoverResult
                    {
                        Contents = contents,
                        StartChar = startChar,
                        EndChar = endChar,
                        Line = line
                    };
                }
            }
            catch (Exception ex)
            {
                Log($"Hover request failed: {ex.Message}");
                SpanCoderDiagnostics.LogError($"[LspClient] Hover request failed: {ex.Message}", ex);
            }
            return null;
        }

        public async Task<(string FilePath, int Line, int Character)?> RequestDefinitionAsync(string filePath, int line, int character)
        {
            string uri = FilePathToUri(filePath);
            int id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>();
            _pendingRequests[id] = tcs;

            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WriteString("method", "textDocument/definition");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteStartObject("position");
                writer.WriteNumber("line", line);
                writer.WriteNumber("character", character);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);

            try
            {
                var response = await tcs.Task;
                if (response.ValueKind == JsonValueKind.Object)
                {
                    if (response.TryGetProperty("uri", out var uriEl) && response.TryGetProperty("range", out var rangeEl))
                    {
                        string targetUri = uriEl.GetString() ?? "";
                        var startEl = rangeEl.GetProperty("start");
                        int targetLine = startEl.GetProperty("line").GetInt32();
                        int targetChar = startEl.GetProperty("character").GetInt32();
                        return (UriToFilePath(targetUri), targetLine, targetChar);
                    }
                }
                else if (response.ValueKind == JsonValueKind.Array && response.GetArrayLength() > 0)
                {
                    var first = response[0];
                    if (first.TryGetProperty("uri", out var uriEl) && first.TryGetProperty("range", out var rangeEl))
                    {
                        string targetUri = uriEl.GetString() ?? "";
                        var startEl = rangeEl.GetProperty("start");
                        int targetLine = startEl.GetProperty("line").GetInt32();
                        int targetChar = startEl.GetProperty("character").GetInt32();
                        return (UriToFilePath(targetUri), targetLine, targetChar);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Definition request failed: {ex.Message}");
                SpanCoderDiagnostics.LogError($"[LspClient] Definition request failed: {ex.Message}", ex);
            }
            return null;
        }

        public async Task<ReferenceItem[]> RequestReferencesAsync(string filePath, int line, int character)
        {
            string uri = FilePathToUri(filePath);
            int id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>();
            _pendingRequests[id] = tcs;

            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WriteString("method", "textDocument/references");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteStartObject("position");
                writer.WriteNumber("line", line);
                writer.WriteNumber("character", character);
                writer.WriteEndObject();
                writer.WriteStartObject("context");
                writer.WriteBoolean("includeDeclaration", true);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);

            try
            {
                var response = await tcs.Task;
                if (response.ValueKind == JsonValueKind.Array)
                {
                    int len = response.GetArrayLength();
                    var list = new ReferenceItem[len];
                    for (int i = 0; i < len; i++)
                    {
                        var el = response[i];
                        string targetUri = el.GetProperty("uri").GetString() ?? "";
                        var rangeEl = el.GetProperty("range");
                        var startEl = rangeEl.GetProperty("start");
                        int targetLine = startEl.GetProperty("line").GetInt32();
                        int targetChar = startEl.GetProperty("character").GetInt32();
                        list[i] = new ReferenceItem { FilePath = UriToFilePath(targetUri), Line = targetLine, Character = targetChar };
                    }
                    return list;
                }
            }
            catch (Exception ex)
            {
                Log($"References request failed: {ex.Message}");
                SpanCoderDiagnostics.LogError($"[LspClient] References request failed: {ex.Message}", ex);
            }
            return Array.Empty<ReferenceItem>();
        }

        public async Task<LspTextEdit[]> RequestRenameAsync(string filePath, int line, int character, string newName)
        {
            string uri = FilePathToUri(filePath);
            int id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>();
            _pendingRequests[id] = tcs;

            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WriteString("method", "textDocument/rename");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteStartObject("position");
                writer.WriteNumber("line", line);
                writer.WriteNumber("character", character);
                writer.WriteEndObject();
                writer.WriteString("newName", newName);
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);

            try
            {
                var response = await tcs.Task;
                if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("changes", out var changesEl))
                {
                    var edits = new System.Collections.Generic.List<LspTextEdit>();
                    foreach (var prop in changesEl.EnumerateObject())
                    {
                        string targetUri = prop.Name;
                        string targetPath = UriToFilePath(targetUri);
                        var editsArr = prop.Value;
                        int editsLen = editsArr.GetArrayLength();
                        for (int i = 0; i < editsLen; i++)
                        {
                            var editEl = editsArr[i];
                            var rangeEl = editEl.GetProperty("range");
                            var startEl = rangeEl.GetProperty("start");
                            var endEl = rangeEl.GetProperty("end");
                            string text = editEl.GetProperty("newText").GetString() ?? "";

                            edits.Add(new LspTextEdit
                            {
                                FilePath = targetPath,
                                StartLine = startEl.GetProperty("line").GetInt32(),
                                StartCharacter = startEl.GetProperty("character").GetInt32(),
                                EndLine = endEl.GetProperty("line").GetInt32(),
                                EndCharacter = endEl.GetProperty("character").GetInt32(),
                                NewText = text
                            });
                        }
                    }
                    return edits.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"Rename request failed: {ex.Message}");
                SpanCoderDiagnostics.LogError($"[LspClient] Rename request failed: {ex.Message}", ex);
            }
            return Array.Empty<LspTextEdit>();
        }

        public async Task<DocumentSymbolItem[]> RequestDocumentSymbolsAsync(string filePath)
        {
            string uri = FilePathToUri(filePath);
            int id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>();
            _pendingRequests[id] = tcs;

            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WriteString("method", "textDocument/documentSymbol");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);

            try
            {
                var response = await tcs.Task;
                if (response.ValueKind == JsonValueKind.Array)
                {
                    int len = response.GetArrayLength();
                    var list = new System.Collections.Generic.List<DocumentSymbolItem>();
                    for (int i = 0; i < len; i++)
                    {
                        var el = response[i];
                        string name = el.GetProperty("name").GetString() ?? "";
                        string detail = el.TryGetProperty("detail", out var dEl) ? (dEl.GetString() ?? "") : "";

                        if (el.TryGetProperty("range", out var rangeEl))
                        {
                            var startEl = rangeEl.GetProperty("start");
                            int line = startEl.GetProperty("line").GetInt32();
                            int character = startEl.GetProperty("character").GetInt32();
                            list.Add(new DocumentSymbolItem { Name = name, Detail = detail, Line = line, Character = character });
                        }
                        else if (el.TryGetProperty("location", out var locEl))
                        {
                            var rangeEl2 = locEl.GetProperty("range");
                            var startEl2 = rangeEl2.GetProperty("start");
                            int line = startEl2.GetProperty("line").GetInt32();
                            int character = startEl2.GetProperty("character").GetInt32();
                            list.Add(new DocumentSymbolItem { Name = name, Detail = detail, Line = line, Character = character });
                        }
                    }
                    return list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"Document symbols request failed: {ex.Message}");
                SpanCoderDiagnostics.LogError($"[LspClient] Document symbols request failed: {ex.Message}", ex);
            }
            return Array.Empty<DocumentSymbolItem>();
        }

        public async Task<FoldingRangeItem[]> RequestFoldingRangesAsync(string filePath)
        {
            string uri = FilePathToUri(filePath);
            int id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>();
            _pendingRequests[id] = tcs;

            byte[] bytes = SerializeJson(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteNumber("id", id);
                writer.WriteString("method", "textDocument/foldingRange");
                writer.WriteStartObject("params");
                writer.WriteStartObject("textDocument");
                writer.WriteString("uri", uri);
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            });
            SendRawBytes(bytes);

            try
            {
                var response = await tcs.Task;
                if (response.ValueKind == JsonValueKind.Array)
                {
                    int len = response.GetArrayLength();
                    var list = new System.Collections.Generic.List<FoldingRangeItem>();
                    for (int i = 0; i < len; i++)
                    {
                        var el = response[i];
                        int startLine = el.GetProperty("startLine").GetInt32();
                        int endLine = el.GetProperty("endLine").GetInt32();
                        list.Add(new FoldingRangeItem { StartLine = startLine, EndLine = endLine });
                    }
                    return list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Log($"FoldingRange request failed: {ex.Message}");
                SpanCoderDiagnostics.LogError($"[LspClient] FoldingRange request failed: {ex.Message}", ex);
            }
            return Array.Empty<FoldingRangeItem>();
        }

        public struct LspTextEdit
        {
            public string FilePath;
            public int StartLine;
            public int StartCharacter;
            public int EndLine;
            public int EndCharacter;
            public string NewText;
        }

        private string FilePathToUri(string filePath)
        {
            return new Uri(Path.GetFullPath(filePath)).AbsoluteUri;
        }

        private string UriToFilePath(string uriString)
        {
            try
            {
                var uri = new Uri(uriString);
                return uri.LocalPath;
            }
            catch (UriFormatException)
            {
                return uriString;
            }
        }

        private void SendRawBytes(byte[] jsonBytes) => SendRawSpan(jsonBytes);

        private void SendRawSpan(ReadOnlySpan<byte> jsonBytes)
        {
            if (_disposed || _cts.IsCancellationRequested) return;

            string headers = $"Content-Length: {jsonBytes.Length}\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);

            try
            {
                lock (_writeLock)
                {
                    if (_disposed || _cts.IsCancellationRequested || _process == null || _process.HasExited) return;
                    var stdin = _process.StandardInput.BaseStream;
                    stdin.Write(headerBytes, 0, headerBytes.Length);
                    stdin.Write(jsonBytes);
                    stdin.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                if (!_disposed && !_cts.IsCancellationRequested)
                {
                    Log($"SendRaw error: {ex.ToString()}");
                    SpanCoderDiagnostics.LogError($"[LspClient] Error writing to LSP server: {ex.Message}", ex);
                }
            }
        }

        internal const int MaxContentLengthBytes = 16 * 1024 * 1024;

        internal static bool TryParseContentLength(string header, out int contentLength)
        {
            contentLength = 0;
            if (!header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                return false;
            string value = header.Substring("Content-Length:".Length).Trim();
            if (!int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
                return false;
            if (parsed <= 0 || parsed > MaxContentLengthBytes)
                return false;
            contentLength = parsed;
            return true;
        }

        private void ReadLoop(Stream stream)
        {
            byte[] headerLineBuffer = new byte[1024];
            try
            {
                while (!_disposed && !_cts.IsCancellationRequested)
                {
                    int lineLen = ReadLineBytes(stream, headerLineBuffer);
                    if (lineLen <= 0)
                    {
                        Log("ReadLoop: ReadLineBytes returned <= 0, exiting loop.");
                        break;
                    }

                    string header = Encoding.ASCII.GetString(headerLineBuffer, 0, lineLen);
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryParseContentLength(header, out int contentLength))
                        {
                            SpanCoderDiagnostics.LogWarning($"[LspClient] Rejected invalid or oversized Content-Length header: '{header.Trim()}'");
                            break;
                        }

                        while (true)
                        {
                            int emptyLen = ReadLineBytes(stream, headerLineBuffer);
                            if (emptyLen <= 2) break;
                        }

                        byte[] body = new byte[contentLength];
                        int totalRead = 0;
                        while (totalRead < contentLength)
                        {
                            int read = stream.Read(body, totalRead, contentLength - totalRead);
                            if (read <= 0)
                            {
                                throw new IOException("LSP server stdout closed");
                            }
                            totalRead += read;
                        }

                        ProcessMessage(body);
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"ReadLoop error: {ex.ToString()}");
                if (!_disposed && !_cts.IsCancellationRequested)
                {
                    SpanCoderDiagnostics.LogError($"[LspClient] Error reading from LSP server: {ex.Message}", ex);
                }
            }
        }

        private int ReadLineBytes(Stream stream, byte[] buffer)
        {
            int index = 0;
            while (index < buffer.Length)
            {
                int b = stream.ReadByte();
                if (b == -1) return index;
                buffer[index++] = (byte)b;
                if (b == '\n') break;
            }
            return index;
        }

        private void ProcessMessage(byte[] body)
        {
            try
            {
                using var jsonDoc = JsonDocument.Parse(body);
                var root = jsonDoc.RootElement;

                if (root.TryGetProperty("method", out var methodProp) && methodProp.GetString() == "textDocument/publishDiagnostics")
                {
                    var paramsEl = root.GetProperty("params");
                    string uriString = paramsEl.GetProperty("uri").GetString() ?? "";
                    string filePath = UriToFilePath(uriString);

                    var diagnosticsEl = paramsEl.GetProperty("diagnostics");
                    int len = diagnosticsEl.GetArrayLength();
                    var list = new DiagnosticItem[len];

                    Log($"ProcessMessage: published {len} diagnostics for {filePath}");
                    for (int i = 0; i < len; i++)
                    {
                        var el = diagnosticsEl[i];
                        var rangeEl = el.GetProperty("range");
                        var startEl = rangeEl.GetProperty("start");
                        var endEl = rangeEl.GetProperty("end");

                        int startLine = startEl.GetProperty("line").GetInt32();
                        int startChar = startEl.GetProperty("character").GetInt32();
                        int endLine = endEl.GetProperty("line").GetInt32();
                        int endChar = endEl.GetProperty("character").GetInt32();

                        byte severity = el.TryGetProperty("severity", out var sevEl) ? (byte)sevEl.GetInt32() : (byte)1;
                        string message = el.GetProperty("message").GetString() ?? "";

                        list[i] = new DiagnosticItem
                        {
                            StartOffset = startLine,
                            EndOffset = startChar,
                            Severity = severity,
                            Message = $"{endLine}:{endChar}:{message}"
                        };
                    }

                    _onDiagnostics(filePath, list);
                }
                else if (root.TryGetProperty("id", out var idProp))
                {
                    int id = idProp.GetInt32();
                    if (id == _initializeRequestId && root.TryGetProperty("result", out var initResult))
                    {
                        if (initResult.TryGetProperty("capabilities", out var capsEl) &&
                            capsEl.TryGetProperty("textDocumentSync", out var syncEl))
                        {
                            if (syncEl.ValueKind == JsonValueKind.Number && syncEl.TryGetInt32(out int kind))
                            {
                                Volatile.Write(ref _textDocumentSyncKind, kind);
                            }
                            else if (syncEl.ValueKind == JsonValueKind.Object &&
                                     syncEl.TryGetProperty("change", out var changeEl) &&
                                     changeEl.TryGetInt32(out int objKind))
                            {
                                Volatile.Write(ref _textDocumentSyncKind, objKind);
                            }
                        }
                        _initializedTcs.TrySetResult(true);
                    }

                    if (_pendingRequests.TryRemove(id, out var tcs))
                    {
                        if (root.TryGetProperty("result", out var resultProp))
                        {
                            tcs.SetResult(resultProp.Clone());
                        }
                        else
                        {
                            tcs.SetException(new Exception("LSP request failed."));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"ProcessMessage parsing error: {ex.ToString()}");
                SpanCoderDiagnostics.LogError($"[LspClient] Error processing LSP message: {ex.Message}", ex);
            }
        }

        private void ReadErrorLoop(StreamReader reader)
        {
            try
            {
                while (!_disposed && !_cts.IsCancellationRequested)
                {
                    string? line = reader.ReadLine();
                    if (line == null) break;
                    SpanCoderDiagnostics.LogWarning($"[LspClient-Err] {line}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                SpanCoderDiagnostics.LogDebug($"[LspClient] Error stream closed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            _initializedTcs.TrySetResult(false);

            foreach (var key in _pendingRequests.Keys)
            {
                if (_pendingRequests.TryRemove(key, out var tcs))
                {
                    tcs.TrySetCanceled();
                }
            }

            lock (_lifecycleLock)
            {
                if (_process != null)
                {
                    try
                    {
                        if (!_process.HasExited)
                        {
                            _process.Kill(entireProcessTree: true);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or PlatformNotSupportedException)
                    {
                        SpanCoderDiagnostics.LogDebug($"[LspClient] Process kill during dispose: {ex.Message}");
                    }
                    try
                    {
                        _process.Dispose();
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
                    {
                        SpanCoderDiagnostics.LogDebug($"[LspClient] Process dispose skipped: {ex.Message}");
                    }
                    _process = null;
                }
            }

            try { _cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
