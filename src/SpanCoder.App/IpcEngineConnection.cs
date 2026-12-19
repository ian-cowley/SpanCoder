using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;
using SpanCoder.Engine; // App references Engine, so we can use Document for local mirroring

namespace SpanCoder.App
{
    public class IpcEngineConnection : IEngineConnection, IDisposable
    {
        private TcpListener? _listener;
        private TcpClient? _client;
        private NetworkStream? _stream;
        private Process? _engineProcess;
        private readonly object _writeLock = new();
        private readonly CancellationTokenSource _cts = new();
        private volatile bool _disposed;

        private readonly string? _remoteHost;
        private readonly int _remotePort;
        private readonly string? _remoteAuthToken;
        private readonly RemotePathMapper _pathMapper = new(null);
        
        // Local Document Mirrors
        private readonly ConcurrentDictionary<int, Document> _documentMirrors = new();
        
        // History and Crash Recovery State
        private class DocumentState
        {
            public int OldId { get; set; }
            public string FilePath { get; set; } = "";
            public List<byte[]> EditHistory { get; } = new();
        }
        
        private readonly ConcurrentDictionary<int, DocumentState> _trackedStates = new();
        private readonly ConcurrentDictionary<string, int> _pathToOldIdMap = new();
        private readonly ConcurrentDictionary<int, int> _oldToNewIdMap = new();
        private readonly ConcurrentQueue<string> _pendingLoadFiles = new();
        private volatile bool _isRecovering = false;

        public event Action<byte[]>? MessageReceived;

        public IpcEngineConnection()
        {
        }

        public IpcEngineConnection(string? remoteHost, int remotePort, string? pathMapping, string? authToken = null)
        {
            _remoteHost = remoteHost;
            _remotePort = remotePort;
            _pathMapper = new RemotePathMapper(pathMapping);
            _remoteAuthToken = authToken;
        }

        public void Start()
        {
            StartListenerAndSpawn();
            Task.Run(ReadLoop);
        }

        private void StartListenerAndSpawn()
        {
            if (!string.IsNullOrEmpty(_remoteHost))
            {
                LogHelper.Log($"[IpcConnection] Connecting to remote engine at {_remoteHost}:{_remotePort}...");
                _client = new TcpClient();
                var connectTask = _client.ConnectAsync(_remoteHost, _remotePort);
                if (connectTask.Wait(5000))
                {
                    _stream = _client.GetStream();
                    string remoteToken = !string.IsNullOrWhiteSpace(_remoteAuthToken)
                        ? _remoteAuthToken
                        : Environment.GetEnvironmentVariable("SPANCODER_IPC_TOKEN") ?? "";
                    byte[] authBuf = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + remoteToken.Length * sizeof(char)];
                    int authLen = BinaryMessageSerializer.WriteAuthHandshake(authBuf, remoteToken);
                    _stream.Write(authBuf, 0, authLen);
                    _stream.Flush();
                    LogHelper.Log("[IpcConnection] Connected and authenticated with remote engine.");
                }
                else
                {
                    throw new TimeoutException($"Timeout connecting to remote engine at {_remoteHost}:{_remotePort}");
                }
                return;
            }

            // 1. Bind listener to a dynamic free port
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            LogHelper.Log($"[IpcConnection] Bound TcpListener to port {port}");

            string sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            byte[] expectedTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionToken));

            // 2. Spawn Engine Process
            string arguments;
            string executable = GetEngineExecutable(out arguments, port);
            LogHelper.Log($"[IpcConnection] Spawning engine: {executable} {arguments}");

            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.Environment["SPANCODER_IPC_TOKEN"] = sessionToken;

            _engineProcess = Process.Start(psi);
            if (_engineProcess == null)
            {
                throw new IOException("Failed to start engine process.");
            }

            // Spawn background tasks to read standard output and error from the engine process
            Task.Run(async () =>
            {
                try
                {
                    while (!_disposed && !_cts.IsCancellationRequested)
                    {
                        string? line = await _engineProcess.StandardOutput.ReadLineAsync();
                        if (line == null) break;
                        LogHelper.Log($"[Engine-Out] {line}");
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
                {
                    SpanCoderDiagnostics.LogDebug($"[IpcConnection] Engine stdout reader stopped: {ex.Message}");
                }
            });
            Task.Run(async () =>
            {
                try
                {
                    while (!_disposed && !_cts.IsCancellationRequested)
                    {
                        string? line = await _engineProcess.StandardError.ReadLineAsync();
                        if (line == null) break;
                        LogHelper.Log($"[Engine-Err] {line}");
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
                {
                    SpanCoderDiagnostics.LogDebug($"[IpcConnection] Engine stderr reader stopped: {ex.Message}");
                }
            });

            // 3. Accept incoming TCP connection from the Engine and verify AuthHandshake
            var acceptTask = _listener.AcceptTcpClientAsync();
            if (acceptTask.Wait(5000))
            {
                var candidate = acceptTask.Result;
                var candidateStream = candidate.GetStream();
                try
                {
                    candidateStream.ReadTimeout = 2000;
                    byte[] authHeaderBuf = new byte[BinaryMessageSerializer.HeaderSize];
                    ReadExactly(candidateStream, authHeaderBuf, 0, authHeaderBuf.Length);
                    if (!BinaryMessageSerializer.TryParseHeader(authHeaderBuf, out var authHeader) ||
                        authHeader.Type != MessageTypes.AuthHandshake ||
                        authHeader.Length < BinaryMessageSerializer.HeaderSize ||
                        authHeader.Length > 4096)
                    {
                        throw new InvalidDataException("Invalid engine auth handshake frame.");
                    }

                    byte[] authPayload = new byte[authHeader.Length];
                    Array.Copy(authHeaderBuf, 0, authPayload, 0, authHeaderBuf.Length);
                    if (authHeader.Length > authHeaderBuf.Length)
                    {
                        ReadExactly(candidateStream, authPayload, authHeaderBuf.Length, authHeader.Length - authHeaderBuf.Length);
                    }

                    string providedToken = BinaryMessageSerializer.ParseAuthHandshake(authPayload);
                    byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedToken));
                    if (!CryptographicOperations.FixedTimeEquals(providedHash, expectedTokenHash))
                    {
                        throw new UnauthorizedAccessException("Engine process failed IPC token authentication.");
                    }

                    candidateStream.ReadTimeout = Timeout.Infinite;
                    _client = candidate;
                    _stream = candidateStream;
                    LogHelper.Log("[IpcConnection] Connected and authenticated engine process.");
                }
                catch
                {
                    candidate.Close();
                    _listener.Stop();
                    try { _engineProcess.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                    throw;
                }
            }
            else
            {
                _listener.Stop();
                try { _engineProcess.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                throw new TimeoutException("Timeout waiting for engine process connection.");
            }
        }

        public void Send(byte[] message)
        {
            if (!BinaryMessageSerializer.TryParseHeader(message, out var header)) return;

            LogHelper.Log($"[IpcConnection] Send: Type={header.Type}, DocumentId={header.DocumentId}, Length={header.Length}");

            // Map paths for outgoing messages
            if (header.Type == MessageTypes.LoadFile)
            {
                var localPath = BinaryMessageSerializer.ParseLoadFile(message).ToString();
                var remotePath = _pathMapper.ToRemote(localPath);
                
                byte[] newBuffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + remotePath.Length * 2];
                BinaryMessageSerializer.WriteLoadFile(newBuffer, remotePath);
                message = newBuffer;

                _pendingLoadFiles.Enqueue(localPath);
                _pathToOldIdMap[localPath] = -1;
            }
            else if (header.Type == MessageTypes.DebugStartRequest)
            {
                var localPath = BinaryMessageSerializer.ParseDebugStartRequest(message, out int docId);
                var remotePath = _pathMapper.ToRemote(localPath);

                byte[] newBuffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + remotePath.Length * 2];
                BinaryMessageSerializer.WriteDebugStartRequest(newBuffer, docId, remotePath);
                message = newBuffer;
            }
            else if (header.Type == MessageTypes.InsertText || header.Type == MessageTypes.DeleteText || header.Type == MessageTypes.BatchEditRequest)
            {
                TrackOutgoingMessage(message);
                message = RemapDocumentIdIfNeeded(message, header);
            }
            else if (header.Type == MessageTypes.SaveFile ||
                     header.Type == MessageTypes.AutocompleteRequest ||
                     header.Type == MessageTypes.HoverRequest ||
                     header.Type == MessageTypes.GotoDefinitionRequest ||
                     header.Type == MessageTypes.FindReferencesRequest ||
                     header.Type == MessageTypes.RenameRequest ||
                     header.Type == MessageTypes.DocumentSymbolsRequest ||
                     header.Type == MessageTypes.FoldingRangeRequest ||
                     header.Type == MessageTypes.FormatDocumentRequest)
            {
                message = RemapDocumentIdIfNeeded(message, header);
            }
            else if (header.Type == MessageTypes.CloseDocument)
            {
                int origDocId = header.DocumentId;
                int targetDocId = _oldToNewIdMap.TryGetValue(origDocId, out int mappedId) ? mappedId : origDocId;
                if (targetDocId != origDocId)
                {
                    message = RemapDocumentIdIfNeeded(message, header);
                }

                CleanupClosedDocumentMirror(origDocId, targetDocId);
            }

            if (_stream == null) return;

            try
            {
                lock (_writeLock)
                {
                    _stream.Write(message, 0, message.Length);
                    _stream.Flush();
                }
            }
            catch (Exception ex)
            {
                LogHelper.Log($"[IpcConnection] Socket write failed: {ex.Message}");
                HandleCrash();
            }
        }

        public IDocumentView? GetDocument(int documentId)
        {
            int lookupId = documentId;
            if (_oldToNewIdMap.TryGetValue(documentId, out int newId))
            {
                lookupId = newId;
            }
            bool exists = _documentMirrors.TryGetValue(lookupId, out var doc);
            LogHelper.Log($"[IpcConnection] GetDocument: originalId={documentId}, lookupId={lookupId}, exists={exists}, docLength={doc?.Length}");
            return doc;
        }

        private void CleanupClosedDocumentMirror(int originalDocId, int targetDocId)
        {
            _oldToNewIdMap.TryRemove(originalDocId, out _);

            if (_trackedStates.TryRemove(originalDocId, out var removedOrig))
            {
                _pathToOldIdMap.TryRemove(removedOrig.FilePath, out _);
            }
            if (targetDocId != originalDocId && _trackedStates.TryRemove(targetDocId, out var removedTarget))
            {
                _pathToOldIdMap.TryRemove(removedTarget.FilePath, out _);
            }

            if (_documentMirrors.TryRemove(targetDocId, out var targetMirror))
            {
                targetMirror.Dispose();
            }
            if (targetDocId != originalDocId && _documentMirrors.TryRemove(originalDocId, out var origMirror))
            {
                origMirror.Dispose();
            }
        }

        private void TrackOutgoingMessage(ReadOnlySpan<byte> message)
        {
            if (_isRecovering) return; // Don't record history during recovery replays

            if (!BinaryMessageSerializer.TryParseHeader(message, out var header)) return;

            if (header.Type == MessageTypes.InsertText || header.Type == MessageTypes.DeleteText || header.Type == MessageTypes.BatchEditRequest)
            {
                int docId = header.DocumentId;
                if (_trackedStates.TryGetValue(docId, out var state))
                {
                    byte[] copy = message.ToArray();
                    lock (state.EditHistory)
                    {
                        state.EditHistory.Add(copy);
                    }
                }
            }
        }

        private void ReadLoop()
        {
            byte[] headerBuffer = new byte[BinaryMessageSerializer.HeaderSize];

            while (!_disposed && !_cts.IsCancellationRequested)
            {
                try
                {
                    if (_stream == null || _client == null || !_client.Connected)
                    {
                        Thread.Sleep(100);
                        continue;
                    }

                    // Read Header
                    ReadExactly(_stream, headerBuffer, 0, headerBuffer.Length);
                    
                    if (!BinaryMessageSerializer.TryParseHeader(headerBuffer, out var header))
                    {
                        throw new InvalidDataException("IPC header parse error.");
                    }

                    const int maxIpcMessageBytes = 64 * 1024 * 1024;
                    int messageLength = header.Length;
                    if (messageLength < BinaryMessageSerializer.HeaderSize || messageLength > maxIpcMessageBytes)
                    {
                        throw new InvalidDataException($"Invalid IPC message length: {messageLength}");
                    }

                    byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(messageLength);
                    try
                    {
                        Array.Copy(headerBuffer, 0, rented, 0, headerBuffer.Length);

                        if (messageLength > headerBuffer.Length)
                        {
                            ReadExactly(_stream, rented, headerBuffer.Length, messageLength - headerBuffer.Length);
                        }

                        // Translate incoming message paths
                        byte[] translated = TranslateIncomingMessage(rented);

                        // Process incoming message locally (mirroring)
                        ProcessIncomingMessage(translated);

                        // Project LoadFileResponse to DocumentChanged for listener compatibility while keeping mirror state isolated
                        byte[] dispatched = ProjectOutgoingUiMessage(translated);

                        // Never expose a pooled ArrayPool buffer to external subscribers past finally Return(rented)
                        if (ReferenceEquals(dispatched, rented))
                        {
                            byte[] ownedCopy = new byte[messageLength];
                            Buffer.BlockCopy(rented, 0, ownedCopy, 0, messageLength);
                            dispatched = ownedCopy;
                        }

                        // Dispatch to UI listeners
                        MessageReceived?.Invoke(dispatched);
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(rented);
                    }
                }
                catch (Exception ex)
                {
                    if (!_cts.Token.IsCancellationRequested)
                    {
                        LogHelper.Log($"[IpcConnection] Socket read error: {ex.Message}");
                        HandleCrash();
                    }
                }
            }
        }

        private static byte[] ProjectOutgoingUiMessage(byte[] message)
        {
            if (!BinaryMessageSerializer.TryParseHeader(message, out var header))
                return message;

            if (header.Type == MessageTypes.LoadFileResponse)
            {
                var text = BinaryMessageSerializer.ParseLoadFileResponse(message, out int docId);
                byte[] projected = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) * 2 + text.Length * sizeof(char)];
                BinaryMessageSerializer.WriteDocumentChanged(projected, docId, 0, text.Length, 0, text);
                return projected;
            }

            return message;
        }

        private void ProcessIncomingMessage(ReadOnlySpan<byte> message)
        {
            if (!BinaryMessageSerializer.TryParseHeader(message, out var header)) return;
            LogHelper.Log($"[IpcConnection] ProcessIncomingMessage: Type={header.Type}, DocumentId={header.DocumentId}, Length={header.Length}");

            if (header.Type == MessageTypes.LoadFileResponse)
            {
                var text = BinaryMessageSerializer.ParseLoadFileResponse(message, out int docId);

                if (!_isRecovering && _pendingLoadFiles.TryDequeue(out string? filePath))
                {
                    _pathToOldIdMap[filePath] = docId;
                    _trackedStates[docId] = new DocumentState
                    {
                        OldId = docId,
                        FilePath = filePath
                    };
                }

                ReplaceLocalMirror(docId, text);
            }
            else if (header.Type == MessageTypes.DocumentChanged)
            {
                var text = BinaryMessageSerializer.ParseDocumentChanged(message, out int docId, out int offset, out int addedLength, out int deletedLength);

                // Incremental edits only: NEVER treat DocumentChanged (even at offset 0) as a file reload
                UpdateLocalMirror(docId, offset, addedLength, deletedLength, text);
            }
            else if (header.Type == MessageTypes.BatchEditResponse)
            {
                var edits = BinaryMessageSerializer.ParseBatchEditResponse(message, out int docId);
                UpdateLocalMirrorForBatch(docId, edits);
            }
        }

        private static bool ShouldDispatchMirrorToUiThread()
        {
            return Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime
                && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
        }

        private string ResolveFilePathForDoc(int docId)
        {
            if (_trackedStates.TryGetValue(docId, out var state))
            {
                return state.FilePath;
            }

            foreach (var kvp in _pathToOldIdMap)
            {
                if (kvp.Value == docId)
                {
                    return kvp.Key;
                }
            }

            return "";
        }

        private void ReplaceLocalMirror(int docId, ReadOnlySpan<char> text)
        {
            if (_disposed) return;

            if (ShouldDispatchMirrorToUiThread())
            {
                string textStr = text.ToString();
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed) return;
                    ReplaceLocalMirror(docId, textStr.AsSpan());
                });
                return;
            }

            if (_documentMirrors.TryGetValue(docId, out var existing))
            {
                existing.Dispose();
            }

            char[] mirrorBuffer = new char[text.Length];
            text.CopyTo(mirrorBuffer);
            string filePath = ResolveFilePathForDoc(docId);
            _documentMirrors[docId] = new Document(docId, new ReadOnlyMemory<char>(mirrorBuffer), filePath);
        }

        private void UpdateLocalMirror(int docId, int offset, int addedLength, int deletedLength, ReadOnlySpan<char> insertedText)
        {
            if (_disposed) return;

            if (ShouldDispatchMirrorToUiThread())
            {
                string textStr = insertedText.ToString();
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed) return;
                    UpdateLocalMirror(docId, offset, addedLength, deletedLength, textStr.AsSpan());
                });
                return;
            }

            // Incremental edit ONLY: never dispose or replace an existing mirror here.
            if (_documentMirrors.TryGetValue(docId, out var doc))
            {
                if (deletedLength > 0)
                {
                    doc.Delete(offset, deletedLength);
                }
                if (addedLength > 0)
                {
                    doc.Insert(offset, insertedText);
                }
            }
        }

        private void UpdateLocalMirrorForBatch(int docId, TextEdit[] edits)
        {
            if (_disposed) return;

            if (ShouldDispatchMirrorToUiThread())
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed) return;
                    UpdateLocalMirrorForBatch(docId, edits);
                });
                return;
            }

            LogHelper.Log($"[IpcConnection] UpdateLocalMirrorForBatch: docId={docId}, editsCount={edits.Length}, documentExists={_documentMirrors.ContainsKey(docId)}");
            if (_documentMirrors.TryGetValue(docId, out var doc))
            {
                LogHelper.Log($"[IpcConnection] UpdateLocalMirrorForBatch: doc beforeLength={doc.Length}");
                var sortedEdits = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OrderByDescending(edits, e => e.Offset));
                foreach (var edit in sortedEdits)
                {
                    LogHelper.Log($"[IpcConnection] UpdateLocalMirrorForBatch applying edit: offset={edit.Offset}, deleteLen={edit.DeleteLength}, text='{edit.Text}'");
                    if (edit.DeleteLength > 0)
                    {
                        doc.Delete(edit.Offset, edit.DeleteLength);
                    }
                    if (!string.IsNullOrEmpty(edit.Text))
                    {
                        doc.Insert(edit.Offset, edit.Text);
                    }
                }
                LogHelper.Log($"[IpcConnection] UpdateLocalMirrorForBatch: doc afterLength={doc.Length}");
            }
        }

        private void HandleCrash()
        {
            lock (_writeLock)
            {
                if (_isRecovering) return;
                _isRecovering = true;
            }

            SpanCoderDiagnostics.LogWarning("[IpcConnection] Engine process crash detected! Starting automatic recovery...");

            try
            {
                // 1. Clean up socket streams
                _stream?.Close();
                _client?.Close();
                _listener?.Stop();

                // 2. Kill crash process if lingering
                try
                {
                    if (_engineProcess != null && !_engineProcess.HasExited)
                    {
                        _engineProcess.Kill();
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[IpcConnection] Kill lingering process skipped: {ex.Message}");
                }

                // 3. Dispose and clear current document mirrors
                foreach (var doc in _documentMirrors.Values)
                {
                    doc.Dispose();
                }
                _documentMirrors.Clear();
                _oldToNewIdMap.Clear();

                // 4. Re-spawn engine and listener
                StartListenerAndSpawn();

                // 5. Replay history
                ReplayHistory();
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[IpcConnection] Crash recovery failed: {ex.Message}", ex);
            }
            finally
            {
                lock (_writeLock)
                {
                    _isRecovering = false;
                }
                SpanCoderDiagnostics.LogInformation("[IpcConnection] Recovery completed.");
            }
        }

        private void ReplayHistory()
        {
            // Replay the file load and all edits in order
            foreach (var state in _trackedStates.Values)
            {
                SpanCoderDiagnostics.LogInformation($"[IpcConnection] Replaying load for {state.FilePath}...");
                
                // Construct and send LoadFile message
                string remotePath = _pathMapper.ToRemote(state.FilePath);
                byte[] loadBuffer = new byte[BinaryMessageSerializer.HeaderSize + 4 + remotePath.Length * 2];
                BinaryMessageSerializer.WriteLoadFile(loadBuffer, remotePath);
                
                // Send synchronously to let the engine respond and allocate the document ID
                lock (_writeLock)
                {
                    _stream!.Write(loadBuffer, 0, loadBuffer.Length);
                    _stream.Flush();
                }

                // Read strictly until LoadFileResponse (never break on DocumentChanged from prior replayed edits)
                const int maxIpcMessageBytes = 64 * 1024 * 1024;
                byte[] responseHeader = new byte[BinaryMessageSerializer.HeaderSize];
                byte[] responsePayload;
                MessageHeader header;
                while (true)
                {
                    ReadExactly(_stream!, responseHeader, 0, responseHeader.Length);
                    if (!BinaryMessageSerializer.TryParseHeader(responseHeader, out header) ||
                        header.Length < BinaryMessageSerializer.HeaderSize ||
                        header.Length > maxIpcMessageBytes)
                    {
                        throw new InvalidDataException($"Invalid IPC replay frame length: {header.Length}");
                    }

                    responsePayload = new byte[header.Length];
                    Array.Copy(responseHeader, 0, responsePayload, 0, responseHeader.Length);
                    if (header.Length > responseHeader.Length)
                    {
                        ReadExactly(_stream!, responsePayload, responseHeader.Length, header.Length - responseHeader.Length);
                    }

                    if (header.Type == MessageTypes.LoadFileResponse)
                    {
                        break;
                    }

                    // Apply any interleaved DocumentChanged / BatchEditResponse from earlier replayed edits
                    if (header.Type == MessageTypes.DocumentChanged || header.Type == MessageTypes.BatchEditResponse)
                    {
                        ProcessIncomingMessage(responsePayload);
                        MessageReceived?.Invoke(responsePayload);
                    }
                }

                ReadOnlySpan<char> text = BinaryMessageSerializer.ParseLoadFileResponse(responsePayload, out int newDocId);

                // Map the old document ID to the new document ID
                _oldToNewIdMap[state.OldId] = newDocId;

                // Update the local mirror
                ReplaceLocalMirror(newDocId, text);

                // Replay the edits
                SpanCoderDiagnostics.LogInformation($"[IpcConnection] Replaying {state.EditHistory.Count} edits for {state.FilePath}...");
                lock (state.EditHistory)
                {
                    foreach (var editPacket in state.EditHistory)
                    {
                        // Overwrite document ID in header with newDocId (DocumentId is at offset 5 in MessageHeader layout)
                        // Wait, MessageHeader: Type (offset 0), Length (offset 1, 4 bytes), DocumentId (offset 5, 4 bytes)
                        byte[] newDocIdBytes = BitConverter.GetBytes(newDocId);
                        Array.Copy(newDocIdBytes, 0, editPacket, 5, 4);

                        // Send to socket
                        lock (_writeLock)
                        {
                            _stream!.Write(editPacket, 0, editPacket.Length);
                            _stream.Flush();
                        }
                    }
                }
            }
        }

        private byte[] RemapDocumentIdIfNeeded(byte[] message, MessageHeader header)
        {
            if (header.DocumentId <= 0 ||
                !_oldToNewIdMap.TryGetValue(header.DocumentId, out int mappedId) ||
                mappedId == header.DocumentId ||
                message.Length < BinaryMessageSerializer.HeaderSize)
            {
                return message;
            }

            byte[] remapped = (byte[])message.Clone();
            BitConverter.TryWriteBytes(remapped.AsSpan(5, 4), mappedId);
            return remapped;
        }

        public void SimulateEngineCrash()
        {
            try
            {
                _engineProcess?.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                SpanCoderDiagnostics.LogDebug($"[IpcConnection] SimulateEngineCrash kill skipped: {ex.Message}");
            }
        }

        private string GetEngineExecutable(out string arguments, int port)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            
            // 1. Check native binary in current directory
            string nativeExe = Path.Combine(baseDir, "SpanCoder.Engine.exe");
            if (!File.Exists(nativeExe))
            {
                nativeExe = Path.Combine(baseDir, "SpanCoder.Engine"); // Linux
            }
            
            if (File.Exists(nativeExe))
            {
                arguments = $"--port {port}";
                return nativeExe;
            }

            // 2. Check DLL in current directory
            string dllPath = Path.Combine(baseDir, "SpanCoder.Engine.dll");
            if (File.Exists(dllPath))
            {
                arguments = $"\"{dllPath}\" --port {port}";
                return "dotnet";
            }

            // 3. Fallback: navigate up to find project path for dev "dotnet run"
            string? dir = baseDir;
            for (int i = 0; i < 5 && dir != null; i++)
            {
                string projectDir = Path.Combine(dir, "src", "SpanCoder.Engine");
                if (Directory.Exists(projectDir))
                {
                    arguments = $"run --project \"{Path.Combine(projectDir, "SpanCoder.Engine.csproj")}\" -- --port {port}";
                    return "dotnet";
                }
                dir = Path.GetDirectoryName(dir);
            }

            arguments = $"run --project src/SpanCoder.Engine/SpanCoder.Engine.csproj -- --port {port}";
            return "dotnet";
        }

        private static void ReadExactly(NetworkStream stream, byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, offset + totalRead, count - totalRead);
                if (read <= 0)
                    throw new IOException("Socket closed prematurely");
                totalRead += read;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            _stream?.Close();
            _client?.Close();
            _listener?.Stop();

            try
            {
                if (_engineProcess != null && !_engineProcess.HasExited)
                {
                    _engineProcess.Kill();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                SpanCoderDiagnostics.LogDebug($"[IpcConnection] Dispose kill skipped: {ex.Message}");
            }
            finally
            {
                _engineProcess?.Dispose();
                _engineProcess = null;
            }

            foreach (var doc in _documentMirrors.Values)
            {
                doc.Dispose();
            }
            _documentMirrors.Clear();

            try { _cts.Dispose(); } catch (ObjectDisposedException) { }
        }

        private byte[] TranslateIncomingMessage(byte[] message)
        {
            if (!BinaryMessageSerializer.TryParseHeader(message, out var header)) return message;

            if (header.Type == MessageTypes.GotoDefinitionResponse)
            {
                var remotePath = BinaryMessageSerializer.ParseGotoDefinitionResponse(message, out int docId, out int offset, out int line, out int character);
                var localPath = _pathMapper.ToLocal(remotePath);
                
                byte[] newBuffer = new byte[BinaryMessageSerializer.HeaderSize + 12 + localPath.Length * 2];
                BinaryMessageSerializer.WriteGotoDefinitionResponse(newBuffer, docId, offset, localPath, line, character);
                return newBuffer;
            }
            else if (header.Type == MessageTypes.FindReferencesResponse)
            {
                var items = BinaryMessageSerializer.ParseFindReferencesResponse(message, out int docId, out int offset);
                var mappedItems = new List<ReferenceItem>();
                foreach (var item in items)
                {
                    mappedItems.Add(new ReferenceItem
                    {
                        FilePath = _pathMapper.ToLocal(item.FilePath),
                        Line = item.Line,
                        Character = item.Character
                    });
                }
                
                int bodyLen = sizeof(int);
                for (int i = 0; i < mappedItems.Count; i++)
                {
                    bodyLen += sizeof(int) + mappedItems[i].FilePath.Length * sizeof(char) + sizeof(int) + sizeof(int);
                }
                
                byte[] newBuffer = new byte[BinaryMessageSerializer.HeaderSize + bodyLen];
                BinaryMessageSerializer.WriteFindReferencesResponse(newBuffer, docId, offset, mappedItems.ToArray());
                return newBuffer;
            }
            else if (header.Type == MessageTypes.DebugStateReport)
            {
                BinaryMessageSerializer.ParseDebugStateReport(message, out int docId, out var stackFrames, out var variables);
                var mappedFrames = new List<string>();
                foreach (var frame in stackFrames)
                {
                    mappedFrames.Add(_pathMapper.TranslateFrame(frame));
                }
                
                int bodyLen = sizeof(int);
                for (int i = 0; i < mappedFrames.Count; i++) bodyLen += sizeof(int) + mappedFrames[i].Length * sizeof(char);
                bodyLen += sizeof(int);
                for (int i = 0; i < variables.Count; i++) bodyLen += sizeof(int) + variables[i].Length * sizeof(char);
                
                byte[] newBuffer = new byte[BinaryMessageSerializer.HeaderSize + bodyLen];
                BinaryMessageSerializer.WriteDebugStateReport(newBuffer, docId, mappedFrames, variables);
                return newBuffer;
            }

            return message;
        }
    }
}
