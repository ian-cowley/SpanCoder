using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using SpanCoder.App;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class IpcAndEngineHardeningTests
    {
        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "spancoder_ipc_hardening_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void CleanupDir(string dir)
        {
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }

        private static bool WaitForCondition(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(15);
            }
            return condition();
        }

        private static bool WaitForUiCondition(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                if (condition()) return true;
                Thread.Sleep(15);
            }
            Dispatcher.UIThread.RunJobs();
            return condition();
        }

        [Fact]
        public void LoadFileResponse_RoundTripsEmptyAndMultiLineUnicode_AndRejectsMalformedFrames()
        {
            // 1. Empty payload round-trip
            byte[] emptyBuf = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int)];
            int emptyLen = BinaryMessageSerializer.WriteLoadFileResponse(emptyBuf, 7, ReadOnlySpan<char>.Empty);
            Assert.Equal(emptyBuf.Length, emptyLen);
            Assert.True(BinaryMessageSerializer.TryParseHeader(emptyBuf.AsSpan(0, emptyLen), out var emptyHeader));
            Assert.Equal(MessageTypes.LoadFileResponse, emptyHeader.Type);
            Assert.Equal(7, emptyHeader.DocumentId);
            var parsedEmpty = BinaryMessageSerializer.ParseLoadFileResponse(emptyBuf.AsSpan(0, emptyLen), out int emptyDocId);
            Assert.Equal(7, emptyDocId);
            Assert.True(parsedEmpty.IsEmpty);

            // 2. Multi-line Unicode payload round-trip
            const string content = "Line 1: αβγ\nLine 2: 🚀 SpanCoder\nLine 3: end";
            byte[] buf = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + content.Length * sizeof(char)];
            int written = BinaryMessageSerializer.WriteLoadFileResponse(buf, 42, content.AsSpan());
            Assert.Equal(buf.Length, written);
            Assert.True(BinaryMessageSerializer.TryParseHeader(buf.AsSpan(0, written), out var header));
            Assert.Equal(MessageTypes.LoadFileResponse, header.Type);
            Assert.Equal(42, header.DocumentId);

            var parsed = BinaryMessageSerializer.ParseLoadFileResponse(buf.AsSpan(0, written), out int parsedDocId);
            Assert.Equal(42, parsedDocId);
            Assert.Equal(content, parsed.ToString());

            // 3. Truncated / negative / oversized lengths throw InvalidDataException
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseLoadFileResponse(buf.AsSpan(0, 4), out _));

            byte[] negLenBuf = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int)];
            BinaryMessageSerializer.WriteHeader(negLenBuf, MessageTypes.LoadFileResponse, negLenBuf.Length, 1, 0);
            BitConverter.TryWriteBytes(negLenBuf.AsSpan(BinaryMessageSerializer.HeaderSize, sizeof(int)), -1);
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseLoadFileResponse(negLenBuf, out _));

            byte[] hugeLenBuf = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + 4];
            BinaryMessageSerializer.WriteHeader(hugeLenBuf, MessageTypes.LoadFileResponse, hugeLenBuf.Length, 1, 0);
            BitConverter.TryWriteBytes(hugeLenBuf.AsSpan(BinaryMessageSerializer.HeaderSize, sizeof(int)), 5000);
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseLoadFileResponse(hugeLenBuf, out _));
        }

        [Fact]
        public void EngineHost_LoadFile_EmitsLoadFileResponse_WhileOffsetZeroInsertEmitsDocumentChanged()
        {
            string tempDir = CreateTempDir();
            string filePath = Path.Combine(tempDir, "protocol_distinction.cs");
            const string original = "namespace Demo {\n    int value = 1;\n}";
            File.WriteAllText(filePath, original);

            var engine = new EngineHost();
            var receivedTypes = new ConcurrentQueue<(byte Type, int DocId, int Offset, int Added, int Deleted, string Text)>();
            engine.MessageReceived += msg =>
            {
                if (!BinaryMessageSerializer.TryParseHeader(msg, out var header)) return;
                if (header.Type == MessageTypes.LoadFileResponse)
                {
                    var text = BinaryMessageSerializer.ParseLoadFileResponse(msg, out int docId);
                    receivedTypes.Enqueue((header.Type, docId, 0, text.Length, 0, text.ToString()));
                }
                else if (header.Type == MessageTypes.DocumentChanged)
                {
                    var text = BinaryMessageSerializer.ParseDocumentChanged(msg, out int docId, out int offset, out int added, out int deleted);
                    receivedTypes.Enqueue((header.Type, docId, offset, added, deleted, text.ToString()));
                }
            };

            try
            {
                engine.Start();

                byte[] loadMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + filePath.Length * sizeof(char)];
                BinaryMessageSerializer.WriteLoadFile(loadMsg, filePath);
                engine.Send(loadMsg);

                Assert.True(WaitForCondition(() => !receivedTypes.IsEmpty), "Expected LoadFileResponse from EngineHost.");
                Assert.True(receivedTypes.TryDequeue(out var loadEvt));
                Assert.Equal(MessageTypes.LoadFileResponse, loadEvt.Type);
                Assert.Equal(original, loadEvt.Text);
                Assert.True(loadEvt.DocId > 0);

                // Now insert at offset 0 (Line 1, Col 1)
                const string prefix = "// header\n";
                byte[] insertMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + prefix.Length * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(insertMsg, loadEvt.DocId, 0, prefix);
                engine.Send(insertMsg);

                Assert.True(WaitForCondition(() => !receivedTypes.IsEmpty), "Expected DocumentChanged from EngineHost.");
                Assert.True(receivedTypes.TryDequeue(out var editEvt));
                Assert.Equal(MessageTypes.DocumentChanged, editEvt.Type);
                Assert.Equal(loadEvt.DocId, editEvt.DocId);
                Assert.Equal(0, editEvt.Offset);
                Assert.Equal(prefix.Length, editEvt.Added);
                Assert.Equal(0, editEvt.Deleted);
                Assert.Equal(prefix, editEvt.Text);

                var doc = engine.GetDocument(loadEvt.DocId);
                Assert.NotNull(doc);
                Assert.Equal(prefix + original, doc!.GetFullText());
            }
            finally
            {
                engine.Stop();
                CleanupDir(tempDir);
            }
        }

        [Fact]
        public async Task IpcEngineConnection_OffsetZeroEdits_MidFileEdits_BatchEdit_AndSave_PreserveFullFile()
        {
            string tempDir = CreateTempDir();
            string filePath = Path.Combine(tempDir, "offset_zero_mirror_test.txt");
            const string original = "Line 1: alpha\nLine 2: beta\nLine 3: gamma\nLine 4: delta";
            File.WriteAllText(filePath, original, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            using var connection = new IpcEngineConnection();
            int loadedDocId = -1;
            int changeCount = 0;
            bool batchDone = false;
            bool saveDone = false;

            connection.MessageReceived += msg =>
            {
                if (!BinaryMessageSerializer.TryParseHeader(msg, out var header)) return;
                if (header.Type == MessageTypes.DocumentChanged)
                {
                    BinaryMessageSerializer.ParseDocumentChanged(msg, out int docId, out _, out _, out _);
                    if (loadedDocId < 0)
                    {
                        loadedDocId = docId;
                    }
                    else
                    {
                        Interlocked.Increment(ref changeCount);
                    }
                }
                else if (header.Type == MessageTypes.BatchEditResponse)
                {
                    batchDone = true;
                }
                else if (header.Type == MessageTypes.SaveFileResponse)
                {
                    saveDone = true;
                }
            };

            try
            {
                connection.Start();

                // 1. Load multi-line file
                byte[] loadMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + filePath.Length * sizeof(char)];
                BinaryMessageSerializer.WriteLoadFile(loadMsg, filePath);
                connection.Send(loadMsg);

                Assert.True(WaitForCondition(() => loadedDocId > 0, 8000), "Load response was not received from IPC engine.");
                Assert.True(WaitForCondition(() => connection.GetDocument(loadedDocId) != null, 3000), "Local mirror was not created.");
                Assert.Equal(original, ((Document)connection.GetDocument(loadedDocId)!).GetFullText());

                // 2. Single-char insert at offset 0 (Line 1, Col 1) — previously triggered the mirror-wipe bug!
                byte[] ins1 = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(ins1, loadedDocId, 0, "X");
                connection.Send(ins1);

                Assert.True(WaitForCondition(() => Volatile.Read(ref changeCount) >= 1, 5000), "First offset-0 insert echo not received.");
                string afterSingleInsert = ((Document)connection.GetDocument(loadedDocId)!).GetFullText();
                Assert.Equal("X" + original, afterSingleInsert);

                // 3. Multi-char insert at offset 0 (Line 1, Col 1)
                const string headerPrefix = "// top\n";
                byte[] ins2 = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + headerPrefix.Length * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(ins2, loadedDocId, 0, headerPrefix);
                connection.Send(ins2);

                Assert.True(WaitForCondition(() => Volatile.Read(ref changeCount) >= 2, 5000), "Second offset-0 insert echo not received.");
                string expected = headerPrefix + "X" + original;
                Assert.Equal(expected, ((Document)connection.GetDocument(loadedDocId)!).GetFullText());

                // 4. Mid-file insert and delete
                int betaIdx = expected.IndexOf("beta", StringComparison.Ordinal);
                Assert.True(betaIdx > 0);
                const string midInsert = "SUPER_";
                byte[] insMid = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + midInsert.Length * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(insMid, loadedDocId, betaIdx, midInsert);
                connection.Send(insMid);

                Assert.True(WaitForCondition(() => Volatile.Read(ref changeCount) >= 3, 5000), "Mid-file insert echo not received.");
                expected = expected.Insert(betaIdx, midInsert);
                Assert.Equal(expected, ((Document)connection.GetDocument(loadedDocId)!).GetFullText());

                int gammaIdx = expected.IndexOf("gamma", StringComparison.Ordinal);
                Assert.True(gammaIdx > 0);
                byte[] delMid = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int)];
                BinaryMessageSerializer.WriteDeleteText(delMid, loadedDocId, gammaIdx, 5);
                connection.Send(delMid);

                Assert.True(WaitForCondition(() => Volatile.Read(ref changeCount) >= 4, 5000), "Mid-file delete echo not received.");
                expected = expected.Remove(gammaIdx, 5).Insert(gammaIdx, "");
                Assert.Equal(expected, ((Document)connection.GetDocument(loadedDocId)!).GetFullText());

                // 5. Batch edit
                int deltaIdx = expected.IndexOf("delta", StringComparison.Ordinal);
                var batchEdits = new[]
                {
                    new TextEdit { Offset = 0, DeleteLength = 0, Text = "/*0*/" },
                    new TextEdit { Offset = deltaIdx, DeleteLength = 5, Text = "OMEGA" }
                };
                int editsBytes = batchEdits.Sum(e => sizeof(int) * 3 + (e.Text?.Length ?? 0) * sizeof(char));
                byte[] batchMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + editsBytes];
                BinaryMessageSerializer.WriteBatchEditRequest(batchMsg, loadedDocId, batchEdits);
                connection.Send(batchMsg);

                Assert.True(WaitForCondition(() => batchDone, 5000), "BatchEditResponse was not received.");
                expected = expected.Remove(deltaIdx, 5).Insert(deltaIdx, "OMEGA");
                expected = "/*0*/" + expected;
                Assert.Equal(expected, ((Document)connection.GetDocument(loadedDocId)!).GetFullText());

                // 6. Save and verify exact contents on disk
                byte[] saveMsg = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteSaveFile(saveMsg, loadedDocId);
                connection.Send(saveMsg);

                Assert.True(WaitForCondition(() => saveDone, 5000), "SaveFileResponse was not received.");
                await Task.Delay(50);
                string diskContent = File.ReadAllText(filePath);
                Assert.Equal(expected, diskContent);
            }
            finally
            {
                CleanupDir(tempDir);
            }
        }

        [Fact]
        public void IpcEngineConnection_CrashRecovery_AfterOffsetZeroEdit_PreservesFullDocument()
        {
            string tempDir = CreateTempDir();
            string filePath = Path.Combine(tempDir, "crash_offset0.txt");
            const string original = "First line\nSecond line\nThird line";
            File.WriteAllText(filePath, original);

            using var connection = new IpcEngineConnection();
            int loadedDocId = -1;
            int documentChangedCount = 0;

            connection.MessageReceived += msg =>
            {
                if (!BinaryMessageSerializer.TryParseHeader(msg, out var header)) return;
                if (header.Type == MessageTypes.DocumentChanged)
                {
                    BinaryMessageSerializer.ParseDocumentChanged(msg, out int docId, out _, out _, out _);
                    if (loadedDocId < 0)
                    {
                        loadedDocId = docId;
                    }
                    Interlocked.Increment(ref documentChangedCount);
                }
            };

            try
            {
                connection.Start();

                byte[] loadMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + filePath.Length * sizeof(char)];
                BinaryMessageSerializer.WriteLoadFile(loadMsg, filePath);
                connection.Send(loadMsg);

                Assert.True(WaitForCondition(() => loadedDocId > 0 && Volatile.Read(ref documentChangedCount) >= 1, 8000));

                const string prefix = "# ";
                byte[] insertMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + prefix.Length * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(insertMsg, loadedDocId, 0, prefix);
                connection.Send(insertMsg);

                Assert.True(WaitForCondition(() => Volatile.Read(ref documentChangedCount) >= 2, 5000));
                Assert.Equal(prefix + original, ((Document)connection.GetDocument(loadedDocId)!).GetFullText());

                int beforeCrashCount = Volatile.Read(ref documentChangedCount);
                connection.SimulateEngineCrash();

                Assert.True(WaitForCondition(() => Volatile.Read(ref documentChangedCount) > beforeCrashCount, 10000),
                    "Replayed offset-0 edit was not received after crash recovery.");
                var recoveredDoc = connection.GetDocument(loadedDocId) as Document;
                Assert.NotNull(recoveredDoc);
                Assert.Equal(prefix + original, recoveredDoc!.GetFullText());
            }
            finally
            {
                CleanupDir(tempDir);
            }
        }

        [Fact]
        public void EngineHost_RapidMultiExtensionAndLargeFileLoads_RespondWithoutBlockingOnLspStartup()
        {
            string tempDir = CreateTempDir();
            string csPath = Path.Combine(tempDir, "Sample.cs");
            string txtPath = Path.Combine(tempDir, "Notes.txt");
            string pyPath = Path.Combine(tempDir, "Script.py");
            string largePath = Path.Combine(tempDir, "Large5000.cs");

            File.WriteAllText(csPath, "public class Sample { public int X => 1; }");
            File.WriteAllText(txtPath, "Plain text notes\nSecond line");
            File.WriteAllText(pyPath, "def greet(name):\n    return f'hi {name}'\n");

            var sb = new StringBuilder();
            for (int i = 0; i < 5000; i++)
            {
                sb.Append("public int Field").Append(i).Append(" = ").Append(i).Append(";\n");
            }
            string largeContent = sb.ToString();
            File.WriteAllText(largePath, largeContent);

            var engine = new EngineHost();
            var loadedDocs = new ConcurrentDictionary<int, int>(); // docId -> char length
            var editAcked = new ManualResetEventSlim(false);

            engine.MessageReceived += msg =>
            {
                if (!BinaryMessageSerializer.TryParseHeader(msg, out var header)) return;
                if (header.Type == MessageTypes.LoadFileResponse)
                {
                    var text = BinaryMessageSerializer.ParseLoadFileResponse(msg, out int docId);
                    loadedDocs[docId] = text.Length;
                }
                else if (header.Type == MessageTypes.DocumentChanged)
                {
                    editAcked.Set();
                }
            };

            try
            {
                engine.Start();

                bool isCi = string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
                int loadBudgetMs = isCi ? 6000 : 2500;
                int editBudgetMs = isCi ? 5000 : 1500;
                int stopBudgetMs = isCi ? 10000 : 5000;

                var sw = Stopwatch.StartNew();
                foreach (var path in new[] { csPath, txtPath, pyPath, largePath })
                {
                    byte[] loadMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + path.Length * sizeof(char)];
                    BinaryMessageSerializer.WriteLoadFile(loadMsg, path);
                    engine.Send(loadMsg);
                }

                Assert.True(WaitForCondition(() => loadedDocs.Count == 4, loadBudgetMs),
                    $"Expected 4 LoadFileResponse packets without LSP startup stall, got {loadedDocs.Count} in {sw.ElapsedMilliseconds}ms.");
                sw.Stop();
                Assert.True(sw.ElapsedMilliseconds < loadBudgetMs, $"Rapid LoadFile across 4 extensions took too long: {sw.ElapsedMilliseconds}ms");
                Assert.Contains(largeContent.Length, loadedDocs.Values);

                // Immediate edit right after rapid loads must also complete without blocking on LSP handshake
                int largeDocId = loadedDocs.First(kvp => kvp.Value == largeContent.Length).Key;
                var editSw = Stopwatch.StartNew();
                byte[] insMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + 2 * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(insMsg, largeDocId, 0, "//");
                engine.Send(insMsg);

                Assert.True(editAcked.Wait(editBudgetMs), "Immediate edit stalled behind LSP startup.");
                editSw.Stop();
                Assert.True(editSw.ElapsedMilliseconds < editBudgetMs, $"Immediate edit took too long: {editSw.ElapsedMilliseconds}ms");
            }
            finally
            {
                var stopSw = Stopwatch.StartNew();
                engine.Stop();
                stopSw.Stop();
                bool isCiStop = string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
                int stopBudgetMsFinal = isCiStop ? 10000 : 5000;
                Assert.True(stopSw.ElapsedMilliseconds < stopBudgetMsFinal, $"EngineHost.Stop took too long: {stopSw.ElapsedMilliseconds}ms");
                CleanupDir(tempDir);
            }
        }

        [AvaloniaFact]
        public void ShellWindow_DocumentUiSyncVersion_AndDisconnectEngine_BehaveDeterministically()
        {
            string tempDir = CreateTempDir();
            string filePath = Path.Combine(tempDir, "sync_contract.txt");
            const string original = "Alpha\nBeta\nGamma";
            File.WriteAllText(filePath, original);

            var engine = new EngineHost();
            engine.Start();

            ShellWindow? window = null;
            try
            {
                window = new ShellWindow();
                window.InitializeLayout();
                window.ConnectEngine(engine);
                window.Width = 960;
                window.Height = 640;
                window.Show();
                Dispatcher.UIThread.RunJobs();

                long v0 = window.DocumentUiSyncVersion;
                Assert.Equal(0, v0);

                // 1. Load file -> LoadFileResponse increments DocumentUiSyncVersion after UI setup
                window.LoadFile(filePath);
                Assert.True(WaitForUiCondition(() => window.DocumentUiSyncVersion == 1),
                    $"Expected DocumentUiSyncVersion == 1 after load, got {window.DocumentUiSyncVersion}");
                Assert.NotNull(window.ActiveCanvas.Document);
                int docId = window.ActiveCanvas.Document!.Id;
                Assert.Equal(original, window.GetDocumentText(window.ActiveCanvas.Document));

                // 2. Offset-0 insert -> DocumentChanged increments DocumentUiSyncVersion AFTER caret + dirty + status bar
                byte[] insMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + 3 * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(insMsg, docId, 0, "Hi ");
                engine.Send(insMsg);

                Assert.True(WaitForUiCondition(() => window.DocumentUiSyncVersion == 2),
                    $"Expected DocumentUiSyncVersion == 2 after offset-0 insert, got {window.DocumentUiSyncVersion}");
                Assert.Equal("Hi " + original, window.GetDocumentText(window.ActiveCanvas.Document));
                Assert.Equal(0, window.ActiveCanvas.CaretLine);
                Assert.Equal(3, window.ActiveCanvas.CaretCol);

                // 3. Batch edit -> BatchEditResponse increments DocumentUiSyncVersion
                var edits = new[] { new TextEdit { Offset = 0, DeleteLength = 0, Text = "[" } };
                byte[] batchMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + sizeof(int) * 3 + sizeof(char)];
                BinaryMessageSerializer.WriteBatchEditRequest(batchMsg, docId, edits);
                engine.Send(batchMsg);

                Assert.True(WaitForUiCondition(() => window.DocumentUiSyncVersion == 3),
                    $"Expected DocumentUiSyncVersion == 3 after batch edit, got {window.DocumentUiSyncVersion}");
                Assert.Equal("[Hi " + original, window.GetDocumentText(window.ActiveCanvas.Document));

                // 4. DisconnectEngine detaches MessageReceived and prevents subsequent engine updates
                window.DisconnectEngine();
                byte[] ignoredMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(ignoredMsg, docId, 0, "!");
                engine.Send(ignoredMsg);

                Thread.Sleep(150);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, window.DocumentUiSyncVersion);
            }
            finally
            {
                if (window != null)
                {
                    try
                    {
                        foreach (var pane in window.GetLogicalDescendants().OfType<EditorPane>())
                        {
                            foreach (var openDoc in pane.OpenDocuments)
                            {
                                openDoc.IsDirty = false;
                            }
                        }
                        window.DisposeUiResources();
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
                    catch
                    {
                    }
                }
                engine.Stop();
                CleanupDir(tempDir);
            }
        }

        [Fact]
        public void CloseDocument_DisposesEngineDocumentAndIpcMirrorCleanly()
        {
            string tempDir = CreateTempDir();
            string filePath = Path.Combine(tempDir, "close_cleanup.txt");
            File.WriteAllText(filePath, "Hello CloseDocument");

            // 1. Serialization round-trip
            byte[] closeFrame = new byte[BinaryMessageSerializer.HeaderSize];
            int written = BinaryMessageSerializer.WriteCloseDocument(closeFrame, 99);
            Assert.Equal(BinaryMessageSerializer.HeaderSize, written);
            Assert.True(BinaryMessageSerializer.TryParseHeader(closeFrame, out var closeHeader));
            Assert.Equal(MessageTypes.CloseDocument, closeHeader.Type);
            Assert.Equal(99, BinaryMessageSerializer.ParseCloseDocument(closeFrame, out int parsedId));
            Assert.Equal(99, parsedId);

            // 2. EngineHost LoadFile -> CloseDocument removes & disposes document
            var engine = new EngineHost();
            int engineDocId = -1;
            engine.MessageReceived += msg =>
            {
                if (BinaryMessageSerializer.TryParseHeader(msg, out var h) && h.Type == MessageTypes.LoadFileResponse)
                {
                    BinaryMessageSerializer.ParseLoadFileResponse(msg, out int id);
                    engineDocId = id;
                }
            };

            try
            {
                engine.Start();
                byte[] loadMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + filePath.Length * sizeof(char)];
                BinaryMessageSerializer.WriteLoadFile(loadMsg, filePath);
                engine.Send(loadMsg);

                Assert.True(WaitForCondition(() => engineDocId > 0), "EngineHost did not load file.");
                Assert.NotNull(engine.GetDocument(engineDocId));

                byte[] closeEngineMsg = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteCloseDocument(closeEngineMsg, engineDocId);
                engine.Send(closeEngineMsg);

                Assert.True(WaitForCondition(() => engine.GetDocument(engineDocId) == null),
                    "EngineHost did not remove closed document.");
            }
            finally
            {
                engine.Stop();
            }

            // 3. IpcEngineConnection LoadFile -> CloseDocument removes & disposes mirror
            using var ipc = new IpcEngineConnection();
            int ipcDocId = -1;
            ipc.MessageReceived += msg =>
            {
                if (BinaryMessageSerializer.TryParseHeader(msg, out var h) && h.Type == MessageTypes.DocumentChanged)
                {
                    BinaryMessageSerializer.ParseDocumentChanged(msg, out int id, out _, out _, out _);
                    ipcDocId = id;
                }
            };

            try
            {
                ipc.Start();
                byte[] loadMsg = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + filePath.Length * sizeof(char)];
                BinaryMessageSerializer.WriteLoadFile(loadMsg, filePath);
                ipc.Send(loadMsg);

                Assert.True(WaitForCondition(() => ipcDocId > 0 && ipc.GetDocument(ipcDocId) != null, 8000),
                    "IPC mirror was not created.");

                byte[] closeIpcMsg = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteCloseDocument(closeIpcMsg, ipcDocId);
                ipc.Send(closeIpcMsg);

                Assert.Null(ipc.GetDocument(ipcDocId));
            }
            finally
            {
                CleanupDir(tempDir);
            }
        }

        [Fact]
        public void DapClient_RejectsMalformedAndOversizedContentLengthHeadersSafely()
        {
            Assert.False(DapClient.TryParseContentLength("Content-Length: notanumber\r\n", out _));
            Assert.False(DapClient.TryParseContentLength("Content-Length: -5\r\n", out _));
            Assert.False(DapClient.TryParseContentLength("Content-Length: 0\r\n", out _));
            Assert.False(DapClient.TryParseContentLength($"Content-Length: {DapClient.MaxDapMessageBytes + 1}\r\n", out _));
            Assert.True(DapClient.TryParseContentLength($"Content-Length: {DapClient.MaxDapMessageBytes}\r\n", out int validLen));
            Assert.Equal(DapClient.MaxDapMessageBytes, validLen);

            using var client = new DapClient((_, _, _, _) => { }, (_, _) => { });

            foreach (string rawHeader in new[]
            {
                "Content-Length: 999999999\r\n\r\n{}",
                "Content-Length: invalid_value\r\n\r\n{}",
                "Content-Length: -42\r\n\r\n{}"
            })
            {
                using var ms = new MemoryStream(Encoding.ASCII.GetBytes(rawHeader));
                var ex = Record.Exception(() => client.ReadLoop(ms));
                Assert.Null(ex);
            }
        }

        [Fact]
        public void EngineHost_IsSafeDebuggerPath_RejectsWorkspaceLocalRelativeAndInjectedPaths()
        {
            string tempDir = CreateTempDir();
            string workspace = Path.Combine(tempDir, "workspace");
            string outside = Path.Combine(tempDir, "outside_tools");
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outside);

            try
            {
                // Allowed known debugger names
                foreach (string okName in new[] { "gdb", "gdb-multiarch", "lldb", "lldb-mi", "netcoredbg", "arm-none-eabi-gdb" })
                {
                    Assert.True(EngineHost.IsSafeDebuggerPath(okName, workspace, out string err), $"Expected '{okName}' allowed: {err}");
                }

                // Allowed rooted binary outside workspace
                string outsideGdb = Path.Combine(outside, OperatingSystem.IsWindows() ? "gdb.exe" : "gdb");
                Assert.True(EngineHost.IsSafeDebuggerPath(outsideGdb, workspace, out string outsideErr), $"Expected rooted outside binary allowed: {outsideErr}");

                // Rejected: relative paths, workspace-contained executables, metacharacters, unknown/shell binaries
                string workspaceExe = Path.Combine(workspace, "fake-gdb.exe");
                Assert.False(EngineHost.IsSafeDebuggerPath("./gdb", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath("../gdb", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath("bin/gdb", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath(workspaceExe, workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath("gdb & whoami", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath("gdb;id", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath("$(whoami)", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath("powershell", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath(OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath(OperatingSystem.IsWindows() ? @"C:\Python\python.exe" : "/usr/bin/python3", workspace, out _));
                Assert.False(EngineHost.IsSafeDebuggerPath(Path.Combine(outside, OperatingSystem.IsWindows() ? "evil-tool.exe" : "evil-tool"), workspace, out _));
            }
            finally
            {
                CleanupDir(tempDir);
            }
        }

        [Fact]
        public async Task AiToolsRegistry_WritesUtf8WithoutBom_AndCancelsRunningCommandsPromptly()
        {
            string tempDir = CreateTempDir();
            try
            {
                var registry = new AiToolsRegistry(tempDir);

                // 1. write_file + edit_file_replace write UTF-8 without BOM
                string writeRes = await registry.ExecuteToolInstanceAsync("write_file", """{"path":"nobom.txt","content":"hello αβγ"}""");
                Assert.StartsWith("Successfully wrote", writeRes, StringComparison.Ordinal);

                byte[] rawAfterWrite = File.ReadAllBytes(Path.Combine(tempDir, "nobom.txt"));
                Assert.False(rawAfterWrite.Length >= 3 && rawAfterWrite[0] == 0xEF && rawAfterWrite[1] == 0xBB && rawAfterWrite[2] == 0xBF,
                    "write_file must not emit a UTF-8 BOM.");
                Assert.Equal("hello αβγ", Encoding.UTF8.GetString(rawAfterWrite));

                string editRes = await registry.ExecuteToolInstanceAsync("edit_file_replace", """{"path":"nobom.txt","target":"hello","replacement":"world"}""");
                Assert.StartsWith("Successfully edited", editRes, StringComparison.Ordinal);

                byte[] rawAfterEdit = File.ReadAllBytes(Path.Combine(tempDir, "nobom.txt"));
                Assert.False(rawAfterEdit.Length >= 3 && rawAfterEdit[0] == 0xEF && rawAfterEdit[1] == 0xBB && rawAfterEdit[2] == 0xBF,
                    "edit_file_replace must not emit a UTF-8 BOM.");
                Assert.Equal("world αβγ", Encoding.UTF8.GetString(rawAfterEdit));

                // 2. Cancellation kills running command promptly
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                string sleepCmd = OperatingSystem.IsWindows()
                    ? """{"command":"Start-Sleep -Seconds 15"}"""
                    : """{"command":"sleep 15"}""";

                var sw = Stopwatch.StartNew();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    registry.ExecuteToolInstanceAsync("execute_terminal_command", sleepCmd, cts.Token));
                sw.Stop();
                Assert.True(sw.ElapsedMilliseconds < 4000, $"Cancelled terminal command took too long to abort: {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                CleanupDir(tempDir);
            }
        }

        [Fact]
        public void IpcEngineConnection_MultiFileCrashRecovery_WithEditsOnFile1_PreservesBothMirrorsAndIdMap()
        {
            string tempDir = CreateTempDir();
            string file1 = Path.Combine(tempDir, "file1.txt");
            string file2 = Path.Combine(tempDir, "file2.txt");
            const string content1 = "File1 Line1\nFile1 Line2";
            const string content2 = "File2 Line1\nFile2 Line2";
            File.WriteAllText(file1, content1);
            File.WriteAllText(file2, content2);

            using var connection = new IpcEngineConnection();
            var loadedIds = new ConcurrentQueue<int>();
            int totalDocChanged = 0;

            connection.MessageReceived += msg =>
            {
                if (!BinaryMessageSerializer.TryParseHeader(msg, out var header)) return;
                if (header.Type == MessageTypes.DocumentChanged)
                {
                    BinaryMessageSerializer.ParseDocumentChanged(msg, out int docId, out _, out _, out _);
                    int count = Interlocked.Increment(ref totalDocChanged);
                    if (count <= 2)
                    {
                        loadedIds.Enqueue(docId);
                    }
                }
            };

            try
            {
                connection.Start();

                byte[] load1 = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + file1.Length * sizeof(char)];
                BinaryMessageSerializer.WriteLoadFile(load1, file1);
                connection.Send(load1);
                Assert.True(WaitForCondition(() => loadedIds.Count >= 1, 8000));

                byte[] load2 = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + file2.Length * sizeof(char)];
                BinaryMessageSerializer.WriteLoadFile(load2, file2);
                connection.Send(load2);
                Assert.True(WaitForCondition(() => loadedIds.Count >= 2, 8000));

                Assert.True(loadedIds.TryDequeue(out int docId1));
                Assert.True(loadedIds.TryDequeue(out int docId2));
                Assert.NotEqual(docId1, docId2);

                // Edit File #1 twice (including offset 0) and File #2 once
                byte[] edit1a = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + 3 * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(edit1a, docId1, 0, "A1 ");
                connection.Send(edit1a);

                byte[] edit1b = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + 3 * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(edit1b, docId1, 3, "B1 ");
                connection.Send(edit1b);

                byte[] edit2a = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + 3 * sizeof(char)];
                BinaryMessageSerializer.WriteInsertText(edit2a, docId2, 0, "A2 ");
                connection.Send(edit2a);

                Assert.True(WaitForCondition(() => Volatile.Read(ref totalDocChanged) >= 5, 5000));
                Assert.Equal("A1 B1 " + content1, ((Document)connection.GetDocument(docId1)!).GetFullText());
                Assert.Equal("A2 " + content2, ((Document)connection.GetDocument(docId2)!).GetFullText());

                int beforeCrashCount = Volatile.Read(ref totalDocChanged);
                connection.SimulateEngineCrash();

                // Wait for all 3 replayed edits to arrive after crash recovery
                Assert.True(WaitForCondition(() => Volatile.Read(ref totalDocChanged) >= beforeCrashCount + 3, 12000),
                    "Expected all 3 replayed edits across both files after crash recovery.");

                var recovered1 = connection.GetDocument(docId1) as Document;
                var recovered2 = connection.GetDocument(docId2) as Document;
                Assert.NotNull(recovered1);
                Assert.NotNull(recovered2);
                Assert.Equal("A1 B1 " + content1, recovered1!.GetFullText());
                Assert.Equal("A2 " + content2, recovered2!.GetFullText());
            }
            finally
            {
                CleanupDir(tempDir);
            }
        }
    }
}
