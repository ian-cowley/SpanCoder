using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Engine
{
    public partial class EngineHost
    {
        private sealed class LspExtensionSlot
        {
            private readonly EngineHost _host;
            private readonly string _extension;
            private readonly string _initialFilePath;
            private readonly Lazy<Task<LspClient?>> _clientTask;
            private readonly Channel<Func<LspClient?, CancellationToken, Task>> _queue;
            private readonly Task _pumpTask;

            public LspExtensionSlot(EngineHost host, string extension, string initialFilePath)
            {
                _host = host;
                _extension = extension;
                _initialFilePath = initialFilePath;
                _clientTask = new Lazy<Task<LspClient?>>(
                    () => Task.Run(() => _host.CreateAndStartLspClientAsync(_extension, _initialFilePath, _host._cts.Token), _host._cts.Token),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                _queue = Channel.CreateUnbounded<Func<LspClient?, CancellationToken, Task>>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                });
                _pumpTask = Task.Run(() => RunPumpAsync(_host._cts.Token));
            }

            public void Enqueue(Func<LspClient?, CancellationToken, Task> work)
            {
                if (_host._stopped || _host._cts.IsCancellationRequested)
                    return;

                _queue.Writer.TryWrite(work);
            }

            public async Task<LspClient?> WaitForReadyClientAsync(CancellationToken ct)
            {
                if (_host._stopped || ct.IsCancellationRequested)
                    return null;

                var tcs = new TaskCompletionSource<LspClient?>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

                if (!_queue.Writer.TryWrite((client, _) =>
                {
                    tcs.TrySetResult(client);
                    return Task.CompletedTask;
                }))
                {
                    return null;
                }

                try
                {
                    return await tcs.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }

            public void StopAndWait(int timeoutMs)
            {
                _queue.Writer.TryComplete();
                while (_queue.Reader.TryRead(out _)) { }

                var pending = new List<Task>(2) { _pumpTask };
                if (_clientTask.IsValueCreated)
                {
                    pending.Add(_clientTask.Value);
                }

                try
                {
                    Task.WhenAll(pending).Wait(timeoutMs);
                }
                catch (AggregateException)
                {
                }
            }

            private async Task RunPumpAsync(CancellationToken ct)
            {
                try
                {
                    var reader = _queue.Reader;
                    while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    {
                        while (reader.TryRead(out var work))
                        {
                            if (ct.IsCancellationRequested || _host._stopped)
                                return;

                            LspClient? client = null;
                            try
                            {
                                client = await _clientTask.Value.ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                return;
                            }
                            catch (Exception ex)
                            {
                                SpanCoderDiagnostics.LogError($"[EngineHost] Async LSP initialization failed for '{_extension}': {ex.Message}", ex);
                            }

                            await work(client, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[EngineHost] LSP slot pump error for '{_extension}': {ex.Message}", ex);
                }
            }
        }

        private static string FindWorkspacePath(string filePath)
        {
            try
            {
                string? dir = Path.GetDirectoryName(filePath);
                while (dir != null)
                {
                    if (Directory.GetFiles(dir, "*.sln").Length > 0 ||
                        Directory.GetFiles(dir, "*.slnx").Length > 0 ||
                        Directory.GetFiles(dir, "*.csproj").Length > 0 ||
                        Directory.GetDirectories(dir, ".git").Length > 0)
                    {
                        return dir;
                    }
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                SpanCoderDiagnostics.LogWarning($"[EngineHost] Workspace probe failed for '{filePath}': {ex.Message}");
            }
            return Path.GetDirectoryName(filePath) ?? Environment.CurrentDirectory;
        }

        private static string NormalizeLspExtension(string filePath)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            return string.IsNullOrEmpty(ext) ? ".cs" : ext;
        }

        private LspExtensionSlot? GetOrCreateLspSlot(string filePath)
        {
            if (_stopped || _cts.IsCancellationRequested)
                return null;

            string ext = NormalizeLspExtension(filePath);
            lock (_lspLifecycleLock)
            {
                if (_stopped || _cts.IsCancellationRequested)
                    return null;

                return _lspSlots.GetOrAdd(ext, e => new LspExtensionSlot(this, e, filePath));
            }
        }

        private void StopLspSlots()
        {
            LspExtensionSlot[] slots;
            lock (_lspLifecycleLock)
            {
                slots = new LspExtensionSlot[_lspSlots.Count];
                int idx = 0;
                foreach (var s in _lspSlots.Values)
                {
                    slots[idx++] = s;
                }
            }

            foreach (var slot in slots)
            {
                slot.StopAndWait(2000);
            }
            _lspSlots.Clear();
        }

        private void EnqueueLspDidOpen(string filePath, string initialText)
        {
            var slot = GetOrCreateLspSlot(filePath);
            slot?.Enqueue((client, ct) =>
            {
                if (client != null && !ct.IsCancellationRequested)
                {
                    client.NotifyDidOpen(filePath, initialText);
                }
                return Task.CompletedTask;
            });
        }

        private void EnqueueLspDidChange(Document doc, LspContentChange[] changes)
        {
            var slot = GetOrCreateLspSlot(doc.FilePath);
            slot?.Enqueue(async (client, ct) =>
            {
                if (client == null || ct.IsCancellationRequested)
                    return;

                if (await client.GetSupportsIncrementalSyncAsync(ct).ConfigureAwait(false))
                {
                    client.NotifyDidChangeIncremental(doc.FilePath, changes);
                }
                else if (!ct.IsCancellationRequested)
                {
                    NotifyLspFullDocumentPooled(client, doc);
                }
            });
        }

        private LspClient? GetOrCreateLspClient(string filePath)
        {
            return GetOrCreateLspClientAsync(filePath, _cts.Token).GetAwaiter().GetResult();
        }

        private Task<LspClient?> GetOrCreateLspClientAsync(string filePath, CancellationToken ct)
        {
            var slot = GetOrCreateLspSlot(filePath);
            return slot == null ? Task.FromResult<LspClient?>(null) : slot.WaitForReadyClientAsync(ct);
        }

        private Task<LspClient?> CreateAndStartLspClientAsync(string ext, string filePath, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || _stopped)
                return Task.FromResult<LspClient?>(null);

            var client = _lspClients.GetOrAdd(ext, e =>
            {
                string workspacePath = FindWorkspacePath(filePath);
                var created = new LspClient(workspacePath, HandleLspDiagnostics);

                string executable = "";
                string arguments = "";

                if (e == ".cs" && LspClient.IsCommandOnPath("csharp-ls"))
                {
                    executable = "csharp-ls";
                    arguments = "";
                }
                else if (e == ".py" && LspClient.IsCommandOnPath("pyright-langserver"))
                {
                    executable = "pyright-langserver";
                    arguments = "--stdio";
                }
                else if (e == ".py" && LspClient.IsCommandOnPath("pylsp"))
                {
                    executable = "pylsp";
                    arguments = "";
                }
                else if (e == ".rs" && LspClient.IsCommandOnPath("rust-analyzer"))
                {
                    executable = "rust-analyzer";
                    arguments = "";
                }
                else if (e == ".go" && LspClient.IsCommandOnPath("gopls"))
                {
                    executable = "gopls";
                    arguments = "";
                }
                else if ((e == ".c" || e == ".cpp" || e == ".cc" || e == ".h" || e == ".hpp") && LspClient.IsCommandOnPath("clangd"))
                {
                    executable = "clangd";
                    arguments = "";
                }
                else if (e == ".java" && LspClient.IsCommandOnPath("jdtls"))
                {
                    executable = "jdtls";
                    arguments = "";
                }
                else
                {
                    // Fallback to mock LSP
                    SpanCoderDiagnostics.LogWarning($"[EngineHost] External LSP server for '{e}' was not found on PATH; falling back to built-in MockLspServer.");
                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    executable = Path.Combine(baseDir, "SpanCoder.Engine.exe");
                    if (!File.Exists(executable))
                    {
                        executable = Path.Combine(baseDir, "SpanCoder.Engine");
                    }
                    arguments = "--mock-lsp";
                    if (!File.Exists(executable))
                    {
                        executable = "dotnet";
                        string dllPath = Path.Combine(baseDir, "SpanCoder.Engine.dll");
                        arguments = $"\"{dllPath}\" --mock-lsp";
                    }
                }

                if (!ct.IsCancellationRequested && !_stopped)
                {
                    created.Start(executable, arguments);
                }

                if (ct.IsCancellationRequested || _stopped)
                {
                    created.Dispose();
                }

                return created;
            });

            if (ct.IsCancellationRequested || _stopped)
            {
                client.Dispose();
                return Task.FromResult<LspClient?>(null);
            }

            return Task.FromResult<LspClient?>(client);
        }

        private static readonly string[] AllowedDebuggerNames =
        {
            "gdb",
            "gdb-multiarch",
            "lldb",
            "lldb-mi",
            "netcoredbg",
            "arm-none-eabi-gdb"
        };

        private static readonly string[] DisallowedDebuggerShellNames =
        {
            "cmd", "powershell", "pwsh", "sh", "bash", "dash", "ash", "zsh", "ksh", "csh", "tcsh", "fish", "wsl"
        };

        private static readonly char[] DisallowedDebuggerChars =
        {
            '&', '|', ';', '$', '`', '>', '<', '(', ')', '"', '\'', '\r', '\n', '\0', '?', '*', '^', '%'
        };

        private static bool IsAllowedDebuggerBinaryName(string? nameWithoutExt)
        {
            if (string.IsNullOrWhiteSpace(nameWithoutExt)) return false;
            foreach (var allowed in AllowedDebuggerNames)
            {
                if (nameWithoutExt.Equals(allowed, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static bool IsSafeDebuggerPath(string? gdbPath, string? workspaceRoot, out string rejectionReason)
        {
            if (string.IsNullOrWhiteSpace(gdbPath))
            {
                rejectionReason = "Debugger path cannot be empty.";
                return false;
            }

            if (gdbPath.IndexOfAny(DisallowedDebuggerChars) >= 0)
            {
                rejectionReason = "Debugger path contains disallowed shell metacharacters.";
                return false;
            }

            bool hasPathSeparator = gdbPath.IndexOfAny(new[] { '/', '\\', ':' }) >= 0;
            if (!hasPathSeparator)
            {
                string bareName = gdbPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? gdbPath.Substring(0, gdbPath.Length - 4)
                    : gdbPath;

                if (IsAllowedDebuggerBinaryName(bareName))
                {
                    rejectionReason = "";
                    return true;
                }

                rejectionReason = $"Debugger command '{gdbPath}' is not in the allowed debugger list.";
                return false;
            }

            if (!Path.IsPathRooted(gdbPath))
            {
                rejectionReason = "Relative debugger paths are not permitted in spancoder_debug.json.";
                return false;
            }

            string normalizedInput = gdbPath.Replace('\\', '/');
            foreach (string segment in normalizedInput.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                {
                    rejectionReason = "Parent directory traversal ('..') is not permitted in debugger path.";
                    return false;
                }
            }

            string canonicalTarget;
            try
            {
                canonicalTarget = AiToolsRegistry.ResolveCanonicalPath(gdbPath);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or IOException)
            {
                rejectionReason = $"Failed to resolve debugger path: {ex.Message}";
                return false;
            }

            string inputNameNoExt = Path.GetFileNameWithoutExtension(gdbPath);
            string canonicalNameNoExt = Path.GetFileNameWithoutExtension(canonicalTarget);
            foreach (string candidateName in new[] { inputNameNoExt, canonicalNameNoExt })
            {
                foreach (var shellName in DisallowedDebuggerShellNames)
                {
                    if (candidateName.Equals(shellName, StringComparison.OrdinalIgnoreCase))
                    {
                        rejectionReason = $"Shell executable '{candidateName}' is not permitted as a debugger.";
                        return false;
                    }
                }
            }

            if (!IsAllowedDebuggerBinaryName(inputNameNoExt) || !IsAllowedDebuggerBinaryName(canonicalNameNoExt))
            {
                rejectionReason = $"Debugger executable '{inputNameNoExt}' is not in the allowed debugger list.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                try
                {
                    string canonicalRoot = Path.TrimEndingDirectorySeparator(AiToolsRegistry.ResolveCanonicalPath(workspaceRoot));
                    string normalizedTarget = Path.TrimEndingDirectorySeparator(canonicalTarget);
                    StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                        ? canonicalRoot
                        : canonicalRoot + Path.DirectorySeparatorChar;

                    if (normalizedTarget.Equals(canonicalRoot, cmp) || normalizedTarget.StartsWith(prefix, cmp))
                    {
                        rejectionReason = "Workspace-local debugger executables are not permitted.";
                        return false;
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or IOException)
                {
                    rejectionReason = $"Failed to validate workspace boundary: {ex.Message}";
                    return false;
                }
            }

            rejectionReason = "";
            return true;
        }

        private void ApplyRenameEditsOnWorker(
            int requestDocId,
            int requestOffset,
            LspClient.LspTextEdit[] edits)
        {
            var groupEdits = new Dictionary<Document, List<LspClient.LspTextEdit>>();
            foreach (var edit in edits)
            {
                Document? targetDoc = null;
                foreach (var d in _documents.Values)
                {
                    if (d.FilePath.Equals(edit.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        targetDoc = d;
                        break;
                    }
                }
                if (targetDoc != null)
                {
                    if (!groupEdits.TryGetValue(targetDoc, out var list))
                    {
                        list = new List<LspClient.LspTextEdit>();
                        groupEdits[targetDoc] = list;
                    }
                    list.Add(edit);
                }
            }

            bool success = true;
            try
            {
                foreach (var kvp in groupEdits)
                {
                    var targetDoc = kvp.Key;
                    var docEdits = kvp.Value;

                    // Sort descending by StartLine, then StartCharacter to safely apply edits
                    docEdits.Sort((a, b) =>
                    {
                        if (a.StartLine != b.StartLine)
                            return b.StartLine.CompareTo(a.StartLine);
                        return b.StartCharacter.CompareTo(a.StartCharacter);
                    });

                    var renameChanges = new LspContentChange[docEdits.Count];
                    for (int i = 0; i < docEdits.Count; i++)
                    {
                        var edit = docEdits[i];
                        long startLineStart = targetDoc.GetLineStart(edit.StartLine);
                        int startAbs = (int)startLineStart + edit.StartCharacter;
                        long endLineStart = targetDoc.GetLineStart(edit.EndLine);
                        int endAbs = (int)endLineStart + edit.EndCharacter;

                        renameChanges[i] = new LspContentChange(edit.StartLine, edit.StartCharacter, edit.EndLine, edit.EndCharacter, edit.NewText);

                        int delLen = endAbs - startAbs;
                        if (delLen > 0)
                        {
                            targetDoc.Delete(startAbs, delLen);
                        }
                        if (edit.NewText.Length > 0)
                        {
                            targetDoc.Insert(startAbs, edit.NewText);
                        }

                        byte[] docChangedBuffer = new byte[BinaryMessageSerializer.HeaderSize + 8 + edit.NewText.Length * 2];
                        BinaryMessageSerializer.WriteDocumentChanged(docChangedBuffer, targetDoc.Id, startAbs, edit.NewText.Length, delLen, edit.NewText);
                        MessageReceived?.Invoke(docChangedBuffer);
                    }

                    EnqueueLspDidChange(targetDoc, renameChanges);
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[EngineHost] Error applying rename edits: {ex.Message}");
                success = false;
            }

            byte[] respBuffer = new byte[BinaryMessageSerializer.HeaderSize + 1];
            int respLen = BinaryMessageSerializer.WriteRenameResponse(respBuffer, requestDocId, requestOffset, success);
            byte[] finalResp = new byte[respLen];
            Array.Copy(respBuffer, 0, finalResp, 0, respLen);
            MessageReceived?.Invoke(finalResp);
        }

        private void HandleLspDiagnostics(string filePath, DiagnosticItem[] rawDiagnostics)
        {
            Log($"HandleLspDiagnostics: filePath={filePath}, count={rawDiagnostics.Length}");
            Document? doc = null;
            foreach (var d in _documents.Values)
            {
                if (d.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase))
                {
                    doc = d;
                    break;
                }
            }

            if (doc == null)
            {
                Log($"HandleLspDiagnostics: Document NOT found for filePath={filePath}! Active document paths: {string.Join(", ", System.Linq.Enumerable.Select(_documents.Values, d => d.FilePath))}");
                return;
            }

            int lineCount = doc.GetLineCount();
            if (lineCount <= 0)
                return;

            Log($"HandleLspDiagnostics: Document found, docId={doc.Id}. Translating coordinates...");
            try
            {
                var translated = new DiagnosticItem[rawDiagnostics.Length];
                for (int i = 0; i < rawDiagnostics.Length; i++)
                {
                    var raw = rawDiagnostics[i];
                    int startLine = Math.Clamp(raw.StartOffset, 0, lineCount - 1); // temp: line
                    int startChar = Math.Max(0, raw.EndOffset); // temp: char

                    int colon1 = raw.Message.IndexOf(':');
                    int colon2 = colon1 >= 0 ? raw.Message.IndexOf(':', colon1 + 1) : -1;
                    if (colon1 <= 0 || colon2 <= colon1 ||
                        !int.TryParse(raw.Message.AsSpan(0, colon1), out int parsedEndLine) ||
                        !int.TryParse(raw.Message.AsSpan(colon1 + 1, colon2 - colon1 - 1), out int parsedEndChar))
                    {
                        translated[i] = raw;
                        continue;
                    }

                    int endLine = Math.Clamp(parsedEndLine, 0, lineCount - 1);
                    int endChar = Math.Max(0, parsedEndChar);
                    string msg = raw.Message.Substring(colon2 + 1);

                    long lineStart = doc.GetLineStart(startLine);
                    int startAbs = (int)lineStart + startChar;

                    long endLineStart = doc.GetLineStart(endLine);
                    int endAbs = (int)endLineStart + endChar;

                    translated[i] = new DiagnosticItem
                    {
                        StartOffset = startAbs,
                        EndOffset = endAbs,
                        Severity = raw.Severity,
                        Message = msg
                    };
                }

                int sizeNeeded = BinaryMessageSerializer.HeaderSize + sizeof(int);
                for (int i = 0; i < translated.Length; i++)
                {
                    sizeNeeded += sizeof(int) * 3 + translated[i].Message.Length * sizeof(char);
                }

                byte[] sendBuffer = new byte[sizeNeeded + 64];
                int len = BinaryMessageSerializer.WriteDiagnosticsReport(sendBuffer, doc.Id, translated);

                byte[] finalBuffer = new byte[len];
                Array.Copy(sendBuffer, 0, finalBuffer, 0, len);
                MessageReceived?.Invoke(finalBuffer);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or FormatException or ObjectDisposedException)
            {
                SpanCoderDiagnostics.LogDebug($"[EngineHost] Skipped diagnostics translation during edit/shutdown: {ex.Message}");
            }
        }

        private void HandleLspDapMessage(MessageHeader header, ReadOnlySpan<byte> message)
        {
            switch (header.Type)
            {
                case MessageTypes.AutocompleteRequest:
                    {
                        int docId = header.DocumentId;
                        int offset = header.Offset;
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            var (line, character) = doc.GetLineAndColumnFromOffset(offset);

                            Task.Run(async () =>
                            {
                                var lspClient = await GetOrCreateLspClientAsync(doc.FilePath, _cts.Token).ConfigureAwait(false);
                                if (lspClient == null || _cts.IsCancellationRequested) return;

                                var items = await lspClient.RequestCompletionAsync(doc.FilePath, line, character).ConfigureAwait(false);
                                if (_cts.IsCancellationRequested) return;

                                int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int);
                                for (int i = 0; i < items.Length; i++)
                                    respLen += sizeof(int) * 2 + (items[i].Label.Length + items[i].Detail.Length) * sizeof(char);

                                byte[] buffer = new byte[respLen + 64];
                                int len = BinaryMessageSerializer.WriteAutocompleteResponse(buffer, docId, offset, items);
                                byte[] finalBuffer = new byte[len];
                                Array.Copy(buffer, 0, finalBuffer, 0, len);
                                MessageReceived?.Invoke(finalBuffer);
                            }, _cts.Token);
                        }
                        break;
                    }

                case MessageTypes.HoverRequest:
                    {
                        int docId = header.DocumentId;
                        int offset = header.Offset;
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            var (line, character) = doc.GetLineAndColumnFromOffset(offset);

                            Task.Run(async () =>
                            {
                                var lspClient = await GetOrCreateLspClientAsync(doc.FilePath, _cts.Token).ConfigureAwait(false);
                                if (lspClient == null || _cts.IsCancellationRequested) return;

                                var hover = await lspClient.RequestHoverAsync(doc.FilePath, line, character).ConfigureAwait(false);
                                if (_cts.IsCancellationRequested) return;

                                if (!_documents.TryGetValue(docId, out var currentDoc))
                                    return;

                                if (hover != null)
                                {
                                    try
                                    {
                                        int lineCount = currentDoc.GetLineCount();
                                        if (lineCount <= 0) return;

                                        int clampedLine = Math.Clamp(hover.Value.Line, 0, lineCount - 1);
                                        long startLineStart = currentDoc.GetLineStart(clampedLine);
                                        int docLen = currentDoc.Length;
                                        int startAbs = Math.Clamp((int)startLineStart + Math.Max(0, hover.Value.StartChar), 0, docLen);
                                        int endAbs = Math.Clamp((int)startLineStart + Math.Max(0, hover.Value.EndChar), startAbs, docLen);

                                        string contents = hover.Value.Contents;
                                        int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int) * 3 + contents.Length * sizeof(char);
                                        byte[] buffer = new byte[respLen + 64];
                                        int len = BinaryMessageSerializer.WriteHoverResponse(buffer, docId, offset, startAbs, endAbs, contents);
                                        byte[] finalBuffer = new byte[len];
                                        Array.Copy(buffer, 0, finalBuffer, 0, len);
                                        MessageReceived?.Invoke(finalBuffer);
                                    }
                                    catch (Exception ex) when (ex is ArgumentOutOfRangeException or ObjectDisposedException)
                                    {
                                        SpanCoderDiagnostics.LogDebug($"[EngineHost] Hover skipped due to concurrent close/edit: {ex.Message}");
                                    }
                                }
                                else
                                {
                                    int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int) * 3;
                                    byte[] buffer = new byte[respLen + 64];
                                    int len = BinaryMessageSerializer.WriteHoverResponse(buffer, docId, offset, offset, offset, "");
                                    byte[] finalBuffer = new byte[len];
                                    Array.Copy(buffer, 0, finalBuffer, 0, len);
                                    MessageReceived?.Invoke(finalBuffer);
                                }
                            }, _cts.Token);
                        }
                        break;
                    }

                case MessageTypes.GotoDefinitionRequest:
                    {
                        int docId = header.DocumentId;
                        int offset = header.Offset;
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            var (line, character) = doc.GetLineAndColumnFromOffset(offset);

                            Task.Run(async () =>
                            {
                                var lspClient = await GetOrCreateLspClientAsync(doc.FilePath, _cts.Token).ConfigureAwait(false);
                                if (lspClient == null || _cts.IsCancellationRequested) return;

                                var definition = await lspClient.RequestDefinitionAsync(doc.FilePath, line, character).ConfigureAwait(false);
                                if (_cts.IsCancellationRequested) return;

                                if (definition != null)
                                {
                                    string targetPath = definition.Value.FilePath;
                                    int targetLine = definition.Value.Line;
                                    int targetChar = definition.Value.Character;

                                    int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int) * 3 + targetPath.Length * sizeof(char);
                                    byte[] buffer = new byte[respLen + 64];
                                    int len = BinaryMessageSerializer.WriteGotoDefinitionResponse(buffer, docId, offset, targetPath, targetLine, targetChar);
                                    byte[] finalBuffer = new byte[len];
                                    Array.Copy(buffer, 0, finalBuffer, 0, len);
                                    MessageReceived?.Invoke(finalBuffer);
                                }
                                else
                                {
                                    int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int) * 3;
                                    byte[] buffer = new byte[respLen + 64];
                                    int len = BinaryMessageSerializer.WriteGotoDefinitionResponse(buffer, docId, offset, "", 0, 0);
                                    byte[] finalBuffer = new byte[len];
                                    Array.Copy(buffer, 0, finalBuffer, 0, len);
                                    MessageReceived?.Invoke(finalBuffer);
                                }
                            }, _cts.Token);
                        }
                        break;
                    }

                case MessageTypes.FindReferencesRequest:
                    {
                        int docId = header.DocumentId;
                        int offset = header.Offset;
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            var (line, character) = doc.GetLineAndColumnFromOffset(offset);

                            Task.Run(async () =>
                            {
                                var lspClient = await GetOrCreateLspClientAsync(doc.FilePath, _cts.Token).ConfigureAwait(false);
                                if (lspClient == null || _cts.IsCancellationRequested) return;

                                var items = await lspClient.RequestReferencesAsync(doc.FilePath, line, character).ConfigureAwait(false);
                                if (_cts.IsCancellationRequested) return;

                                int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int);
                                for (int i = 0; i < items.Length; i++)
                                    respLen += sizeof(int) + items[i].FilePath.Length * sizeof(char) + sizeof(int) + sizeof(int);

                                byte[] buffer = new byte[respLen + 64];
                                int len = BinaryMessageSerializer.WriteFindReferencesResponse(buffer, docId, offset, items);
                                byte[] finalBuffer = new byte[len];
                                Array.Copy(buffer, 0, finalBuffer, 0, len);
                                MessageReceived?.Invoke(finalBuffer);
                            }, _cts.Token);
                        }
                        break;
                    }

                case MessageTypes.RenameRequest:
                    {
                        string newName = BinaryMessageSerializer.ParseRenameRequest(message, out int docId, out int offset);
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            var (line, character) = doc.GetLineAndColumnFromOffset(offset);

                            Task.Run(async () =>
                            {
                                var lspClient = await GetOrCreateLspClientAsync(doc.FilePath, _cts.Token).ConfigureAwait(false);
                                if (lspClient == null || _cts.IsCancellationRequested) return;

                                var edits = await lspClient.RequestRenameAsync(doc.FilePath, line, character, newName).ConfigureAwait(false);
                                if (_cts.IsCancellationRequested) return;

                                // Marshal document mutations onto EngineHost.Worker so all Document edits remain serialized
                                EnqueueWorkerAction(() => ApplyRenameEditsOnWorker(docId, offset, edits));
                            }, _cts.Token);
                        }
                        break;
                    }

                case MessageTypes.DocumentSymbolsRequest:
                    {
                        int docId = header.DocumentId;
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            Task.Run(async () =>
                            {
                                var lspClient = await GetOrCreateLspClientAsync(doc.FilePath, _cts.Token).ConfigureAwait(false);
                                if (lspClient == null || _cts.IsCancellationRequested) return;

                                var items = await lspClient.RequestDocumentSymbolsAsync(doc.FilePath).ConfigureAwait(false);
                                if (_cts.IsCancellationRequested) return;

                                int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int);
                                for (int i = 0; i < items.Length; i++)
                                {
                                    respLen += sizeof(int) + items[i].Name.Length * sizeof(char) +
                                                 sizeof(int) + items[i].Detail.Length * sizeof(char) +
                                                 sizeof(int) + sizeof(int);
                                }

                                byte[] buffer = new byte[respLen + 64];
                                int len = BinaryMessageSerializer.WriteDocumentSymbolsResponse(buffer, docId, items);
                                byte[] finalBuffer = new byte[len];
                                Array.Copy(buffer, 0, finalBuffer, 0, len);
                                MessageReceived?.Invoke(finalBuffer);
                            }, _cts.Token);
                        }
                        break;
                    }

                case MessageTypes.FoldingRangeRequest:
                    {
                        int docId = header.DocumentId;
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            Task.Run(async () =>
                            {
                                var lspClient = await GetOrCreateLspClientAsync(doc.FilePath, _cts.Token).ConfigureAwait(false);
                                if (lspClient == null || _cts.IsCancellationRequested) return;

                                var items = await lspClient.RequestFoldingRangesAsync(doc.FilePath).ConfigureAwait(false);
                                if (_cts.IsCancellationRequested) return;

                                int respLen = BinaryMessageSerializer.HeaderSize + sizeof(int) + items.Length * sizeof(int) * 2;
                                byte[] buffer = new byte[respLen + 64];
                                int len = BinaryMessageSerializer.WriteFoldingRangeResponse(buffer, docId, items);
                                byte[] finalBuffer = new byte[len];
                                Array.Copy(buffer, 0, finalBuffer, 0, len);
                                MessageReceived?.Invoke(finalBuffer);
                            }, _cts.Token);
                        }
                        break;
                    }

                case MessageTypes.CommandRequest:
                    {
                        // Command routing is executed on the Shell, but we could handle engine-specific commands here.
                        break;
                    }

                case MessageTypes.DebugStartRequest:
                    {
                        string programPath = BinaryMessageSerializer.ParseDebugStartRequest(message, out int docId);
                        _dapClient?.Dispose();

                        _dapClient = new DapClient(
                            (filePath, line, character, reason) =>
                            {
                                Document? doc = null;
                                foreach (var d in _documents.Values)
                                {
                                    if (d.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase))
                                    {
                                        doc = d;
                                        break;
                                    }
                                }
                                int matchedDocId = doc?.Id ?? docId; // Fallback to docId if not matched
                                byte[] sendBuffer = new byte[BinaryMessageSerializer.HeaderSize + 12 + reason.Length * 2];
                                int len = BinaryMessageSerializer.WriteDebugStoppedEvent(sendBuffer, matchedDocId, line, character, reason);
                                byte[] finalBuffer = new byte[len];
                                Array.Copy(sendBuffer, 0, finalBuffer, 0, len);
                                MessageReceived?.Invoke(finalBuffer);
                            },
                            (stackFrames, variables) =>
                            {
                                int bodyLen = sizeof(int);
                                for (int i = 0; i < stackFrames.Count; i++) bodyLen += sizeof(int) + stackFrames[i].Length * sizeof(char);
                                bodyLen += sizeof(int);
                                for (int i = 0; i < variables.Count; i++) bodyLen += sizeof(int) + variables[i].Length * sizeof(char);

                                byte[] sendBuffer = new byte[BinaryMessageSerializer.HeaderSize + bodyLen];
                                int len = BinaryMessageSerializer.WriteDebugStateReport(sendBuffer, docId, stackFrames, variables);
                                byte[] finalBuffer = new byte[len];
                                Array.Copy(sendBuffer, 0, finalBuffer, 0, len);
                                MessageReceived?.Invoke(finalBuffer);
                            }
                        );

                        string debugType = "coreclr";
                        string gdbPath = "gdb-multiarch";
                        string customProgram = "";

                        string? debugConfigPath = null;
                        string? currentDir = Path.GetDirectoryName(programPath);
                        while (!string.IsNullOrEmpty(currentDir))
                        {
                            string checkPath = Path.Combine(currentDir, "spancoder_debug.json");
                            if (File.Exists(checkPath))
                            {
                                debugConfigPath = checkPath;
                                break;
                            }
                            currentDir = Path.GetDirectoryName(currentDir);
                        }

                        if (debugConfigPath != null)
                        {
                            try
                            {
                                string json = File.ReadAllText(debugConfigPath);
                                using var doc = System.Text.Json.JsonDocument.Parse(json);
                                if (doc.RootElement.TryGetProperty("type", out var typeProp))
                                {
                                    debugType = typeProp.GetString() ?? "coreclr";
                                }
                                if (doc.RootElement.TryGetProperty("gdbPath", out var gdbProp))
                                {
                                    gdbPath = gdbProp.GetString() ?? "gdb-multiarch";
                                }
                                if (doc.RootElement.TryGetProperty("program", out var progProp))
                                {
                                    customProgram = progProp.GetString() ?? "";
                                    if (!string.IsNullOrEmpty(customProgram) && !Path.IsPathRooted(customProgram) && debugConfigPath != null)
                                    {
                                        customProgram = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(debugConfigPath)!, customProgram));
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                SpanCoderDiagnostics.LogError($"[EngineHost] Error parsing spancoder_debug.json: {ex.Message}");
                            }
                        }

                        string executable = "";
                        string arguments = "";

                        bool allowMockDebugger = string.Equals(
                            Environment.GetEnvironmentVariable("SPANCODER_ENABLE_MOCK_DEBUGGER"),
                            "1",
                            StringComparison.OrdinalIgnoreCase);

                        if (debugType.Equals("silicon", StringComparison.OrdinalIgnoreCase))
                        {
                            string targetProgram = string.IsNullOrEmpty(customProgram) ? programPath : customProgram;
                            string? workspaceForValidation = debugConfigPath != null
                                ? Path.GetDirectoryName(debugConfigPath)
                                : FindWorkspacePath(programPath);

                            if (!IsSafeDebuggerPath(gdbPath, workspaceForValidation, out string rejectReason))
                            {
                                string reason = $"Rejected unsafe debugger path '{gdbPath}': {rejectReason}";
                                SpanCoderDiagnostics.LogError($"[EngineHost] {reason}");
                                _dapClient.Dispose();
                                _dapClient = null;
                                byte[] errBuf = new byte[BinaryMessageSerializer.HeaderSize + 12 + reason.Length * 2];
                                int errLen = BinaryMessageSerializer.WriteDebugStoppedEvent(errBuf, docId, 0, 0, reason);
                                MessageReceived?.Invoke(errBuf[..errLen]);
                            }
                            else if (LspClient.IsCommandOnPath(gdbPath))
                            {
                                executable = gdbPath;
                                arguments = "--interpreter=dap";
                                _dapClient.Start(executable, arguments, targetProgram);
                            }
                            else if (allowMockDebugger)
                            {
                                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                                executable = Path.Combine(baseDir, "SpanCoder.Engine.exe");
                                if (!File.Exists(executable))
                                {
                                    executable = Path.Combine(baseDir, "SpanCoder.Engine");
                                }
                                arguments = "--mock-silicon-dap";
                                if (!File.Exists(executable))
                                {
                                    executable = "dotnet";
                                    string dllPath = Path.Combine(baseDir, "SpanCoder.Engine.dll");
                                    arguments = $"\"{dllPath}\" --mock-silicon-dap";
                                }
                                _dapClient.Start(executable, arguments, targetProgram);
                            }
                            else
                            {
                                string reason = $"Silicon debugger '{gdbPath}' was not found on PATH.";
                                SpanCoderDiagnostics.LogError($"[EngineHost] {reason}");
                                _dapClient.Dispose();
                                _dapClient = null;
                                byte[] errBuf = new byte[BinaryMessageSerializer.HeaderSize + 12 + reason.Length * 2];
                                int errLen = BinaryMessageSerializer.WriteDebugStoppedEvent(errBuf, docId, 0, 0, reason);
                                MessageReceived?.Invoke(errBuf[..errLen]);
                            }
                        }
                        else
                        {
                            if (LspClient.IsCommandOnPath("netcoredbg"))
                            {
                                executable = "netcoredbg";
                                arguments = "--interpreter=dap";
                                _dapClient.Start(executable, arguments, programPath);
                            }
                            else if (allowMockDebugger)
                            {
                                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                                executable = Path.Combine(baseDir, "SpanCoder.Engine.exe");
                                if (!File.Exists(executable))
                                {
                                    executable = Path.Combine(baseDir, "SpanCoder.Engine");
                                }
                                arguments = "--mock-dap";
                                if (!File.Exists(executable))
                                {
                                    executable = "dotnet";
                                    string dllPath = Path.Combine(baseDir, "SpanCoder.Engine.dll");
                                    arguments = $"\"{dllPath}\" --mock-dap";
                                }
                                _dapClient.Start(executable, arguments, programPath);
                            }
                            else
                            {
                                const string reason = "CoreCLR debugger 'netcoredbg' was not found on PATH.";
                                SpanCoderDiagnostics.LogError($"[EngineHost] {reason}");
                                _dapClient.Dispose();
                                _dapClient = null;
                                byte[] errBuf = new byte[BinaryMessageSerializer.HeaderSize + 12 + reason.Length * 2];
                                int errLen = BinaryMessageSerializer.WriteDebugStoppedEvent(errBuf, docId, 0, 0, reason);
                                MessageReceived?.Invoke(errBuf[..errLen]);
                            }
                        }
                        break;
                    }

                case MessageTypes.DebugStopRequest:
                    {
                        _dapClient?.Stop();
                        _dapClient?.Dispose();
                        _dapClient = null;
                        break;
                    }

                case MessageTypes.DebugStepOverRequest:
                    {
                        _dapClient?.StepOver();
                        break;
                    }

                case MessageTypes.DebugStepIntoRequest:
                    {
                        _dapClient?.StepInto();
                        break;
                    }

                case MessageTypes.DebugStepOutRequest:
                    {
                        _dapClient?.StepOut();
                        break;
                    }

                case MessageTypes.DebugContinueRequest:
                    {
                        _dapClient?.Continue();
                        break;
                    }

                case MessageTypes.DebugSetBreakpointsRequest:
                    {
                        var bps = BinaryMessageSerializer.ParseDebugSetBreakpointsRequest(message, out int docId);
                        if (_documents.TryGetValue(docId, out var doc))
                        {
                            _dapClient?.SetBreakpoints(doc.FilePath, bps);
                        }
                        break;
                    }
            }
        }
    }
}
