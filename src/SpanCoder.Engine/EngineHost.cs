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

            int docId = _nextDocumentId++;
            ReadOnlyMemory<char> initialText = ReadFileContent(filePath);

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

        private void HandleSaveFile(MessageHeader header)
        {
            int docId = header.DocumentId;
            Log($"ProcessMessage SaveFile: docId={docId}");
            if (_documents.TryGetValue(docId, out var doc))
            {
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
            if (!File.Exists(filePath))
                return ReadOnlyMemory<char>.Empty;

            try
            {
                using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.SequentialScan);
                long fileLength = RandomAccess.GetLength(handle);
                if (fileLength == 0)
                    return ReadOnlyMemory<char>.Empty;
                if (fileLength > int.MaxValue)
                    throw new IOException("File too large");

                const int chunkSize = 65536;
                byte[] rentedChunk = ArrayPool<byte>.Shared.Rent(chunkSize);
                try
                {
                    Decoder countDecoder = Encoding.UTF8.GetDecoder();
                    long offset = 0;
                    int totalChars = 0;
                    bool checkedBom = false;

                    while (offset < fileLength)
                    {
                        int toRead = (int)Math.Min(chunkSize, fileLength - offset);
                        int read = RandomAccess.Read(handle, rentedChunk.AsSpan(0, toRead), offset);
                        if (read <= 0) break;

                        int startIdx = 0;
                        if (!checkedBom)
                        {
                            checkedBom = true;
                            if (read >= 3 && rentedChunk[0] == 0xEF && rentedChunk[1] == 0xBB && rentedChunk[2] == 0xBF)
                            {
                                startIdx = 3;
                            }
                        }

                        bool isLast = offset + read >= fileLength;
                        if (read > startIdx)
                        {
                            totalChars += countDecoder.GetCharCount(rentedChunk.AsSpan(startIdx, read - startIdx), flush: isLast);
                        }
                        offset += read;
                    }

                    if (totalChars == 0)
                        return ReadOnlyMemory<char>.Empty;

                    char[] result = new char[totalChars];
                    Decoder decodeDecoder = Encoding.UTF8.GetDecoder();
                    offset = 0;
                    int charPos = 0;
                    checkedBom = false;

                    while (offset < fileLength)
                    {
                        int toRead = (int)Math.Min(chunkSize, fileLength - offset);
                        int read = RandomAccess.Read(handle, rentedChunk.AsSpan(0, toRead), offset);
                        if (read <= 0) break;

                        int startIdx = 0;
                        if (!checkedBom)
                        {
                            checkedBom = true;
                            if (read >= 3 && rentedChunk[0] == 0xEF && rentedChunk[1] == 0xBB && rentedChunk[2] == 0xBF)
                            {
                                startIdx = 3;
                            }
                        }

                        bool isLast = offset + read >= fileLength;
                        if (read > startIdx)
                        {
                            charPos += decodeDecoder.GetChars(
                                rentedChunk.AsSpan(startIdx, read - startIdx),
                                result.AsSpan(charPos),
                                flush: isLast);
                        }
                        offset += read;
                    }

                    return new ReadOnlyMemory<char>(result, 0, charPos);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rentedChunk);
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[EngineHost] Error reading file {filePath}: {ex.Message}");
                return ReadOnlyMemory<char>.Empty;
            }
        }
    }
}
