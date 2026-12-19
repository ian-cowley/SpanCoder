using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Engine
{
    public partial class EngineHost : IEngineConnection
    {
        private readonly Channel<byte[]> _inputChannel;
        private readonly ConcurrentDictionary<int, Document> _documents;
        private readonly ConcurrentQueue<Action> _workerActions = new();
        private const byte InternalWorkerActionMessageType = 250;
        private readonly Thread _workerThread;
        private readonly CancellationTokenSource _cts;
        private int _nextDocumentId = 1;
        private readonly ConcurrentDictionary<string, LspClient> _lspClients = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, LspExtensionSlot> _lspSlots = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lspLifecycleLock = new();
        private volatile bool _stopped;
        private DapClient? _dapClient;
        private readonly AiAgentCoordinator _aiCoordinator;
        private string? _allowedWorkspaceRoot;

        public string? AllowedWorkspaceRoot
        {
            get => _allowedWorkspaceRoot;
            set
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    _allowedWorkspaceRoot = null;
                    return;
                }
                _allowedWorkspaceRoot = Path.TrimEndingDirectorySeparator(PathSafety.ResolveCanonicalPath(value));
                _aiCoordinator.SetWorkspaceRoot(_allowedWorkspaceRoot);
            }
        }

        private bool IsPathAllowed(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains('\0'))
                return false;

            string? root = _allowedWorkspaceRoot;
            if (string.IsNullOrEmpty(root))
                return true;

            return PathSafety.IsPathInsideRoot(root, filePath);
        }

        public ChannelWriter<byte[]> Input => _inputChannel.Writer;

        public event Action<byte[]>? MessageReceived;

        public void Send(byte[] message)
        {
            _inputChannel.Writer.TryWrite(message);
        }

        IDocumentView? IEngineConnection.GetDocument(int documentId)
        {
            _documents.TryGetValue(documentId, out var doc);
            return doc;
        }

        private void Log(string message)
        {
            SpanCoderDiagnostics.LogInformation($"[EngineHost] {message}");
        }

        public EngineHost()
        {
            Log("EngineHost initializing...");
            _inputChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _documents = new ConcurrentDictionary<int, Document>();
            _cts = new CancellationTokenSource();
            _aiCoordinator = new AiAgentCoordinator(responsePayload => MessageReceived?.Invoke(responsePayload));
            _workerThread = new Thread(ProcessLoop)
            {
                IsBackground = true,
                Name = "SpanCoder.Engine.Worker"
            };
        }

        public void Start()
        {
            _workerThread.Start();
        }

        public void Stop()
        {
            _stopped = true;
            _cts.Cancel();
            _inputChannel.Writer.TryComplete();
            if ((_workerThread.ThreadState & System.Threading.ThreadState.Unstarted) == 0)
            {
                _workerThread.Join(2000);
            }

            StopLspSlots();

            _dapClient?.Dispose();
            _dapClient = null;
            foreach (var client in _lspClients.Values)
            {
                client.Dispose();
            }
            _lspClients.Clear();
            foreach (var doc in _documents.Values)
            {
                doc.Dispose();
            }
            _documents.Clear();
        }

        public Document? GetDocument(int documentId)
        {
            _documents.TryGetValue(documentId, out var doc);
            return doc;
        }

        private void ProcessLoop()
        {
            var reader = _inputChannel.Reader;
            var token = _cts.Token;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    // Synchronously read or wait for a message
                    if (!reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult())
                        break;

                    while (reader.TryRead(out var message))
                    {
                        ProcessMessage(message);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[EngineHost] Error in process loop: {ex}");
                }
            }
        }

        private void ProcessMessage(ReadOnlySpan<byte> message)
        {
            if (!BinaryMessageSerializer.TryParseHeader(message, out var header))
            {
                Log("ProcessMessage: Failed to parse message header.");
                return;
            }

            Log($"ProcessMessage: type={header.Type}, docId={header.DocumentId}, offset={header.Offset}");
            switch (header.Type)
            {
                case MessageTypes.LoadFile:
                    HandleLoadFile(message);
                    break;

                case MessageTypes.CloseDocument:
                    HandleCloseDocument(header);
                    break;

                case MessageTypes.SaveFile:
                    HandleSaveFile(header);
                    break;

                case MessageTypes.InsertText:
                    HandleInsertText(message);
                    break;

                case MessageTypes.DeleteText:
                    HandleDeleteText(message);
                    break;

                case MessageTypes.BatchEditRequest:
                    HandleBatchEditRequest(message);
                    break;

                case MessageTypes.AutocompleteRequest:
                case MessageTypes.HoverRequest:
                case MessageTypes.GotoDefinitionRequest:
                case MessageTypes.FindReferencesRequest:
                case MessageTypes.RenameRequest:
                case MessageTypes.DocumentSymbolsRequest:
                case MessageTypes.FoldingRangeRequest:
                case MessageTypes.CommandRequest:
                case MessageTypes.DebugStartRequest:
                case MessageTypes.DebugStopRequest:
                case MessageTypes.DebugStepOverRequest:
                case MessageTypes.DebugStepIntoRequest:
                case MessageTypes.DebugStepOutRequest:
                case MessageTypes.DebugContinueRequest:
                case MessageTypes.DebugSetBreakpointsRequest:
                    HandleLspDapMessage(header, message);
                    break;

                case MessageTypes.AiChatRequest:
                    {
                        string requestJson = BinaryMessageSerializer.ParseStringPayload(message);
                        _aiCoordinator.StartRequest(requestJson);
                        break;
                    }

                case MessageTypes.AiStopCommand:
                    {
                        _aiCoordinator.StopActiveRequest();
                        break;
                    }

                case MessageTypes.AiToolApproval:
                    {
                        string approvalJson = BinaryMessageSerializer.ParseStringPayload(message);
                        _aiCoordinator.HandleToolApproval(approvalJson);
                        break;
                    }

                case InternalWorkerActionMessageType:
                    {
                        while (_workerActions.TryDequeue(out var action))
                        {
                            action();
                        }
                        break;
                    }
            }
        }

        private void EnqueueWorkerAction(Action action)
        {
            if (_stopped || _cts.IsCancellationRequested)
                return;

            _workerActions.Enqueue(action);
            byte[] wakeFrame = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteHeader(wakeFrame, InternalWorkerActionMessageType, wakeFrame.Length, 0, 0);
            _inputChannel.Writer.TryWrite(wakeFrame);
        }

        private void HandleCloseDocument(MessageHeader header)
        {
            int docId = header.DocumentId;
            if (_documents.TryRemove(docId, out var doc))
            {
                doc.Dispose();
                Log($"ProcessMessage CloseDocument: Closed and disposed docId={docId}");
            }
        }

        private void HandleLoadFile(ReadOnlySpan<byte> message)
        {
            var filePathSpan = BinaryMessageSerializer.ParseLoadFile(message);
            string filePath = filePathSpan.ToString();
            Log($"ProcessMessage LoadFile: filePath={filePath}");

            if (!IsPathAllowed(filePath))
            {
                SendEngineError(0, $"Access denied: path '{filePath}' is outside the allowed workspace root.");
                return;
            }

            if (!TryReadFileContent(filePath, out ReadOnlyMemory<char> initialText, out string? readError))
            {
                SendEngineError(0, readError ?? $"Failed to read file '{filePath}'.");
                return;
            }

            int docId = _nextDocumentId++;
            var doc = new Document(docId, initialText, filePath);
            _documents[docId] = doc;
            Log($"ProcessMessage LoadFile: Created Document docId={docId}, filePath={filePath}, length={initialText.Length}");

            // Emit LoadFileResponse (explicit file load frame; distinct from incremental DocumentChanged)
            byte[] responseBuffer = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + initialText.Length * sizeof(char)];
            BinaryMessageSerializer.WriteLoadFileResponse(responseBuffer, docId, initialText.Span);
            MessageReceived?.Invoke(responseBuffer);

            // Queue LSP startup + didOpen off EngineHost.Worker so file loads never stall
            Log($"ProcessMessage LoadFile: Queueing async LSP didOpen for {filePath}...");
            EnqueueLspDidOpen(filePath, initialText.ToString());
        }

        private void SendEngineError(int docId, string errorMessage)
        {
            SpanCoderDiagnostics.LogWarning($"[EngineHost] {errorMessage}");
            byte[] buf = new byte[BinaryMessageSerializer.HeaderSize + 8 + errorMessage.Length * sizeof(char)];
            int len = BinaryMessageSerializer.WriteStringPayload(buf, MessageTypes.EngineError, errorMessage);
            byte[] trimmed = new byte[len];
            Array.Copy(buf, 0, trimmed, 0, len);
            MessageReceived?.Invoke(trimmed);
        }

        private void HandleSaveFile(MessageHeader header)
        {
            int docId = header.DocumentId;
            Log($"ProcessMessage SaveFile: docId={docId}");
            if (_documents.TryGetValue(docId, out var doc))
            {
                if (!IsPathAllowed(doc.FilePath))
                {
                    SendEngineError(docId, $"Access denied: cannot save '{doc.FilePath}' outside the allowed workspace root.");
                    return;
                }
                try
                {
                    string text = doc.GetFullText();
                    bool alreadyMatchesDisk = false;
                    if (File.Exists(doc.FilePath))
                    {
                        try
                        {
                            using var fs = new FileStream(doc.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                            alreadyMatchesDisk = string.Equals(sr.ReadToEnd(), text, StringComparison.Ordinal);
                        }
                        catch (IOException)
                        {
                            alreadyMatchesDisk = false;
                        }
                    }

                    if (!alreadyMatchesDisk)
                    {
                        string? dir = Path.GetDirectoryName(doc.FilePath);
                        if (string.IsNullOrEmpty(dir))
                        {
                            dir = ".";
                        }
                        Directory.CreateDirectory(dir);
                        string tempPath = Path.Combine(dir, $".{Path.GetFileName(doc.FilePath)}.{Guid.NewGuid():N}.tmp");
                        try
                        {
                            File.WriteAllText(tempPath, text);
                            File.Move(tempPath, doc.FilePath, overwrite: true);
                        }
                        catch
                        {
                            try
                            {
                                if (File.Exists(tempPath)) File.Delete(tempPath);
                            }
                            catch
                            {
                                // Best effort temp cleanup
                            }
                            throw;
                        }
                    }
                    Log($"ProcessMessage SaveFile: Saved {doc.FilePath}");

                    // Send response back
                    byte[] responseBuffer = new byte[BinaryMessageSerializer.HeaderSize];
                    BinaryMessageSerializer.WriteSaveFileResponse(responseBuffer, docId);
                    MessageReceived?.Invoke(responseBuffer);
                }
                catch (Exception ex)
                {
                    Log($"ProcessMessage SaveFile failed: {ex.Message}");
                }
            }
        }

        private static (int Line, int Character) GetLspPosition(Document doc, int offset) =>
            doc.GetLineAndColumnFromOffset(offset);

        private static void NotifyLspFullDocumentPooled(LspClient lspClient, Document doc)
        {
            char[] rented = doc.RentFullText(out int length);
            try
            {
                lspClient.NotifyDidChange(doc.FilePath, rented.AsSpan(0, length));
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }

        private void HandleInsertText(ReadOnlySpan<byte> message)
        {
            var text = BinaryMessageSerializer.ParseInsertText(message, out int docId, out int offset);
            if (_documents.TryGetValue(docId, out var doc))
            {
                var (startLine, startChar) = GetLspPosition(doc, offset);
                doc.Insert(offset, text);

                // Echo back change
                byte[] responseBuffer = new byte[BinaryMessageSerializer.HeaderSize + 8 + text.Length * 2];
                BinaryMessageSerializer.WriteDocumentChanged(responseBuffer, docId, offset, text.Length, 0, text);
                MessageReceived?.Invoke(responseBuffer);

                // Queue LSP notification off EngineHost.Worker
                var change = new LspContentChange(startLine, startChar, startLine, startChar, text.ToString());
                EnqueueLspDidChange(doc, new[] { change });
            }
        }

        private void HandleDeleteText(ReadOnlySpan<byte> message)
        {
            int length = BinaryMessageSerializer.ParseDeleteText(message, out int docId, out int offset);
            if (_documents.TryGetValue(docId, out var doc))
            {
                var (startLine, startChar) = GetLspPosition(doc, offset);
                var (endLine, endChar) = GetLspPosition(doc, offset + length);
                doc.Delete(offset, length);

                // Echo back change
                byte[] responseBuffer = new byte[BinaryMessageSerializer.HeaderSize + 8];
                BinaryMessageSerializer.WriteDocumentChanged(responseBuffer, docId, offset, 0, length, ReadOnlySpan<char>.Empty);
                MessageReceived?.Invoke(responseBuffer);

                // Queue LSP notification off EngineHost.Worker
                var change = new LspContentChange(startLine, startChar, endLine, endChar, "");
                EnqueueLspDidChange(doc, new[] { change });
            }
        }

        private void HandleBatchEditRequest(ReadOnlySpan<byte> message)
        {
            var edits = BinaryMessageSerializer.ParseBatchEditRequest(message, out int docId);
            LogHelper.Log($"[EngineHost] ProcessMessage BatchEditRequest: docId={docId}, editsCount={edits.Length}");
            if (_documents.TryGetValue(docId, out var doc))
            {
                LogHelper.Log($"[EngineHost] BatchEditRequest: doc beforeLength={doc.Length}");
                // Sort edits in descending order of offset so they do not shift each other's offsets
                var sortedEdits = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OrderByDescending(edits, e => e.Offset));
                var lspChanges = new LspContentChange[sortedEdits.Length];
                for (int i = 0; i < sortedEdits.Length; i++)
                {
                    var edit = sortedEdits[i];
                    var (startLine, startChar) = GetLspPosition(doc, edit.Offset);
                    var (endLine, endChar) = edit.DeleteLength > 0
                        ? GetLspPosition(doc, edit.Offset + edit.DeleteLength)
                        : (startLine, startChar);
                    lspChanges[i] = new LspContentChange(startLine, startChar, endLine, endChar, edit.Text ?? "");

                    LogHelper.Log($"[EngineHost] BatchEditRequest applying edit: offset={edit.Offset}, deleteLen={edit.DeleteLength}, text='{edit.Text}'");
                    if (edit.DeleteLength > 0)
                    {
                        doc.Delete(edit.Offset, edit.DeleteLength);
                    }
                    if (!string.IsNullOrEmpty(edit.Text))
                    {
                        doc.Insert(edit.Offset, edit.Text);
                    }
                }

                // Echo back change
                int textEditsBytes = 0;
                foreach (var edit in edits)
                {
                    textEditsBytes += sizeof(int) * 3;
                    if (edit.Text != null)
                    {
                        textEditsBytes += edit.Text.Length * sizeof(char);
                    }
                }
                int responseLen = BinaryMessageSerializer.HeaderSize + sizeof(int) + textEditsBytes;
                byte[] responseBuffer = new byte[responseLen];
                BinaryMessageSerializer.WriteBatchEditResponse(responseBuffer, docId, edits);
                LogHelper.Log($"[EngineHost] BatchEditRequest: sending BatchEditResponse ({responseBuffer.Length} bytes), doc afterLength={doc.Length}");
                MessageReceived?.Invoke(responseBuffer);

                // Queue LSP notification off EngineHost.Worker
                EnqueueLspDidChange(doc, lspChanges);
            }
        }

        internal static ReadOnlyMemory<char> ReadFileContent(string filePath)
        {
            if (TryReadFileContent(filePath, out var content, out _))
                return content;
            return ReadOnlyMemory<char>.Empty;
        }

        internal static bool TryReadFileContent(string filePath, out ReadOnlyMemory<char> content, out string? error)
        {
            content = ReadOnlyMemory<char>.Empty;
            error = null;
            if (!File.Exists(filePath))
            {
                if (Directory.Exists(filePath))
                {
                    error = $"Error reading file '{filePath}': path is a directory.";
                    return false;
                }
                return true;
            }

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536, FileOptions.SequentialScan);
                long fileLength = fs.Length;
                if (fileLength == 0)
                    return true;
                if (fileLength > int.MaxValue)
                    throw new IOException("File too large");

                // Detect BOM for UTF-16 LE / BE / UTF-32 / UTF-8 in a single streaming pass (eliminates two-pass TOCTOU).
                Span<byte> bom = stackalloc byte[4];
                int bomRead = fs.Read(bom);
                Encoding encoding = Encoding.UTF8;
                int bomBytes = 0;

                if (bomRead >= 4 && bom[0] == 0x00 && bom[1] == 0x00 && bom[2] == 0xFE && bom[3] == 0xFF)
                {
                    encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
                    bomBytes = 4;
                }
                else if (bomRead >= 4 && bom[0] == 0xFF && bom[1] == 0xFE && bom[2] == 0x00 && bom[3] == 0x00)
                {
                    encoding = new UTF32Encoding(bigEndian: false, byteOrderMark: true);
                    bomBytes = 4;
                }
                else if (bomRead >= 3 && bom[0] == 0xEF && bom[1] == 0xBB && bom[2] == 0xBF)
                {
                    encoding = Encoding.UTF8;
                    bomBytes = 3;
                }
                else if (bomRead >= 2 && bom[0] == 0xFF && bom[1] == 0xFE)
                {
                    encoding = Encoding.Unicode;
                    bomBytes = 2;
                }
                else if (bomRead >= 2 && bom[0] == 0xFE && bom[1] == 0xFF)
                {
                    encoding = Encoding.BigEndianUnicode;
                    bomBytes = 2;
                }

                fs.Position = bomBytes;
                using var reader = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);
                string text = reader.ReadToEnd();
                content = text.AsMemory();
                return true;
            }
            catch (Exception ex)
            {
                error = $"Error reading file '{filePath}': {ex.Message}";
                SpanCoderDiagnostics.LogError($"[EngineHost] {error}");
                return false;
            }
        }
    }
}
