using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Glacier.Graphics;
using Glacier.Graphics.Text;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class SpanCoderCoverageHardeningTests
    {
        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

            public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_handler(request));
        }

        private static byte[] FrameDapJson(string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
            byte[] framed = new byte[header.Length + payload.Length];
            Buffer.BlockCopy(header, 0, framed, 0, header.Length);
            Buffer.BlockCopy(payload, 0, framed, header.Length, payload.Length);
            return framed;
        }

        private static string? ReadSingleDapJson(Stream stream)
        {
            byte[] lineBuf = new byte[1024];
            while (true)
            {
                int idx = 0;
                while (idx < lineBuf.Length)
                {
                    int b = stream.ReadByte();
                    if (b == -1)
                    {
                        if (idx == 0) return null;
                        break;
                    }
                    lineBuf[idx++] = (byte)b;
                    if (b == '\n') break;
                }

                if (idx == 0) return null;
                string line = Encoding.ASCII.GetString(lineBuf, 0, idx);
                if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) continue;

                int contentLength = int.Parse(line.Substring("Content-Length:".Length).Trim());
                while (true)
                {
                    int hdrIdx = 0;
                    while (hdrIdx < lineBuf.Length)
                    {
                        int b = stream.ReadByte();
                        if (b == -1) break;
                        lineBuf[hdrIdx++] = (byte)b;
                        if (b == '\n') break;
                    }
                    if (hdrIdx <= 2) break;
                }

                byte[] body = new byte[contentLength];
                int readTotal = 0;
                while (readTotal < contentLength)
                {
                    int read = stream.Read(body, readTotal, contentLength - readTotal);
                    if (read <= 0) return null;
                    readTotal += read;
                }
                return Encoding.UTF8.GetString(body);
            }
        }

        private static string FindPluginManifestPath(string extensionFolderName)
        {
            DirectoryInfo? dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "src", extensionFolderName, "plugin.json");
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            throw new FileNotFoundException($"Could not locate plugin.json for {extensionFolderName}");
        }

        private static async Task<byte[]> ReadFrameAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] headerBuf = new byte[BinaryMessageSerializer.HeaderSize];
            await stream.ReadExactlyAsync(headerBuf, ct);
            Assert.True(BinaryMessageSerializer.TryParseHeader(headerBuf, out var header));

            byte[] frame = new byte[header.Length];
            Array.Copy(headerBuf, 0, frame, 0, headerBuf.Length);
            if (header.Length > headerBuf.Length)
            {
                await stream.ReadExactlyAsync(frame.AsMemory(headerBuf.Length, header.Length - headerBuf.Length), ct);
            }
            return frame;
        }

        private static ShellWindow CreateInitializedWindow()
        {
            var window = new ShellWindow
            {
                Width = 1280,
                Height = 800
            };
            window.InitializeLayout();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            return window;
        }

        private static void CloseWindowCleanly(ShellWindow window)
        {
            foreach (var dirty in window.GetDeduplicatedDirtyDocuments())
            {
                dirty.IsDirty = false;
            }
            foreach (var owned in window.OwnedWindows.ToList())
            {
                owned.Close();
            }
            window.Close();
            window.DisposeUiResources();
            Dispatcher.UIThread.RunJobs();
        }

        // =========================================================================
        // 1. SpanCoder.Contracts Coverage
        // =========================================================================

        [Fact]
        public void Contracts_ExtensionManifestAndDescriptors_AndCrdtOutOfOrderTombstone_Work()
        {
            var commands = new List<CommandDescriptor> { new("ext.cmd", "Run Ext", "Ext", "Ctrl+Alt+E") };
            var menus = new List<MenuItemDescriptor> { new("ext.cmd", "Tools/Run Ext", 10) };
            var panels = new List<PanelDescriptor> { new("ext.panel", "Ext Panel") };
            var langs = new List<LanguageConfigDescriptor> { new(".zig", "//", "/*", "*/", new List<string> { "fn" }, new List<string> { "u32" }) };
            var toolbars = new List<ToolbarItemDescriptor> { new("ext.cmd", "Run", null, 5) };
            var settings = new List<SettingDescriptor> { new("ext.enabled", "Enabled", "boolean", "true") };
            var statusItems = new List<StatusBarItemDescriptor> { new("ext.status", "OK", "Status", "ext.cmd", 1, 10) };
            var formatters = new List<string> { ".zig" };

            var m1 = new ExtensionManifest("ext1", commands, menus, panels);
            Assert.Empty(m1.Formatters);

            var m2 = new ExtensionManifest("ext2", commands, menus, panels, langs, toolbars, settings, statusItems);
            Assert.Single(m2.Languages);
            Assert.Empty(m2.Formatters);

            var m3 = new ExtensionManifest("ext3", commands, menus, panels, langs, toolbars, settings, statusItems, formatters);
            Assert.Single(m3.Formatters);
            Assert.Equal("ext.panel", m3.Panels[0].Id);
            Assert.Equal("Ext Panel", m3.Panels[0].Title);

            var attr1 = new CommandAttribute("c", "C", "Cat", "F9");
            var attr2 = new MenuItemAttribute("c", "Tools/C", 1);
            var attr3 = new SpanCoderPluginAttribute("p");
            var attr4 = new CustomPanelAttribute("pid", "Title");
            var attr5 = new SettingAttribute("sid", "Name", "boolean", "false");
            var attr6 = new StatusBarItemAttribute("st", "Txt", "Tip", "c", 0, 5);
            Assert.Equal("c", attr1.Id);
            Assert.Equal("Tools/C", attr2.MenuPath);
            Assert.Equal("p", attr3.Id);
            Assert.Equal("pid", attr4.Id);
            Assert.Equal("sid", attr5.Id);
            Assert.Equal(0, attr6.Alignment);

            var chatReq = new AiChatRequest { Prompt = "hi", Provider = "Ollama", Model = "m", YoloMode = true };
            var chatResp = new AiChatResponse { TextToken = "ok", IsDone = true, Error = null };
            var toolEv = new AiToolExecutionEvent { ToolName = "t", Arguments = "{}", Status = "completed", Output = "ok" };
            var approval = new ToolApprovalMessage { ToolCallId = "1", Approved = true };
            Assert.Equal("ok", chatResp.TextToken);
            Assert.Equal("ok", toolEv.Output);
            Assert.True(approval.Approved);
            Assert.True(chatReq.YoloMode);

            Assert.Equal(0, PositionComparer.Instance.Compare(null, null));
            Assert.Equal(-1, PositionComparer.Instance.Compare(null, new[] { 1 }));
            Assert.Equal(1, PositionComparer.Instance.Compare(new[] { 1 }, null));

            var docA = new CrdtDocument("client-a");
            var node = docA.LocalInsert(0, 'A');
            var docB = new CrdtDocument("client-b");
            // Delete arrives before insert -> buffered pending delete
            Assert.False(docB.ApplyRemoteDelete(new CollabDeleteMessage { Position = node.Position, ClientId = "client-a", Clock = 1 }));
            Assert.True(docB.ApplyRemoteInsert(new CollabInsertMessage { Position = node.Position, Value = 'A', ClientId = "client-a", Clock = 1 }));
            Assert.False(docB.ApplyRemoteInsert(new CollabInsertMessage { Position = node.Position, Value = 'A', ClientId = "client-a", Clock = 1 }));
            Assert.Equal("", docB.GetText());
            Assert.Equal(-1, docB.GetVisibleOffsetOf(node.Position, "client-a"));

            docB.InitializeFromState(docA.GetState());
            Assert.Equal("A", docB.GetText());
            Assert.Equal(0, docB.GetVisibleOffsetOf(node.Position, "client-a"));

            bool prevLog = LogHelper.Enabled;
            try
            {
                LogHelper.Enabled = true;
                LogHelper.Log("SpanCoderCoverageHardeningTests log line");
            }
            finally
            {
                LogHelper.Enabled = prevLog;
            }
        }

        [Fact]
        public async Task Contracts_SpanCoderDiagnostics_FireAndForget_LogsFaultAndIgnoresCancellation()
        {
            var original = SpanCoderDiagnostics.Logger;
            var entries = new ConcurrentQueue<(LogLevel Level, string Msg, Exception? Ex)>();
            SpanCoderDiagnostics.Logger = new DelegateGlacierLogger((l, m, e) => entries.Enqueue((l, m, e)), LogLevel.Trace);
            try
            {
                SpanCoderDiagnostics.FireAndForget(Task.FromException(new InvalidOperationException("boom")), "FaultOp");
                SpanCoderDiagnostics.FireAndForget(Task.FromCanceled(new CancellationToken(canceled: true)), "CancelOp");
                await Task.Delay(50);

                Assert.Contains(entries, x => x.Level == LogLevel.Error && x.Msg.Contains("FaultOp") && x.Msg.Contains("boom"));
                Assert.DoesNotContain(entries, x => x.Msg.Contains("CancelOp") && x.Level == LogLevel.Error);
            }
            finally
            {
                SpanCoderDiagnostics.Logger = original;
            }
        }

        // =========================================================================
        // 2. SpanCoder.Engine Coverage (MockDapServer, MockSiliconDapServer, DapClient, LlmClient, EngineHost)
        // =========================================================================

        [Fact]
        public async Task Engine_MockDapServer_HandlesFullDebugSessionOverPipes()
        {
            var inPipe = new Pipe();
            var outPipe = new Pipe();
            using var serverIn = inPipe.Reader.AsStream();
            using var serverOut = outPipe.Writer.AsStream();
            using var clientOut = inPipe.Writer.AsStream();
            using var clientIn = outPipe.Reader.AsStream();

            Task serverTask = Task.Run(() => MockDapServer.Run(serverIn, serverOut));

            string[] requests =
            {
                "{\"seq\":1,\"type\":\"request\",\"command\":\"initialize\"}",
                "{\"seq\":2,\"type\":\"request\",\"command\":\"launch\",\"arguments\":{\"program\":\"Program.cs\"}}",
                "{\"seq\":3,\"type\":\"request\",\"command\":\"setBreakpoints\",\"arguments\":{\"source\":{\"path\":\"Program.cs\"},\"breakpoints\":[{\"line\":13}]}}",
                "{\"seq\":4,\"type\":\"request\",\"command\":\"configurationDone\"}",
                "{\"seq\":5,\"type\":\"request\",\"command\":\"threads\"}",
                "{\"seq\":6,\"type\":\"request\",\"command\":\"stackTrace\"}",
                "{\"seq\":7,\"type\":\"request\",\"command\":\"scopes\"}",
                "{\"seq\":8,\"type\":\"request\",\"command\":\"variables\"}",
                "{\"seq\":9,\"type\":\"request\",\"command\":\"next\"}",
                "{\"seq\":10,\"type\":\"request\",\"command\":\"stepIn\"}",
                "{\"seq\":11,\"type\":\"request\",\"command\":\"stepOut\"}",
                "{\"seq\":12,\"type\":\"request\",\"command\":\"continue\"}",
                "{\"seq\":13,\"type\":\"request\",\"command\":\"disconnect\"}"
            };

            foreach (string req in requests)
            {
                byte[] framed = FrameDapJson(req);
                clientOut.Write(framed, 0, framed.Length);
                clientOut.Flush();
            }

            // Wait slightly so delayed next/stepIn/stepOut/continue stopped events can flush before disconnect closes.
            await Task.Delay(650);
            clientOut.Dispose();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            outPipe.Writer.Complete();

            var messages = new List<string>();
            while (true)
            {
                string? msg = ReadSingleDapJson(clientIn);
                if (msg == null) break;
                messages.Add(msg);
            }

            Assert.Contains(messages, m => m.Contains("\"command\":\"initialize\"") && m.Contains("\"success\":true"));
            Assert.Contains(messages, m => m.Contains("\"event\":\"initialized\""));
            Assert.Contains(messages, m => m.Contains("\"command\":\"threads\""));
            Assert.Contains(messages, m => m.Contains("\"command\":\"stackTrace\""));
            Assert.Contains(messages, m => m.Contains("\"command\":\"variables\"") && m.Contains("ProcessId"));
            Assert.Contains(messages, m => m.Contains("\"command\":\"disconnect\""));
        }

        [Fact]
        public async Task Engine_MockSiliconDapServer_HandlesRegistersLocalsAndStepping()
        {
            var inPipe = new Pipe();
            var outPipe = new Pipe();
            using var serverIn = inPipe.Reader.AsStream();
            using var serverOut = outPipe.Writer.AsStream();
            using var clientOut = inPipe.Writer.AsStream();
            using var clientIn = outPipe.Reader.AsStream();

            Task serverTask = Task.Run(() => MockSiliconDapServer.Run(serverIn, serverOut));

            string[] requests =
            {
                "{\"seq\":1,\"type\":\"request\",\"command\":\"initialize\"}",
                "{\"seq\":2,\"type\":\"request\",\"command\":\"launch\",\"arguments\":{\"program\":\"main.elf\"}}",
                "{\"seq\":3,\"type\":\"request\",\"command\":\"setBreakpoints\",\"arguments\":{\"source\":{\"path\":\"main.c\"},\"breakpoints\":[{\"line\":20}]}}",
                "{\"seq\":4,\"type\":\"request\",\"command\":\"configurationDone\"}",
                "{\"seq\":5,\"type\":\"request\",\"command\":\"threads\"}",
                "{\"seq\":6,\"type\":\"request\",\"command\":\"stackTrace\"}",
                "{\"seq\":7,\"type\":\"request\",\"command\":\"scopes\"}",
                "{\"seq\":8,\"type\":\"request\",\"command\":\"variables\",\"arguments\":{\"variablesReference\":3001}}",
                "{\"seq\":9,\"type\":\"request\",\"command\":\"variables\",\"arguments\":{\"variablesReference\":3002}}",
                "{\"seq\":10,\"type\":\"request\",\"command\":\"variables\",\"arguments\":{\"variablesReference\":9999}}",
                "{\"seq\":11,\"type\":\"request\",\"command\":\"next\"}",
                "{\"seq\":12,\"type\":\"request\",\"command\":\"stepIn\"}",
                "{\"seq\":13,\"type\":\"request\",\"command\":\"stepOut\"}",
                "{\"seq\":14,\"type\":\"request\",\"command\":\"continue\"}",
                "{\"seq\":15,\"type\":\"request\",\"command\":\"disconnect\"}"
            };

            foreach (string req in requests)
            {
                byte[] framed = FrameDapJson(req);
                clientOut.Write(framed, 0, framed.Length);
                clientOut.Flush();
            }

            await Task.Delay(500);
            clientOut.Dispose();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            outPipe.Writer.Complete();

            var messages = new List<string>();
            while (true)
            {
                string? msg = ReadSingleDapJson(clientIn);
                if (msg == null) break;
                messages.Add(msg);
            }

            Assert.Contains(messages, m => m.Contains("sensorValue"));
            Assert.Contains(messages, m => m.Contains("0x100002A4"));
            Assert.Contains(messages, m => m.Contains("\"variables\":[]"));
            Assert.Contains(messages, m => m.Contains("\"command\":\"disconnect\""));
        }

        [Fact]
        public void Engine_DapClient_ParsesHeadersAndReadsEventsFromStream()
        {
            Assert.True(DapClient.TryParseContentLength("Content-Length: 42\r\n", out int len1));
            Assert.Equal(42, len1);
            Assert.False(DapClient.TryParseContentLength("Content-Length: 0", out _));
            Assert.False(DapClient.TryParseContentLength("Content-Length: -5", out _));
            Assert.False(DapClient.TryParseContentLength($"Content-Length: {DapClient.MaxDapMessageBytes + 1}", out _));
            Assert.False(DapClient.TryParseContentLength("X-Other: 10", out _));

            using var dap = new DapClient((_, _, _, _) => { }, (_, _) => { });
            byte[] streamBytes = Concat(
                FrameDapJson("{\"type\":\"event\",\"event\":\"initialized\"}"),
                FrameDapJson("{\"type\":\"response\",\"request_seq\":999,\"success\":false,\"message\":\"err\"}"),
                FrameDapJson("{\"type\":\"response\",\"request_seq\":998,\"success\":true,\"body\":{\"ok\":true}}"),
                Encoding.ASCII.GetBytes("Content-Length: -1\r\n\r\n"));

            using var ms = new MemoryStream(streamBytes);
            dap.ReadLoop(ms);

            dap.SetBreakpoints("C:\\repo\\Program.cs", new List<int> { 10, 20 });
            dap.Continue();
            dap.StepOver();
            dap.StepInto();
            dap.StepOut();
            dap.Stop();
        }

        [Fact]
        public async Task Engine_LlmClient_HandlesProvidersAndErrors()
        {
            Uri? lastUri = null;
            string? lastAuth = null;
            HttpStatusCode statusToReturn = HttpStatusCode.OK;
            string responseBody = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hello\"}}]}";

            using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                lastUri = req.RequestUri;
                lastAuth = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(statusToReturn)
                {
                    Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
                };
            }));

            var client = new LlmClient(httpClient);
            var msgs = new List<LlmRequestMessage> { new() { Role = "user", Content = "hi" } };
            var tools = AiToolsRegistry.GetToolsDefinition();

            var openai = await client.SendChatRequestAsync("OpenAI", "gpt-4o", "sk-test", msgs, tools);
            Assert.Equal("hello", openai?.Choices?[0].Message?.Content);
            Assert.Contains("openai.com", lastUri?.ToString());
            Assert.Equal("Bearer sk-test", lastAuth);

            var gemini = await client.SendChatRequestAsync("Gemini", "gemini-2.5", "gk-test", msgs, null);
            Assert.NotNull(gemini);
            Assert.Contains("generativelanguage.googleapis.com", lastUri?.ToString());

            var ollama = await client.SendChatRequestAsync("Ollama", "qwen2.5", "", msgs, null);
            Assert.NotNull(ollama);
            Assert.Contains("127.0.0.1:11434", lastUri?.ToString());
            Assert.Null(lastAuth);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                client.SendChatRequestAsync("UnknownProvider", "m", "", msgs));

            statusToReturn = HttpStatusCode.BadRequest;
            responseBody = "bad request";
            await Assert.ThrowsAsync<Exception>(() =>
                client.SendChatRequestAsync("Ollama", "qwen2.5", "", msgs));

            statusToReturn = HttpStatusCode.OK;
            responseBody = "null";
            await Assert.ThrowsAsync<Exception>(() =>
                client.SendChatRequestAsync("Ollama", "qwen2.5", "", msgs));
        }

        [Fact]
        public async Task Engine_EngineHost_HandlesDocumentAndDebugRequestsCleanly()
        {
            var received = new ConcurrentQueue<byte[]>();
            var host = new EngineHost();
            host.MessageReceived += msg => received.Enqueue(msg);
            host.Start();

            string tempDir = Path.Combine(Path.GetTempPath(), "SpanCoder_EngCov_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string filePath = Path.Combine(tempDir, "TestFile.cs");
            await File.WriteAllTextAsync(filePath, "class C { void M() { int x = 1; } }\n");

            try
            {
                byte[] loadBuf = new byte[BinaryMessageSerializer.HeaderSize + 4 + filePath.Length * 2];
                int loadLen = BinaryMessageSerializer.WriteLoadFile(loadBuf, filePath);
                host.Send(loadBuf[..loadLen]);

                await WaitUntilAsync(() => received.Any(m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.LoadFileResponse));

                byte[] loadResp = received.First(m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.LoadFileResponse);
                BinaryMessageSerializer.TryParseHeader(loadResp, out var loadHdr);
                int docId = loadHdr.DocumentId;
                Assert.NotNull(host.GetDocument(docId));

                byte[] insBuf = new byte[BinaryMessageSerializer.HeaderSize + 4 + 4];
                int insLen = BinaryMessageSerializer.WriteInsertText(insBuf, docId, 0, "//");
                host.Send(insBuf[..insLen]);

                byte[] saveBuf = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteSaveFile(saveBuf, docId);
                host.Send(saveBuf);

                byte[] bpBuf = new byte[BinaryMessageSerializer.HeaderSize + 4 + 4];
                BinaryMessageSerializer.WriteDebugSetBreakpointsRequest(bpBuf, docId, new[] { 1 });
                host.Send(bpBuf);

                byte[] dbgStart = new byte[BinaryMessageSerializer.HeaderSize + 4 + filePath.Length * 2];
                int dbgLen = BinaryMessageSerializer.WriteDebugStartRequest(dbgStart, docId, filePath);
                host.Send(dbgStart[..dbgLen]);

                byte[] stepOver = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteDebugStepOverRequest(stepOver, docId);
                host.Send(stepOver);

                byte[] stepInto = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteDebugStepIntoRequest(stepInto, docId);
                host.Send(stepInto);

                byte[] stepOut = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteDebugStepOutRequest(stepOut, docId);
                host.Send(stepOut);

                byte[] cont = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteDebugContinueRequest(cont, docId);
                host.Send(cont);

                byte[] stop = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteDebugStopRequest(stop, docId);
                host.Send(stop);

                byte[] close = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteCloseDocument(close, docId);
                host.Send(close);

                await WaitUntilAsync(() => host.GetDocument(docId) == null);
                Assert.Null(host.GetDocument(docId));
            }
            finally
            {
                host.Stop();
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        // =========================================================================
        // 3. SpanCoder.Shell & Glacier Graphics Rendering / Headless UI Coverage
        // =========================================================================

        [Fact]
        public void Shell_EmbeddedFallbackFontBuilder_ProducesValidTrueTypeFont()
        {
            byte[] ttfBytes = EmbeddedFallbackFontBuilder.CreateFallbackMinimalTrueTypeFont();
            Assert.NotNull(ttfBytes);
            Assert.True(ttfBytes.Length > 100);
            var ttf = new TrueTypeFont(ttfBytes);
            Assert.True(ttf.NumGlyphs >= 2);
        }

        [AvaloniaFact]
        public void Shell_TextEditorCanvas_RendersFullRichOverlayPipelineToCpuCanvas()
        {
            var doc = new Document(1,
                "using System;\npublic class Demo\n{\n    // TODO sample\n    public void Run() { Console.WriteLine(42); }\n}\n".AsMemory(),
                "Demo.cs");
            var canvas = new TextEditorCanvas
            {
                Width = 800,
                Height = 600,
                Document = doc,
                DebugActiveLine = 2,
                GhostText = " // ghost",
                GhostTextOffset = 50
            };
            canvas.ToggleBreakpoint(2);
            canvas.SetInlayHints(new List<InlayHintItem> { new(68, "value:") });
            canvas.SetCodeLens(new Dictionary<int, string> { { 2, "1 reference" } });
            canvas.UpdateRemoteCursor("peer1", "Alice", 1, 2, 14, 24, "#00FFAA");
            if (canvas.FoldingRanges.Count > 0)
            {
                canvas.FoldingRanges[0].IsFolded = true;
                canvas.UpdateFoldingLayout();
            }
            canvas.SelectWordAt(1, 13);

            using var gpuCanvas = new CpuGraphicsCanvas(800, 600);
            canvas.RenderToGlacierCanvas(gpuCanvas, 800f, 600f);

            canvas.ClearRemoteCursors();
            canvas.SelectLineAt(0);
            canvas.RenderToGlacierCanvas(gpuCanvas, 800f, 600f);
            doc.Dispose();
        }

        [AvaloniaFact]
        public void Shell_CommentHelper_TogglesLineAndBlockCommentsAcrossLanguages()
        {
            var canvas = new TextEditorCanvas();
            var engine = new EngineHost();
            engine.Start();
            try
            {
                // Write a real temp file and open via Document
                string tempDir = Path.Combine(Path.GetTempPath(), "SpanCoder_CommentCov_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                string csFile = Path.Combine(tempDir, "Sample.cs");
                File.WriteAllText(csFile, "int a = 1;\nint b = 2;\n");

                try
                {
                    var sent = new List<byte[]>();
                    var spyConn = new SpyEngineConnection(engine, sent);
                    var doc = new Document(1, "int a = 1;\nint b = 2;\n".AsMemory(), csFile);
                    spyConn.Register(doc);
                    canvas.Document = doc;
                    canvas.MoveCaret(0, 2);

                    CommentHelper.ToggleLineComment(canvas, spyConn, csFile);
                    Assert.NotEmpty(sent);

                    sent.Clear();
                    canvas.SelectLineAt(0);
                    CommentHelper.ToggleBlockComment(canvas, spyConn, csFile);
                    Assert.NotEmpty(sent);

                    doc.Dispose();
                }
                finally
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            finally
            {
                engine.Stop();
            }
        }

        [AvaloniaFact]
        public void Shell_SidebarFileTree_LoadsClassicSlnSlnxAndDirectory()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SpanCoder_TreeCov_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "App"));
            string csproj = Path.Combine(tempDir, "App", "App.csproj");
            File.WriteAllText(csproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(tempDir, "App", "Program.cs"), "class Program {}");

            string slnPath = Path.Combine(tempDir, "Demo.sln");
            File.WriteAllText(slnPath,
                "Microsoft Visual Studio Solution File, Format Version 12.00\n" +
                "Project(\"{2150E333-8FDC-42A3-9474-1A3956D46DE8}\") = \"src\", \"src\", \"{11111111-1111-1111-1111-111111111111}\"\nEndProject\n" +
                "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"App\", \"App\\App.csproj\", \"{22222222-2222-2222-2222-222222222222}\"\nEndProject\n" +
                "Global\nGlobalSection(NestedProjects) = preSolution\n{22222222-2222-2222-2222-222222222222} = {11111111-1111-1111-1111-111111111111}\nEndGlobalSection\nEndGlobal\n");

            string slnxPath = Path.Combine(tempDir, "Demo.slnx");
            File.WriteAllText(slnxPath, "<Solution><Folder Name=\"/src/\"><Project Path=\"App/App.csproj\" /></Folder></Solution>");

            try
            {
                var tree = new SidebarFileTree(null);
                tree.SetRootPath(slnPath);
                Assert.Equal(slnPath, tree.RootPath);

                tree.SetRootPath(slnxPath);
                Assert.Equal(slnxPath, tree.RootPath);

                tree.SetRootPath(tempDir);
                tree.Refresh();

                tree.SetRootPath("");
                Assert.Equal("", tree.RootPath);
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void Shell_SettingsKeybindingsAndPtyHost_CoverEdgePaths()
        {
            string extSettingId = "covtest.sampleSetting";
            SettingsManager.RegisterExtensionSetting(new SettingDescriptor(extSettingId, "Sample", "boolean", "true"));
            string prevSetting = SettingsManager.Get(extSettingId);
            try
            {
                SettingsManager.Set(extSettingId, "false");
                Assert.False(SettingsManager.Get<bool>(extSettingId, true));
                SettingsManager.UnregisterExtensionSettings("covtest");
            }
            finally
            {
                SettingsManager.UnregisterExtensionSettings("covtest");
            }
            Assert.NotNull(prevSetting);

            const string testCmdId = "CovTest.Command";
            try
            {
                KeybindingsManager.SetShortcut(testCmdId, "Ctrl+Alt+K");
                Assert.True(KeybindingsManager.HasCustomShortcut(testCmdId));
                Assert.Equal("Ctrl+Alt+K", KeybindingsManager.GetShortcut(testCmdId, "F8"));
                KeybindingsManager.ResetShortcut(testCmdId);
                Assert.False(KeybindingsManager.HasCustomShortcut(testCmdId));
            }
            finally
            {
                KeybindingsManager.ResetShortcut(testCmdId);
            }

            using var pty = new PtyHost();
            Assert.Throws<ArgumentNullException>(() => pty.Write(null!, 0, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => pty.Write(new byte[4], -1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => pty.Write(new byte[4], 2, 5));
            pty.Write("");
            pty.Resize(120, 40);
        }

        [AvaloniaFact]
        public void Shell_ShellWindow_DebugHelpDeployValidationAndUiFeatures_WorkCleanly()
        {
            Assert.True(ShellWindow.TryParseSafeDeployCommand("\"C:\\tools\\flash.exe\" --port COM3", out string exe, out var args, out _));
            Assert.Equal("C:\\tools\\flash.exe", exe);
            Assert.Equal(new[] { "--port", "COM3" }, args);

            Assert.False(ShellWindow.TryParseSafeDeployCommand("", out _, out _, out _));
            Assert.False(ShellWindow.TryParseSafeDeployCommand("flash.exe && calc", out _, out _, out _));
            Assert.False(ShellWindow.TryParseSafeDeployCommand("cmd.exe /c dir", out _, out _, out _));
            Assert.False(ShellWindow.TryParseSafeDeployCommand("\"unterminated", out _, out _, out _));

            var window = CreateInitializedWindow();
            string prevVim = SettingsManager.Get("editor.vimEnabled");
            try
            {
                Assert.Equal("welcome-tour", window.ResolveContextualHelpTopicId());
                Assert.Equal("Workspace Tour", window.ResolveContextualHelpLabel());

                window.ToggleVim();
                Assert.NotEqual(prevVim, SettingsManager.Get("editor.vimEnabled"));
                window.ToggleVim();

                window.RebuildKeyBindings();
                window.FocusOutputTab("Build");
                window.AppendToOutput("Build", "Coverage test output\n");

                window.OpenGitDiffPage("Program.cs");
                var diffView = window.CreateGitDiffView("Program.cs");
                Assert.NotNull(diffView);

                window.StartDebugging();
                ShellWindow.DebugStartCommand(window);
                ShellWindow.DebugStepOverCommand(window);
                ShellWindow.DebugStepIntoCommand(window);
                ShellWindow.DebugStepOutCommand(window);
                ShellWindow.DebugStopCommand(window);

                window.ShowAboutDialog();
                window.OpenHelpTopic("shortcuts-reference", "Test Context");
                window.ExecuteHelpTryItCommand("View.CommandPalette");
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                SettingsManager.Set("editor.vimEnabled", prevVim);
                CloseWindowCleanly(window);
            }
        }

        // =========================================================================
        // 4. SpanCoder.Extensions.{HtmlPreview,Prettier,Languages} IPC Edge Coverage
        // =========================================================================

        [Fact]
        public async Task Extensions_HtmlPreview_HandlesCommandAndInvalidManifestCleanly()
        {
            Assert.False(SpanCoder.Extensions.HtmlPreview.Program.IsValidFrameLength(0));
            Assert.False(SpanCoder.Extensions.HtmlPreview.Program.IsValidFrameLength(-1));
            Assert.False(SpanCoder.Extensions.HtmlPreview.Program.IsValidFrameLength(SpanCoder.Extensions.HtmlPreview.Program.MaxIpcFrameBytes + 1));
            Assert.True(SpanCoder.Extensions.HtmlPreview.Program.IsValidFrameLength(64));

            // Missing manifest returns cleanly
            await SpanCoder.Extensions.HtmlPreview.Program.RunAsync(1, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"), CancellationToken.None);

            string manifestPath = FindPluginManifestPath("SpanCoder.Extensions.HtmlPreview");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task clientTask = SpanCoder.Extensions.HtmlPreview.Program.RunAsync(port, manifestPath, cts.Token);

            using var serverClient = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = serverClient.GetStream();

            byte[] regFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(regFrame, out var regHdr));
            Assert.Equal(MessageTypes.RegisterExtension, regHdr.Type);

            string activeFile = "index.html";
            string html = "<h1>Hi</h1>";
            byte[] cmdBuf = new byte[BinaryMessageSerializer.HeaderSize + 16 + (activeFile.Length + html.Length + 32) * 2];
            int cmdLen = BinaryMessageSerializer.WriteExecuteExtensionCommandWithContext(cmdBuf, "html-preview.show", activeFile, html);
            await stream.WriteAsync(cmdBuf.AsMemory(0, cmdLen), cts.Token);
            await stream.FlushAsync(cts.Token);

            byte[] updateFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(updateFrame, out var updHdr));
            Assert.Equal(MessageTypes.UpdateExtensionPanel, updHdr.Type);

            cts.Cancel();
            serverClient.Close();
            await clientTask;
        }

        [Fact]
        public async Task Extensions_Prettier_HandlesFormatDocumentAndSettingsViaTcp()
        {
            Assert.False(SpanCoder.Extensions.Prettier.Program.IsValidFrameLength(0));
            Assert.True(SpanCoder.Extensions.Prettier.Program.IsValidFrameLength(128));
            var psi = SpanCoder.Extensions.Prettier.Program.BuildPrettierProcessStartInfo("test.js");
            Assert.NotNull(psi);

            string manifestPath = FindPluginManifestPath("SpanCoder.Extensions.Prettier");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task clientTask = SpanCoder.Extensions.Prettier.Program.RunAsync(port, manifestPath, cts.Token);

            using var serverClient = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = serverClient.GetStream();

            _ = await ReadFrameAsync(stream, cts.Token); // RegisterExtension

            // Send setting changed + format request (.json)
            byte[] setBuf = new byte[BinaryMessageSerializer.HeaderSize + 256];
            int setLen = BinaryMessageSerializer.WriteExtensionSettingChanged(setBuf, "prettier.tabWidth", "4");
            await stream.WriteAsync(setBuf.AsMemory(0, setLen), cts.Token);

            string fPath = "data.json";
            string content = "{\"x\":1}";
            byte[] fmtBuf = new byte[BinaryMessageSerializer.HeaderSize + 64 + (fPath.Length + content.Length) * 2];
            int fmtLen = BinaryMessageSerializer.WriteFormatDocumentRequest(fmtBuf, 7, fPath, content);
            await stream.WriteAsync(fmtBuf.AsMemory(0, fmtLen), cts.Token);
            await stream.FlushAsync(cts.Token);

            byte[] respFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(respFrame, out var respHdr));
            Assert.Equal(MessageTypes.FormatDocumentResponse, respHdr.Type);
            string formatted = BinaryMessageSerializer.ParseFormatDocumentResponse(respFrame, out int respDocId);
            Assert.Equal(7, respDocId);
            Assert.Contains("\"x\": 1", formatted);

            cts.Cancel();
            serverClient.Close();
            await clientTask;
        }

        // =========================================================================
        // 5. Batch 2 High-Impact Coverage: EngineHost LSP Round-Trips, AiToolsRegistry,
        //    ShellWindow Extensions + Layout Commands, CSharpLexer, Languages IPC
        // =========================================================================

        [Fact]
        public async Task Engine_EngineHost_LspRoundTrips_AndSafeDebuggerPath()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SpanCoder_LspCov_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string binDir = Path.Combine(tempDir, "tools");
            Directory.CreateDirectory(binDir);
            string customGdb = Path.Combine(binDir, "gdb");
            await File.WriteAllTextAsync(customGdb, "");
            await File.WriteAllTextAsync(Path.Combine(tempDir, "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            string csFile = Path.Combine(tempDir, "Program.cs");
            string csSource = "using System;\npublic class Demo\n{\n    // TODO note\n    public int Run(int x)\n    {\n        return x + 1;\n    }\n}\n";
            await File.WriteAllTextAsync(csFile, csSource);

            string extGdb = Path.Combine(Path.GetTempPath(), "SpanCoder_ExtGdb_" + Guid.NewGuid().ToString("N"), "gdb");
            Assert.True(EngineHost.IsSafeDebuggerPath("gdb", tempDir, out _));
            Assert.True(EngineHost.IsSafeDebuggerPath("gdb-multiarch", tempDir, out _));
            Assert.False(EngineHost.IsSafeDebuggerPath("", tempDir, out _));
            Assert.False(EngineHost.IsSafeDebuggerPath("gdb & whoami", tempDir, out _));
            Assert.False(EngineHost.IsSafeDebuggerPath("cmd.exe", tempDir, out _));
            Assert.False(EngineHost.IsSafeDebuggerPath(customGdb, tempDir, out _));
            Assert.True(EngineHost.IsSafeDebuggerPath(extGdb, tempDir, out _));
            Assert.False(EngineHost.IsSafeDebuggerPath(Path.Combine(tempDir, "..", "outside.exe"), tempDir, out _));

            var received = new ConcurrentQueue<byte[]>();
            var host = new EngineHost();
            host.MessageReceived += msg => received.Enqueue(msg);
            host.Start();

            try
            {
                byte[] loadBuf = new byte[BinaryMessageSerializer.HeaderSize + 4 + csFile.Length * 2];
                int loadLen = BinaryMessageSerializer.WriteLoadFile(loadBuf, csFile);
                host.Send(loadBuf[..loadLen]);

                await WaitUntilAsync(() => received.Any(m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.LoadFileResponse));
                byte[] loadResp = received.First(m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.LoadFileResponse);
                BinaryMessageSerializer.TryParseHeader(loadResp, out var loadHdr);
                int docId = loadHdr.DocumentId;

                int runOffset = csSource.IndexOf("Run(", StringComparison.Ordinal);
                Assert.True(runOffset > 0);

                SendOffsetMessage(host, MessageTypes.AutocompleteRequest, docId, runOffset);
                SendOffsetMessage(host, MessageTypes.HoverRequest, docId, runOffset);
                SendOffsetMessage(host, MessageTypes.GotoDefinitionRequest, docId, runOffset);
                SendOffsetMessage(host, MessageTypes.FindReferencesRequest, docId, runOffset);

                byte[] symBuf = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteHeader(symBuf, MessageTypes.DocumentSymbolsRequest, symBuf.Length, docId, 0);
                host.Send(symBuf);

                byte[] foldBuf = new byte[BinaryMessageSerializer.HeaderSize];
                BinaryMessageSerializer.WriteHeader(foldBuf, MessageTypes.FoldingRangeRequest, foldBuf.Length, docId, 0);
                host.Send(foldBuf);

                const string newName = "RunDemo";
                byte[] renBuf = new byte[BinaryMessageSerializer.HeaderSize + 8 + newName.Length * 2];
                int renLen = BinaryMessageSerializer.WriteRenameRequest(renBuf, docId, runOffset, newName);
                host.Send(renBuf[..renLen]);

                await WaitUntilAsync(() =>
                    received.Any(m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.DocumentSymbolsResponse) &&
                    received.Any(m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.FoldingRangeResponse),
                    timeoutMs: 8000);

                // Give a brief moment for remaining LSP replies to emit before closing
                await WaitUntilAsync(() =>
                    received.Any(m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.HoverResponse),
                    timeoutMs: 3000);

                Assert.Contains(received, m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.DocumentSymbolsResponse);
                Assert.Contains(received, m => BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.FoldingRangeResponse);
            }
            finally
            {
                host.Stop();
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public async Task Engine_AiToolsRegistry_FileGrepEditAndPathSecurity()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SpanCoder_ToolsCov_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var registry = new AiToolsRegistry(tempDir);
                Assert.Equal(Path.GetFullPath(tempDir), registry.WorkspaceRoot);

                string writeResult = await registry.ExecuteToolInstanceAsync(
                    "write_file",
                    "{\"path\":\"sample.cs\",\"content\":\"line1\\nline2\\nline3\\n\"}",
                    CancellationToken.None);
                Assert.Contains("Successfully", writeResult, StringComparison.OrdinalIgnoreCase);

                string readResult = await registry.ExecuteToolInstanceAsync(
                    "read_file",
                    "{\"path\":\"sample.cs\",\"startLine\":2,\"endLine\":3}",
                    CancellationToken.None);
                Assert.Contains("line2", readResult);
                Assert.Contains("line3", readResult);

                string editResult = await registry.ExecuteToolInstanceAsync(
                    "edit_file_replace",
                    "{\"path\":\"sample.cs\",\"target\":\"line2\",\"replacement\":\"line2_updated\"}",
                    CancellationToken.None);
                Assert.DoesNotContain("Error:", editResult);

                string listResult = await registry.ExecuteToolInstanceAsync("list_workspace_files", "{}", CancellationToken.None);
                Assert.Contains("sample.cs", listResult);

                string grepResult = await registry.ExecuteToolInstanceAsync("search_grep", "{\"pattern\":\"line2_updated\"}", CancellationToken.None);
                Assert.Contains("line2_updated", grepResult);

                string escapeResult = await registry.ExecuteToolInstanceAsync("read_file", "{\"path\":\"../outside.txt\"}", CancellationToken.None);
                Assert.Contains("Access denied", escapeResult, StringComparison.OrdinalIgnoreCase);

                string unknownResult = await registry.ExecuteToolInstanceAsync("nonexistent_tool", "{}", CancellationToken.None);
                Assert.StartsWith("Error:", unknownResult);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [AvaloniaFact]
        public void Shell_ShellWindow_ExtensionsCommandsAndLayoutToggles()
        {
            var window = CreateInitializedWindow();
            var mockExt = new MockExtensionManager();
            try
            {
                window.ConnectExtensions(mockExt);
                var manifest = new ExtensionManifest(
                    "demo-ext",
                    new List<CommandDescriptor> { new("demo-ext.run", "Run Demo", "Tools", "Ctrl+Alt+R") },
                    new List<MenuItemDescriptor>
                    {
                        new("demo-ext.run", "Tools/Demo Extension/Run", 10),
                        new("demo-ext.run", "EditorContextMenu/Demo Context", 20)
                    },
                    new List<PanelDescriptor> { new("demo-ext-panel", "Demo Panel") },
                    new List<LanguageConfigDescriptor> { new(".zig", "//", "/*", "*/") },
                    new List<ToolbarItemDescriptor> { new("demo-ext.run", "RunDemo", null, 5) },
                    new List<SettingDescriptor>
                    {
                        new("demo-ext.flag", "Demo Flag", "boolean", "true"),
                        new("demo-ext.name", "Demo Name", "string", "val")
                    },
                    new List<StatusBarItemDescriptor>
                    {
                        new("demo-ext.left", "L", "Left Tip", "demo-ext.run", 0, 1),
                        new("demo-ext.right", "R", "Right Tip", "demo-ext.run", 1, 2)
                    },
                    new List<string> { ".zig" });

                mockExt.RaiseRegistered("demo-ext", manifest);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(window.ExtensionCommands, c => c.Id == "demo-ext.run");

                mockExt.RaisePanelUpdated("demo-ext-panel", "<p>Hello</p>");
                mockExt.RaiseStatusBarUpdated("demo-ext", "demo-ext.right", "R2", "Tip2", "demo-ext.run");
                Dispatcher.UIThread.RunJobs();

                window.ExecuteCommand("demo-ext.run");
                Assert.Contains("demo-ext.run", mockExt.ExecutedCommands);

                window.ExecuteCommand("View.SplitEditorHorizontal");
                window.ExecuteCommand("View.SplitEditorVertical");
                window.ExecuteCommand("View.UnsplitEditor");
                window.ExecuteCommand("View.ToggleMenu");
                window.ExecuteCommand("View.ToggleMenu");
                window.ExecuteCommand("View.ToggleToolbar");
                window.ExecuteCommand("View.ToggleToolbar");
                window.ExecuteCommand("View.ToggleSidebar");
                window.ExecuteCommand("View.ToggleSidebar");
                window.ExecuteCommand("View.ToggleBottomPanel");
                window.ExecuteCommand("View.ToggleBottomPanel");
                window.ExecuteCommand("View.ToggleStatusBar");
                window.ExecuteCommand("View.ToggleStatusBar");
                window.ExecuteCommand("View.ToggleZenMode");
                window.ExecuteCommand("View.ToggleZenMode");
                window.ExecuteCommand("Edit.Find");
                window.ExecuteCommand("Edit.Replace");
                window.ExecuteCommand("Edit.Undo");
                window.ExecuteCommand("Edit.Redo");
                Dispatcher.UIThread.RunJobs();

                mockExt.RaiseUnregistered("demo-ext");
                Dispatcher.UIThread.RunJobs();
                Assert.DoesNotContain(window.ExtensionCommands, c => c.Id == "demo-ext.run");
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [Fact]
        public void Shell_CSharpLexer_TokenizesRichSyntaxAndLineStates()
        {
            string[] lines =
            {
                "#region TestRegion",
                "/* multi-line start",
                "still in comment */",
                "[Fact(\"suite\")]",
                "/// <summary>xml</summary>",
                "public class Sample : BaseType",
                "{",
                "    private const int HexVal = 0xDEAD_BEEF;",
                "    private const double SciVal = 1.25e-3;",
                "    string a = @\"verbatim \"\"quoted\"\"\";",
                "    string b = $\"hello {HexVal}\";",
                "    string c = \"\"\"raw\"\"\";",
                "    public void Compute() => Console.WriteLine(a);",
                "}",
                "#endregion"
            };

            var observedTypes = new HashSet<TokenType>();
            LineState state = LineState.Normal;
            foreach (string line in lines)
            {
                var lexer = new CSharpLexer(line.AsSpan(), state);
                while (lexer.NextToken(out Token tok, out LineState next))
                {
                    observedTypes.Add(tok.Type);
                    state = next;
                }
            }

            Assert.Contains(TokenType.Preprocessor, observedTypes);
            Assert.Contains(TokenType.Comment, observedTypes);
            Assert.Contains(TokenType.Attribute, observedTypes);
            Assert.Contains(TokenType.Keyword, observedTypes);
            Assert.Contains(TokenType.String, observedTypes);
            Assert.Contains(TokenType.Number, observedTypes);
            Assert.Contains(TokenType.Method, observedTypes);
            Assert.Equal(LineState.Normal, state);
        }

        [Fact]
        public async Task Extensions_Languages_HandlesSettingsChangedAndCommands()
        {
            Assert.False(SpanCoder.Extensions.Languages.Program.IsValidFrameLength(0));
            Assert.True(SpanCoder.Extensions.Languages.Program.IsValidFrameLength(128));

            string manifestPath = FindPluginManifestPath("SpanCoder.Extensions.Languages");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task clientTask = SpanCoder.Extensions.Languages.Program.RunAsync(port, manifestPath, cts.Token);

            using var serverClient = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = serverClient.GetStream();

            _ = await ReadFrameAsync(stream, cts.Token); // RegisterExtension

            byte[] setBuf = new byte[BinaryMessageSerializer.HeaderSize + 256];
            int setLen = BinaryMessageSerializer.WriteExtensionSettingChanged(setBuf, "languages.enableDiagnostics", "true");
            await stream.WriteAsync(setBuf.AsMemory(0, setLen), cts.Token);

            byte[] cmdBuf = new byte[BinaryMessageSerializer.HeaderSize + 256];
            int cmdLen = BinaryMessageSerializer.WriteExecuteExtensionCommandWithContext(cmdBuf, "languages.cargoBuild", "src/main.rs", "fn main() {}");
            await stream.WriteAsync(cmdBuf.AsMemory(0, cmdLen), cts.Token);
            await stream.FlushAsync(cts.Token);

            byte[] statusFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(statusFrame, out var hdr));
            Assert.Equal(MessageTypes.UpdateExtensionStatusBarItem, hdr.Type);

            cts.Cancel();
            serverClient.Close();
            await clientTask;
        }

        private static void SendOffsetMessage(EngineHost host, byte type, int docId, int offset)
        {
            byte[] buf = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteHeader(buf, type, buf.Length, docId, offset);
            host.Send(buf);
        }

        private sealed class MockExtensionManager : IExtensionManager
        {
            public int Port => 0;
            public List<string> ExecutedCommands { get; } = new();

            public event Action<string, ExtensionManifest>? ExtensionRegistered;
            public event Action<string, string>? PanelContentUpdated;
            public event Action<string>? ExtensionUnregistered;
            public event Action<string, string, string, string, string>? StatusBarItemUpdated;

            public void RaiseRegistered(string id, ExtensionManifest manifest) => ExtensionRegistered?.Invoke(id, manifest);
            public void RaisePanelUpdated(string panelId, string content) => PanelContentUpdated?.Invoke(panelId, content);
            public void RaiseUnregistered(string id) => ExtensionUnregistered?.Invoke(id);
            public void RaiseStatusBarUpdated(string extId, string itemId, string text, string tooltip, string cmd)
                => StatusBarItemUpdated?.Invoke(extId, itemId, text, tooltip, cmd);

            public void ExecuteCommand(string extensionId, string commandId) => ExecutedCommands.Add(commandId);
            public void ExecuteCommandWithContext(string extensionId, string commandId, string activeFilePath, string activeContent)
                => ExecutedCommands.Add(commandId);
            public void AddPendingToken(string token, string extensionId) { }
            public Task<string?> FormatDocumentAsync(string extensionId, int documentId, string filePath, string content)
                => Task.FromResult<string?>(content);
            public void UninstallPlugin(string extensionId) { }
            public void InstallAndLaunchPlugin(string pluginDir) { }
        }

        private sealed class SpyEngineConnection : IEngineConnection
        {
            private readonly EngineHost _inner;
            private readonly List<byte[]> _sent;
            private readonly Dictionary<int, IDocumentView> _docs = new();

            public SpyEngineConnection(EngineHost inner, List<byte[]> sent)
            {
                _inner = inner;
                _sent = sent;
            }

            public void Register(IDocumentView doc) => _docs[doc.Id] = doc;

            public event Action<byte[]>? MessageReceived
            {
                add => _inner.MessageReceived += value;
                remove => _inner.MessageReceived -= value;
            }

            public void Send(byte[] message) => _sent.Add(message);

            public IDocumentView? GetDocument(int documentId)
                => _docs.TryGetValue(documentId, out var d) ? d : _inner.GetDocument(documentId);
        }

        private static byte[] Concat(params byte[][] arrays)
        {
            int total = arrays.Sum(a => a.Length);
            byte[] result = new byte[total];
            int offset = 0;
            foreach (var arr in arrays)
            {
                Buffer.BlockCopy(arr, 0, result, offset, arr.Length);
                offset += arr.Length;
            }
            return result;
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (predicate()) return;
                await Task.Delay(25);
            }
        }
    }
}
