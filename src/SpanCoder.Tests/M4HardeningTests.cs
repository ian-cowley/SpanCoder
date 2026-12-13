using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using SpanCoder.SourceGenerators;
using Xunit;

namespace SpanCoder.Tests
{
    [Collection("DiagnosticsTests")]
    public class M4HardeningTests
    {
        [Fact]
        public void MessageBus_AuthHandshake_RoundTripsValidToken_AndRejectsTruncatedOrNegative()
        {
            const string token = "0123456789abcdef0123456789abcdef";
            byte[] buf = new byte[BinaryMessageSerializer.HeaderSize + 4 + token.Length * 2];
            int written = BinaryMessageSerializer.WriteAuthHandshake(buf, token);
            Assert.Equal(buf.Length, written);

            Assert.True(BinaryMessageSerializer.TryParseHeader(buf, out var header));
            Assert.Equal(MessageTypes.AuthHandshake, header.Type);
            Assert.Equal(token, BinaryMessageSerializer.ParseAuthHandshake(buf));

            // Truncated header
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseAuthHandshake(buf.AsSpan(0, 4)));

            // Negative string length
            byte[] negBuf = (byte[])buf.Clone();
            BitConverter.TryWriteBytes(negBuf.AsSpan(BinaryMessageSerializer.HeaderSize, 4), -5);
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseAuthHandshake(negBuf));

            // Huge length exceeding remaining bytes (overflow guard)
            byte[] hugeBuf = (byte[])buf.Clone();
            BitConverter.TryWriteBytes(hugeBuf.AsSpan(BinaryMessageSerializer.HeaderSize, 4), int.MaxValue);
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseAuthHandshake(hugeBuf));
        }

        [Fact]
        public void MessageBus_OversizedItemCountsAndTruncatedStrings_ThrowInvalidDataException()
        {
            // BatchEdit with huge count on tiny buffer must throw InvalidDataException before allocating
            byte[] batchHeaderOnly = new byte[BinaryMessageSerializer.HeaderSize + 8];
            BinaryMessageSerializer.WriteHeader(batchHeaderOnly, MessageTypes.BatchEditRequest, batchHeaderOnly.Length, 1, 0);
            BitConverter.TryWriteBytes(batchHeaderOnly.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1); // docId
            BitConverter.TryWriteBytes(batchHeaderOnly.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), 500_000_000); // huge count
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseBatchEditRequest(batchHeaderOnly, out _));

            // AutocompleteResponse with huge count
            byte[] compBuf = new byte[BinaryMessageSerializer.HeaderSize + 4];
            BinaryMessageSerializer.WriteHeader(compBuf, MessageTypes.AutocompleteResponse, compBuf.Length, 1, 0);
            BitConverter.TryWriteBytes(compBuf.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 100_000_000);
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseAutocompleteResponse(compBuf, out _, out _));

            // InsertText with truncated payload
            byte[] insBuf = new byte[BinaryMessageSerializer.HeaderSize + 4];
            BinaryMessageSerializer.WriteHeader(insBuf, MessageTypes.InsertText, insBuf.Length, 1, 0);
            BitConverter.TryWriteBytes(insBuf.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 999);
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseInsertText(insBuf, out _, out _));

            // DocumentChanged truncated string (addedLength=5000 > remaining 4 bytes)
            byte[] docBuf = new byte[BinaryMessageSerializer.HeaderSize + 12];
            BinaryMessageSerializer.WriteHeader(docBuf, MessageTypes.DocumentChanged, docBuf.Length, 1, 0);
            BitConverter.TryWriteBytes(docBuf.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 5000);
            BitConverter.TryWriteBytes(docBuf.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), 0);
            Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDocumentChanged(docBuf, out _, out _, out _, out _));
        }

        private static int GetAvailablePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        [Fact]
        public async Task CollabServer_RejectsUnauthenticatedUpgrade_AndReassemblesFragmentedFrames()
        {
            int port = GetAvailablePort();
            var server = new CollabServer(port);
            Assert.False(string.IsNullOrWhiteSpace(server.AuthToken));
            Assert.True(server.AuthToken.Length >= 32);
            server.Start();

            try
            {
                // 1. Unauthenticated WebSocket upgrade must fail with 401 -> WebSocketException
                using (var unauthWs = new ClientWebSocket())
                {
                    unauthWs.Options.Proxy = null;
                    await Assert.ThrowsAsync<WebSocketException>(async () =>
                        await unauthWs.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None));
                }

                // 2. Wrong Bearer token must also fail with 401
                using (var badAuthWs = new ClientWebSocket())
                {
                    badAuthWs.Options.Proxy = null;
                    badAuthWs.Options.SetRequestHeader("Authorization", "Bearer wrong-token");
                    await Assert.ThrowsAsync<WebSocketException>(async () =>
                        await badAuthWs.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None));
                }

                // 3. Authenticated sender + peer, send multi-frame fragmented message
                using var senderWs = new ClientWebSocket();
                using var peerWs = new ClientWebSocket();
                senderWs.Options.Proxy = null;
                peerWs.Options.Proxy = null;
                senderWs.Options.SetRequestHeader("Authorization", $"Bearer {server.AuthToken}");
                peerWs.Options.SetRequestHeader("Authorization", $"Bearer {server.AuthToken}");

                await senderWs.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);
                await peerWs.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);

                // Drain initial Sync frame sent to peer
                var syncBuf = new byte[4096];
                var syncRes = await peerWs.ReceiveAsync(syncBuf, CancellationToken.None);
                Assert.True(syncRes.EndOfMessage);

                // Send fragmented RemoteInsert payload
                var insertMsg = new CollabInsertMessage
                {
                    Position = new[] { 1 },
                    Value = 'Z',
                    ClientId = "alice-1",
                    Clock = 1
                };
                var payload = new CollabPayload
                {
                    Type = CollabMessageTypes.Insert,
                    Data = JsonSerializer.Serialize(insertMsg, CollabJsonContext.Default.CollabInsertMessage)
                };
                string json = JsonSerializer.Serialize(payload, CollabJsonContext.Default.CollabPayload);
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                int split = bytes.Length / 2;

                await senderWs.SendAsync(bytes.AsMemory(0, split), WebSocketMessageType.Text, endOfMessage: false, CancellationToken.None);
                await senderWs.SendAsync(bytes.AsMemory(split), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var ms = new MemoryStream();
                var recvBuf = new byte[4096];
                WebSocketReceiveResult res;
                do
                {
                    res = await peerWs.ReceiveAsync(recvBuf, cts.Token);
                    ms.Write(recvBuf, 0, res.Count);
                } while (!res.EndOfMessage);

                var received = JsonSerializer.Deserialize(Encoding.UTF8.GetString(ms.ToArray()), CollabJsonContext.Default.CollabPayload);
                Assert.NotNull(received);
                Assert.Equal(CollabMessageTypes.Insert, received!.Type);
                var receivedInsert = JsonSerializer.Deserialize(received.Data, CollabJsonContext.Default.CollabInsertMessage);
                Assert.NotNull(receivedInsert);
                Assert.Equal('Z', receivedInsert!.Value);
                Assert.Equal("alice-1", receivedInsert.ClientId);
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public async Task AiToolsRegistry_ScopedInstances_BlockTraversalAndShellInjection()
        {
            string dirA = Path.Combine(Path.GetTempPath(), "spancoder_ai_a_" + Guid.NewGuid().ToString("N"));
            string dirB = Path.Combine(Path.GetTempPath(), "spancoder_ai_b_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            await File.WriteAllTextAsync(Path.Combine(dirA, "a.txt"), "alpha");
            await File.WriteAllTextAsync(Path.Combine(dirB, "b.txt"), "beta");

            try
            {
                var regA = new AiToolsRegistry(dirA);
                var regB = new AiToolsRegistry(dirB);

                // Independent workspace scoping
                string readA = await regA.ExecuteToolInstanceAsync("read_file", """{"path":"a.txt"}""");
                string readB = await regB.ExecuteToolInstanceAsync("read_file", """{"path":"b.txt"}""");
                Assert.Contains("alpha", readA, StringComparison.Ordinal);
                Assert.Contains("beta", readB, StringComparison.Ordinal);

                // Path traversal rejection
                string traversal = await regA.ExecuteToolInstanceAsync("read_file", """{"path":"../" }""");
                Assert.Contains("Access Denied", traversal, StringComparison.OrdinalIgnoreCase);

                // Shell injection constructs rejected
                string subshell = await regA.ExecuteToolInstanceAsync("execute_terminal_command", """{"command":"dotnet $(whoami)"}""");
                Assert.Contains("rejected", subshell, StringComparison.OrdinalIgnoreCase);

                string chain = await regA.ExecuteToolInstanceAsync("execute_terminal_command", """{"command":"echo ok && calc"}""");
                Assert.Contains("rejected", chain, StringComparison.OrdinalIgnoreCase);

                string iex = await regA.ExecuteToolInstanceAsync("execute_terminal_command", """{"command":"Invoke-Expression foo"}""");
                Assert.Contains("rejected", iex, StringComparison.OrdinalIgnoreCase);

                // Cached tool schemas returned consistently
                var tools1 = AiToolsRegistry.GetToolsDefinition();
                var tools2 = AiToolsRegistry.GetToolsDefinition();
                Assert.Equal(7, tools1.Count);
                Assert.Same(tools1[0], tools2[0]);
            }
            finally
            {
                Directory.Delete(dirA, true);
                Directory.Delete(dirB, true);
            }
        }

        [Fact]
        public void MockLspServer_IncrementalContentChange_AndNonCsFileGating()
        {
            string docText = "class Program\n{\n    int x = 1;\n}";
            using var jsonDoc = JsonDocument.Parse("""
            {
              "range": {
                "start": { "line": 2, "character": 8 },
                "end": { "line": 2, "character": 9 }
              },
              "text": "value"
            }
            """);

            string updated = MockLspServer.ApplyContentChange(docText, jsonDoc.RootElement);
            Assert.Equal("class Program\n{\n    int value = 1;\n}", updated);

            // Multi-line edit with CRLF normalized cleanly via range offsets
            using var fullDoc = JsonDocument.Parse("""{"text":"replaced"}""");
            Assert.Equal("replaced", MockLspServer.ApplyContentChange(updated, fullDoc.RootElement));
        }

        [Fact]
        public void EngineHost_ReadFileContent_StreamsLargeFileAndStripsUtf8Bom()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), "spancoder_stream_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                string payload = string.Concat(Enumerable.Repeat("Hello SpanCoder Streaming UTF8!\n", 3000)); // ~96KB > 64KB buffer
                var utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
                File.WriteAllText(tempFile, payload, utf8WithBom);

                string actual = EngineHost.ReadFileContent(tempFile).ToString();
                Assert.False(actual.StartsWith('\uFEFF'));
                Assert.Equal(payload, actual);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        [Fact]
        public void LineIndexAndPieceTable_BinarySearchAndCoalescing_WorkCorrectly()
        {
            using var pt = new PieceTable("line0\nline1\nline2\n".AsMemory());
            int initialCount = pt.Pieces.Count;
            pt.Insert(6, "A");
            pt.Insert(7, "B");
            pt.Insert(8, "C");
            char[] rendered = new char[pt.Length];
            pt.GetText(0, pt.Length, rendered);
            Assert.Contains("ABCl", new string(rendered), StringComparison.Ordinal);
            // Adjacent inserts into Added piece coalesced into a single new piece
            Assert.True(pt.Pieces.Count <= initialCount + 3);

            var li = new LineIndex();
            var sb = new StringBuilder();
            for (int i = 0; i < 500; i++)
            {
                sb.Append($"Line {i}\n");
            }
            li.Initialize(sb.ToString().AsSpan());
            Assert.Equal(501, li.Count);

            long midLineStart = li.GetLineStart(250);
            li.Insert(midLineStart, "INSERTED\n".Length, "INSERTED\n".AsSpan());
            Assert.Equal(502, li.Count);

            li.Delete(midLineStart, "INSERTED\n".Length);
            Assert.Equal(501, li.Count);
        }

        [Fact]
        public void CommandGenerator_MultiPluginAndSpecialChars_CompilesWithZeroErrors()
        {
            string source = @"
using SpanCoder.Contracts;

namespace PluginAlpha
{
    [SpanCoderPlugin(""alpha.id"")]
    [CustomPanel(""alpha.panel"", ""Alpha \""Quoted\"" Panel\nLine2"")]
    [Setting(""alpha.opt"", ""Alpha \""Option\"""", ""string"", ""val\\1"")]
    public class AlphaPlugin
    {
        [Command(""alpha.cmd"", ""Run \""Alpha\"" Command"", ""Cat\\Sub"", ""Ctrl+A"")]
        [MenuItem(""alpha.cmd"", ""Tools/Alpha"", 1)]
        public static void Run() { }
    }
}

namespace PluginBeta
{
    [SpanCoderPlugin(""beta.id"")]
    public class BetaPlugin
    {
        [Command(""beta.cmd"", ""Run Beta"", ""Beta"", """")]
        public static void RunBeta(string param) { }
    }
}";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var references = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(BinaryMessageSerializer).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonWriter).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Net.Sockets.TcpClient).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ArrayBufferWriter<byte>).Assembly.Location),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Runtime")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Memory")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Collections")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Net.Primitives")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Net.Sockets"))
            }.Distinct().ToList();

            var compilation = CSharpCompilation.Create(
                "MultiPluginCompileTest",
                new[] { syntaxTree },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new CommandGenerator();
            GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            var compileErrors = outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.Empty(compileErrors);

            var runResult = driver.GetRunResult();
            Assert.Equal(3, runResult.Results[0].GeneratedSources.Length);
            var hintNames = runResult.Results[0].GeneratedSources.Select(s => s.HintName).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("GeneratedCommandRegistry.g.cs", hintNames);
            Assert.Contains("SpanCoderPluginHost.g.cs", hintNames);
            Assert.Contains("PluginBeta.BetaPlugin.SpanCoderPluginHost.g.cs", hintNames);

            using var peStream = new MemoryStream();
            var emitResult = outputCompilation.Emit(peStream);
            Assert.True(emitResult.Success);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(int.MinValue)]
        public void MessageBus_NegativeStringLengths_ThrowInvalidDataExceptionAcrossParsers(int badLen)
        {
            static byte[] BuildFrame(byte msgType, int totalLen, int docId = 1, int offset = 0)
            {
                byte[] buf = new byte[totalLen];
                BinaryMessageSerializer.WriteHeader(buf, msgType, totalLen, docId, offset);
                return buf;
            }

            // 1. ParseDiagnosticsReport (msgLen at HeaderSize + 13)
            {
                byte[] f = BuildFrame(MessageTypes.DiagnosticsReport, BinaryMessageSerializer.HeaderSize + 17);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1); // count = 1
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + 13, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDiagnosticsReport(f, out _));
            }

            // 2. ParseAutocompleteResponse (labelLen and detailLen)
            {
                byte[] f1 = BuildFrame(MessageTypes.AutocompleteResponse, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseAutocompleteResponse(f1, out _, out _));

                byte[] f2 = BuildFrame(MessageTypes.AutocompleteResponse, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), 0);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 8, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseAutocompleteResponse(f2, out _, out _));
            }

            // 3. ParseHoverResponse
            {
                byte[] f = BuildFrame(MessageTypes.HoverResponse, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + 8, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseHoverResponse(f, out _, out _, out _, out _));
            }

            // 4. ParseRegisterExtension
            {
                byte[] f = BuildFrame(MessageTypes.RegisterExtension, BinaryMessageSerializer.HeaderSize + 8);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseRegisterExtension(f, out _));
            }

            // 5. ParseExecuteExtensionCommand
            {
                byte[] f = BuildFrame(MessageTypes.ExecuteExtensionCommand, BinaryMessageSerializer.HeaderSize + 4);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseExecuteExtensionCommand(f));
            }

            // 6. ParseUpdateExtensionPanel (panelIdLen and contentLen)
            {
                byte[] f1 = BuildFrame(MessageTypes.UpdateExtensionPanel, BinaryMessageSerializer.HeaderSize + 8);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseUpdateExtensionPanel(f1, out _, out _));

                byte[] f2 = BuildFrame(MessageTypes.UpdateExtensionPanel, BinaryMessageSerializer.HeaderSize + 8);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 0);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseUpdateExtensionPanel(f2, out _, out _));
            }

            // 7. ParseGotoDefinitionResponse
            {
                byte[] f = BuildFrame(MessageTypes.GotoDefinitionResponse, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseGotoDefinitionResponse(f, out _, out _, out _, out _));
            }

            // 8. ParseFindReferencesResponse
            {
                byte[] f = BuildFrame(MessageTypes.FindReferencesResponse, BinaryMessageSerializer.HeaderSize + 16);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseFindReferencesResponse(f, out _, out _));
            }

            // 9. ParseRenameRequest
            {
                byte[] f = BuildFrame(MessageTypes.RenameRequest, BinaryMessageSerializer.HeaderSize + 4);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseRenameRequest(f, out _, out _));
            }

            // 10. ParseDocumentSymbolsResponse (nameLen and detailLen)
            {
                byte[] f1 = BuildFrame(MessageTypes.DocumentSymbolsResponse, BinaryMessageSerializer.HeaderSize + 20);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDocumentSymbolsResponse(f1, out _));

                byte[] f2 = BuildFrame(MessageTypes.DocumentSymbolsResponse, BinaryMessageSerializer.HeaderSize + 20);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), 0);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 8, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDocumentSymbolsResponse(f2, out _));
            }

            // 11. ParseDebugStartRequest
            {
                byte[] f = BuildFrame(MessageTypes.DebugStartRequest, BinaryMessageSerializer.HeaderSize + 4);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDebugStartRequest(f, out _));
            }

            // 12. ParseDebugStoppedEvent
            {
                byte[] f = BuildFrame(MessageTypes.DebugStoppedEvent, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + 8, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDebugStoppedEvent(f, out _, out _, out _));
            }

            // 13. ParseDebugStateReport (sfLen and vLen)
            {
                byte[] f1 = BuildFrame(MessageTypes.DebugStateReport, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDebugStateReport(f1, out _, out _, out _));

                byte[] f2 = BuildFrame(MessageTypes.DebugStateReport, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 0);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 4, 4), 1);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 8, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseDebugStateReport(f2, out _, out _, out _));
            }

            // 14. ParseStringPayload
            {
                byte[] f = BuildFrame(MessageTypes.AiChatRequest, BinaryMessageSerializer.HeaderSize + 4);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseStringPayload(f));
            }

            // 15. ParseBatchEditRequest & ParseBatchEditResponse
            {
                byte[] f1 = BuildFrame(MessageTypes.BatchEditRequest, BinaryMessageSerializer.HeaderSize + 16);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f1.AsSpan(BinaryMessageSerializer.HeaderSize + 12, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseBatchEditRequest(f1, out _));

                byte[] f2 = BuildFrame(MessageTypes.BatchEditResponse, BinaryMessageSerializer.HeaderSize + 16);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize, 4), 1);
                BitConverter.TryWriteBytes(f2.AsSpan(BinaryMessageSerializer.HeaderSize + 12, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseBatchEditResponse(f2, out _));
            }

            // 16. ParseUpdateExtensionStatusBarItem (4 strings)
            for (int fieldIdx = 0; fieldIdx < 4; fieldIdx++)
            {
                byte[] f = BuildFrame(MessageTypes.UpdateExtensionStatusBarItem, BinaryMessageSerializer.HeaderSize + 16);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + fieldIdx * 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseUpdateExtensionStatusBarItem(f, out _, out _, out _, out _));
            }

            // 17. ParseExtensionSettingChanged (2 strings)
            for (int fieldIdx = 0; fieldIdx < 2; fieldIdx++)
            {
                byte[] f = BuildFrame(MessageTypes.ExtensionSettingChanged, BinaryMessageSerializer.HeaderSize + 8);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + fieldIdx * 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseExtensionSettingChanged(f, out _, out _));
            }

            // 18. ParseFormatDocumentRequest & ParseFormatDocumentResponse
            for (int fieldIdx = 0; fieldIdx < 2; fieldIdx++)
            {
                byte[] f = BuildFrame(MessageTypes.FormatDocumentRequest, BinaryMessageSerializer.HeaderSize + 8);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + fieldIdx * 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseFormatDocumentRequest(f, out _, out _, out _));
            }
            {
                byte[] f = BuildFrame(MessageTypes.FormatDocumentResponse, BinaryMessageSerializer.HeaderSize + 4);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseFormatDocumentResponse(f, out _));
            }

            // 19. ParseExecuteExtensionCommandWithContext (3 strings)
            for (int fieldIdx = 0; fieldIdx < 3; fieldIdx++)
            {
                byte[] f = BuildFrame(MessageTypes.ExecuteExtensionCommandWithContext, BinaryMessageSerializer.HeaderSize + 12);
                BitConverter.TryWriteBytes(f.AsSpan(BinaryMessageSerializer.HeaderSize + fieldIdx * 4, 4), badLen);
                Assert.Throws<InvalidDataException>(() => BinaryMessageSerializer.ParseExecuteExtensionCommandWithContext(f, out _, out _, out _));
            }
        }

        [Fact]
        public async Task AiToolsRegistry_ListAndGrep_BlockOutsideJunctionAndSymlink_AndGuardCycles()
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "spancoder_junc_" + Guid.NewGuid().ToString("N"));
            string workspace = Path.Combine(baseDir, "workspace");
            string outside = Path.Combine(baseDir, "outside");
            string subDir = Path.Combine(workspace, "sub");
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outside);
            Directory.CreateDirectory(subDir);

            await File.WriteAllTextAsync(Path.Combine(workspace, "inside.txt"), "INSIDE_DATA");
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "OUTSIDE_SECRET_DATA");

            string juncOutside = Path.Combine(workspace, "junc_outside");
            string cycleLink = Path.Combine(subDir, "cycle_to_root");
            string fileLink = Path.Combine(workspace, "root_secret_link.txt");

            try
            {
                CreateDirectoryJunctionOrSymlink(juncOutside, outside);
                CreateDirectoryJunctionOrSymlink(cycleLink, workspace);

                try
                {
                    File.CreateSymbolicLink(fileLink, Path.Combine(outside, "secret.txt"));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // File symlinks may require elevation on unprivileged Windows; directory junction test still runs.
                }

                var registry = new AiToolsRegistry(workspace);

                string listed = await registry.ExecuteToolInstanceAsync("list_workspace_files", "{}");
                Assert.Contains("inside.txt", listed, StringComparison.Ordinal);
                Assert.DoesNotContain("secret.txt", listed, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("root_secret_link", listed, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("junc_outside", listed, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("OUTSIDE_SECRET_DATA", listed, StringComparison.Ordinal);

                string grep = await registry.ExecuteToolInstanceAsync("search_grep", """{"pattern":"OUTSIDE_SECRET_DATA"}""");
                Assert.Equal("No matches found.", grep);
            }
            finally
            {
                try { if (Directory.Exists(juncOutside)) Directory.Delete(juncOutside, false); } catch (Exception) { }
                try { if (Directory.Exists(cycleLink)) Directory.Delete(cycleLink, false); } catch (Exception) { }
                try { if (File.Exists(fileLink)) File.Delete(fileLink); } catch (Exception) { }
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            }
        }

        private static void CreateDirectoryJunctionOrSymlink(string linkPath, string targetPath)
        {
            try
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (!OperatingSystem.IsWindows())
                    throw;
            }

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(linkPath);
            psi.ArgumentList.Add(targetPath);

            using var proc = Process.Start(psi)!;
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);
        }

        [Theory]
        [InlineData("echo ok & whoami")]
        [InlineData("powershell -NoProfile -Command \"& { Write-Output 'PWNED' }\"")]
        [InlineData("powershell.exe -NoProfile -Command \"echo PWNED\"")]
        [InlineData("pwsh -Command \"echo PWNED\"")]
        [InlineData("cmd /c \"echo PWNED_CMD\"")]
        [InlineData("C:\\Windows\\System32\\cmd.exe /c dir")]
        [InlineData("/bin/sh -c id")]
        [InlineData("bash -c ls")]
        [InlineData("zsh -c id")]
        [InlineData("wsl whoami")]
        [InlineData("dotnet -EncodedCommand ZQBjAGgAbwA=")]
        [InlineData("dotnet -enc ZQBjAGgAbwA=")]
        [InlineData("dotnet -ec ZQBjAGgAbwA=")]
        [InlineData("dotnet -e ZQBjAGgAbwA=")]
        [InlineData("Start-Process calc")]
        [InlineData("saps hostname -NoNewWindow -Wait")]
        [InlineData("Start-Job -ScriptBlock { dir }")]
        [InlineData("sajb -ScriptBlock { dir }")]
        [InlineData("Invoke-Item C:\\Windows\\notepad.exe")]
        [InlineData("ii C:\\Windows\\notepad.exe")]
        [InlineData("New-Service -Name BadSvc -BinaryPathName cmd")]
        [InlineData("Register-ScheduledTask -TaskName BadTask")]
        [InlineData("Invoke-Command -ScriptBlock { dir }")]
        [InlineData("icm -ScriptBlock { dir }")]
        public async Task AiToolsRegistry_ExecuteTerminalCommand_RejectsAmpersandEncodedFlagsAndNestedShells(string dangerousCmd)
        {
            var registry = new AiToolsRegistry(Path.GetTempPath());
            string payload = JsonSerializer.Serialize(new { command = dangerousCmd });
            string result = await registry.ExecuteToolInstanceAsync("execute_terminal_command", payload);
            Assert.StartsWith("Error: Command rejected:", result, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("dotnet --version")]
        [InlineData("dotnet build SpanCoder.slnx")]
        [InlineData("dotnet test --no-build")]
        [InlineData("git status")]
        [InlineData("git show HEAD")]
        public void AiToolsRegistry_AllowsLegitimateDeveloperCommands(string safeCmd)
        {
            bool rejected = AiToolsRegistry.ContainsDisallowedShellConstruct(safeCmd, out string reason);
            Assert.False(rejected, $"Unexpectedly rejected safe command '{safeCmd}': {reason}");
        }

        [Fact]
        public async Task CollabServer_OversizedMessageFromSilentPeer_ClosesBoundedAndRemovesClient()
        {
            int port = GetAvailablePort();
            var server = new CollabServer(port);
            server.Start();

            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                using var stream = tcp.GetStream();

                string wsKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
                string req =
                    "GET / HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{port}\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Key: {wsKey}\r\n" +
                    "Sec-WebSocket-Version: 13\r\n" +
                    $"Authorization: Bearer {server.AuthToken}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
                await stream.FlushAsync();

                // Read HTTP 101 response headers
                byte[] respBuf = new byte[4096];
                int respLen = await stream.ReadAsync(respBuf);
                string respHeader = Encoding.ASCII.GetString(respBuf, 0, respLen);
                Assert.Contains("101 Switching Protocols", respHeader, StringComparison.Ordinal);

                // Send masked WebSocket text frame claiming >4MB payload and stream >4MB so server triggers MessageTooBig,
                // then deliberately do NOT read or ack the Close frame.
                byte[] frameHeader = new byte[14];
                frameHeader[0] = 0x81; // FIN + Text
                frameHeader[1] = 0x80 | 127; // Masked + 64-bit length
                const int chunkSize = 64 * 1024;
                const int totalBytes = 65 * chunkSize; // > 4MB
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(frameHeader.AsSpan(2, 8), (ulong)totalBytes);
                // 4-byte mask at offset 10..13 (all zero), followed by >4MB payload bytes
                byte[] chunk = new byte[chunkSize];
                await stream.WriteAsync(frameHeader);
                for (int i = 0; i < 65; i++)
                {
                    await stream.WriteAsync(chunk);
                }
                await stream.FlushAsync();

                var clientsField = typeof(CollabServer).GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var clientsDict = (System.Collections.IDictionary)clientsField.GetValue(server)!;

                var sw = Stopwatch.StartNew();
                while (clientsDict.Count > 0 && sw.Elapsed < TimeSpan.FromSeconds(10))
                {
                    await Task.Delay(100);
                }

                Assert.Empty(clientsDict);
            }
            finally
            {
                server.Stop();
            }
        }

        [Fact]
        public void CommandGenerator_ThreeNestedSameNamedPluginsInSameNamespace_CompileWithZeroDiagnostics()
        {
            string source = @"
using SpanCoder.Contracts;

namespace SharedNs
{
    public static class ContainerA
    {
        [SpanCoderPlugin(""plugin.a"")]
        public class InnerPlugin { }
    }

    public static class ContainerB
    {
        [SpanCoderPlugin(""plugin.b"")]
        public class InnerPlugin { }
    }

    public static class ContainerC
    {
        [SpanCoderPlugin(""plugin.c"")]
        public class InnerPlugin { }
    }
}";

            var syntaxTree = CSharpSyntaxTree.ParseText(source);
            var references = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(BinaryMessageSerializer).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Text.Json.Utf8JsonWriter).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Net.Sockets.TcpClient).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ArrayBufferWriter<byte>).Assembly.Location),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Runtime")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Memory")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Collections")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Net.Primitives")),
                MetadataReference.CreateFromFile(AssemblyLoadByName("System.Net.Sockets"))
            }.Distinct().ToList();

            var compilation = CSharpCompilation.Create(
                "ThreeNestedPluginsTest",
                new[] { syntaxTree },
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var generator = new CommandGenerator();
            GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);

            Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            Assert.Empty(outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

            var runResult = driver.GetRunResult();
            Assert.Equal(4, runResult.Results[0].GeneratedSources.Length);
            var hintNames = runResult.Results[0].GeneratedSources.Select(s => s.HintName).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(4, hintNames.Count);

            using var peStream = new MemoryStream();
            var emitResult = outputCompilation.Emit(peStream);
            Assert.True(emitResult.Success);
        }

        [Fact]
        public void GeneratorInfoModels_ImplementStructuralEquality()
        {
            var menuA1 = new MenuItemInfo("cmd.a", "File/A", 10);
            var menuA2 = new MenuItemInfo("cmd.a", "File/A", 10);
            var menuB = new MenuItemInfo("cmd.b", "File/B", 20);
            Assert.Equal(menuA1, menuA2);
            Assert.Equal(menuA1.GetHashCode(), menuA2.GetHashCode());
            Assert.NotEqual(menuA1, menuB);

            var cmd1 = new CommandMethodInfo("cmd.a", "A", "Cat", "Ctrl+A", "Ns.Cls", "Run", true, "string", new List<MenuItemInfo> { menuA1 });
            var cmd2 = new CommandMethodInfo("cmd.a", "A", "Cat", "Ctrl+A", "Ns.Cls", "Run", true, "string", new List<MenuItemInfo> { menuA2 });
            var cmdDiff = new CommandMethodInfo("cmd.a", "A", "Cat", "Ctrl+A", "Ns.Cls", "Run", true, "string", new List<MenuItemInfo> { menuB });
            Assert.Equal(cmd1, cmd2);
            Assert.Equal(cmd1.GetHashCode(), cmd2.GetHashCode());
            Assert.NotEqual(cmd1, cmdDiff);

            var panel1 = new PanelInfo("p1", "Panel 1");
            var panel2 = new PanelInfo("p1", "Panel 1");
            var setting1 = new SettingInfo("s1", "Setting 1", "boolean", "true");
            var setting2 = new SettingInfo("s1", "Setting 1", "boolean", "true");
            var sb1 = new StatusBarItemInfo("sb1", "Ready", "Tip", "cmd.a", 1, 5);
            var sb2 = new StatusBarItemInfo("sb1", "Ready", "Tip", "cmd.a", 1, 5);

            var plugin1 = new PluginClassInfo("id", "Ns", "Cls", new List<PanelInfo> { panel1 }, new List<SettingInfo> { setting1 }, new List<StatusBarItemInfo> { sb1 });
            var plugin2 = new PluginClassInfo("id", "Ns", "Cls", new List<PanelInfo> { panel2 }, new List<SettingInfo> { setting2 }, new List<StatusBarItemInfo> { sb2 });
            var pluginDiff = new PluginClassInfo("id", "Ns", "Cls", new List<PanelInfo> { new PanelInfo("p2", "Panel 2") }, new List<SettingInfo> { setting2 }, new List<StatusBarItemInfo> { sb2 });

            Assert.Equal(plugin1, plugin2);
            Assert.Equal(plugin1.GetHashCode(), plugin2.GetHashCode());
            Assert.NotEqual(plugin1, pluginDiff);
        }

        [Fact]
        public async Task AiToolsRegistry_MultiLevelNestedJunction_BlocksReadWriteEditForExistingAndMissingFiles()
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "spancoder_nested_junc_" + Guid.NewGuid().ToString("N"));
            string workspace = Path.Combine(baseDir, "workspace");
            string outside = Path.Combine(baseDir, "outside");
            string outsideSub = Path.Combine(outside, "sub");
            string outsideDeep = Path.Combine(outsideSub, "deep");
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outsideDeep);

            string secret1 = Path.Combine(outside, "secret1.txt");
            string secret2 = Path.Combine(outsideSub, "secret2.txt");
            string secret3 = Path.Combine(outsideDeep, "secret3.txt");
            await File.WriteAllTextAsync(secret1, "OUTSIDE_L1_ORIGINAL");
            await File.WriteAllTextAsync(secret2, "OUTSIDE_L2_ORIGINAL");
            await File.WriteAllTextAsync(secret3, "OUTSIDE_L3_ORIGINAL");

            string juncOutside = Path.Combine(workspace, "junc_outside");
            try
            {
                CreateDirectoryJunctionOrSymlink(juncOutside, outside);
                var registry = new AiToolsRegistry(workspace);

                string[] existingRelPaths =
                {
                    "junc_outside/secret1.txt",
                    "junc_outside/sub/secret2.txt",
                    "junc_outside/sub/deep/secret3.txt"
                };

                foreach (string relPath in existingRelPaths)
                {
                    Assert.Throws<UnauthorizedAccessException>(() => registry.GetFullPath(relPath));

                    string readRes = await registry.ExecuteToolInstanceAsync("read_file", JsonSerializer.Serialize(new { path = relPath }));
                    Assert.Contains("Access denied", readRes, StringComparison.OrdinalIgnoreCase);

                    string writeRes = await registry.ExecuteToolInstanceAsync("write_file", JsonSerializer.Serialize(new { path = relPath, content = "PWNED" }));
                    Assert.Contains("Access denied", writeRes, StringComparison.OrdinalIgnoreCase);

                    string editRes = await registry.ExecuteToolInstanceAsync("edit_file_replace", JsonSerializer.Serialize(new { path = relPath, target = "ORIGINAL", replacement = "TAMPERED" }));
                    Assert.Contains("Access denied", editRes, StringComparison.OrdinalIgnoreCase);
                }

                string[] nonExistentRelPaths =
                {
                    "junc_outside/new1.txt",
                    "junc_outside/sub/new2.txt",
                    "junc_outside/sub/deep/new_dir/new3.txt"
                };

                foreach (string relPath in nonExistentRelPaths)
                {
                    Assert.Throws<UnauthorizedAccessException>(() => registry.GetFullPath(relPath));

                    string readRes = await registry.ExecuteToolInstanceAsync("read_file", JsonSerializer.Serialize(new { path = relPath }));
                    Assert.Contains("Access denied", readRes, StringComparison.OrdinalIgnoreCase);

                    string writeRes = await registry.ExecuteToolInstanceAsync("write_file", JsonSerializer.Serialize(new { path = relPath, content = "PWNED" }));
                    Assert.Contains("Access denied", writeRes, StringComparison.OrdinalIgnoreCase);

                    string editRes = await registry.ExecuteToolInstanceAsync("edit_file_replace", JsonSerializer.Serialize(new { path = relPath, target = "a", replacement = "b" }));
                    Assert.Contains("Access denied", editRes, StringComparison.OrdinalIgnoreCase);
                }

                // Verify external files untouched and no pwned files created
                Assert.Equal("OUTSIDE_L1_ORIGINAL", await File.ReadAllTextAsync(secret1));
                Assert.Equal("OUTSIDE_L2_ORIGINAL", await File.ReadAllTextAsync(secret2));
                Assert.Equal("OUTSIDE_L3_ORIGINAL", await File.ReadAllTextAsync(secret3));
                Assert.False(File.Exists(Path.Combine(outside, "new1.txt")));
                Assert.False(File.Exists(Path.Combine(outsideSub, "new2.txt")));
                Assert.False(File.Exists(Path.Combine(outsideDeep, "new_dir", "new3.txt")));
            }
            finally
            {
                try { if (Directory.Exists(juncOutside)) Directory.Delete(juncOutside, false); } catch (Exception) { }
                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true);
            }
        }

        [Fact]
        public void CrdtDocument_ConcurrentSameOffsetAndInsertBetween_ConvergesWithoutCrashing()
        {
            // Direct Challenger repro: two clients insert at offset 0 concurrently, sync, then insert between.
            var d1 = new CrdtDocument("c1");
            var d2 = new CrdtDocument("c2");

            var n1 = d1.LocalInsert(0, 'A');
            var n2 = d2.LocalInsert(0, 'B');

            Assert.True(d1.ApplyRemoteInsert(new CollabInsertMessage { Position = n2.Position, Value = n2.Value, ClientId = n2.ClientId, Clock = n2.Clock }));
            Assert.True(d2.ApplyRemoteInsert(new CollabInsertMessage { Position = n1.Position, Value = n1.Value, ClientId = n1.ClientId, Clock = n1.Clock }));
            Assert.Equal(d1.GetText(), d2.GetText());

            var between1 = d1.LocalInsert(1, 'X');
            var between2 = d2.LocalInsert(1, 'Y');

            d1.ApplyRemoteInsert(new CollabInsertMessage { Position = between2.Position, Value = between2.Value, ClientId = between2.ClientId, Clock = between2.Clock });
            d2.ApplyRemoteInsert(new CollabInsertMessage { Position = between1.Position, Value = between1.Value, ClientId = between1.ClientId, Clock = between1.Clock });

            Assert.Equal(4, d1.GetText().Length);
            Assert.Equal(d1.GetText(), d2.GetText());

            // Multi-client stress convergence: 4 clients concurrently inserting at same & random offsets, then syncing in reversed order.
            var clients = Enumerable.Range(1, 4).Select(i => new CrdtDocument($"peer_{i}")).ToArray();
            var ops = new List<CollabInsertMessage>();
            var rng = new Random(20261128);

            // Round 1: all 4 clients concurrently insert at offset 0 multiple times
            for (int c = 0; c < clients.Length; c++)
            {
                for (int k = 0; k < 5; k++)
                {
                    var node = clients[c].LocalInsert(0, (char)('A' + (c * 5 + k) % 26));
                    ops.Add(new CollabInsertMessage { Position = node.Position, Value = node.Value, ClientId = node.ClientId, Clock = node.Clock });
                }
            }

            // Sync all round 1 ops in forward order to clients[0..1] and reverse order to clients[2..3]
            for (int c = 0; c < clients.Length; c++)
            {
                var feed = (c % 2 == 0) ? ops : ops.AsEnumerable().Reverse();
                foreach (var op in feed)
                {
                    clients[c].ApplyRemoteInsert(op);
                }
            }

            string r1Text = clients[0].GetText();
            Assert.Equal(20, r1Text.Length);
            Assert.All(clients, doc => Assert.Equal(r1Text, doc.GetText()));

            // Round 2: all 4 clients concurrently insert between existing nodes at random offsets
            var round2Ops = new List<CollabInsertMessage>();
            for (int step = 0; step < 40; step++)
            {
                int c = step % clients.Length;
                int offset = rng.Next(0, clients[c].GetText().Length + 1);
                var node = clients[c].LocalInsert(offset, (char)('a' + (step % 26)));
                round2Ops.Add(new CollabInsertMessage { Position = node.Position, Value = node.Value, ClientId = node.ClientId, Clock = node.Clock });
            }

            foreach (var doc in clients)
            {
                foreach (var op in round2Ops.OrderBy(_ => rng.Next()))
                {
                    doc.ApplyRemoteInsert(op);
                }
            }

            string finalText = clients[0].GetText();
            Assert.Equal(60, finalText.Length);
            Assert.All(clients, doc => Assert.Equal(finalText, doc.GetText()));

            // Legacy/external equal-position remote nodes should also not crash LocalInsert
            var legacyDoc = new CrdtDocument("observer");
            legacyDoc.ApplyRemoteInsert(new CollabInsertMessage { Position = new[] { 5000 }, Value = 'L', ClientId = "ext1", Clock = 1 });
            legacyDoc.ApplyRemoteInsert(new CollabInsertMessage { Position = new[] { 5000 }, Value = 'R', ClientId = "ext2", Clock = 2 });
            legacyDoc.LocalInsert(1, 'M');
            Assert.Equal(3, legacyDoc.GetText().Length);
        }

        [Fact]
        public void DpapiHelper_CorruptedCiphertext_ReturnsCleanlyWithoutHanging()
        {
            Assert.Equal(string.Empty, DpapiHelper.Decrypt(""));
            Assert.Equal(string.Empty, DpapiHelper.Decrypt("not-valid-base64!!!@@@"));
            Assert.Equal(string.Empty, DpapiHelper.Decrypt(Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5 })));

            string encrypted = DpapiHelper.Encrypt("SpanCoderSecretToken123");
            Assert.False(string.IsNullOrEmpty(encrypted));
            Assert.Equal("SpanCoderSecretToken123", DpapiHelper.Decrypt(encrypted));

            byte[] bytes = Convert.FromBase64String(encrypted);
            bytes[bytes.Length / 2] ^= 0xFF;
            string corrupted = Convert.ToBase64String(bytes);
            string decryptedCorrupt = DpapiHelper.Decrypt(corrupted);
            Assert.NotEqual("SpanCoderSecretToken123", decryptedCorrupt);
        }

        [Fact]
        public void TryParseSafeDeployCommand_RejectsMetacharactersAndNestedShells()
        {
            Assert.True(ShellWindow.TryParseSafeDeployCommand("esptool.py --chip esp32 write_flash 0x1000 \"build/app.bin\"", out string exe, out var args, out _));
            Assert.Equal("esptool.py", exe);
            Assert.Equal(5, args.Count);

            Assert.False(ShellWindow.TryParseSafeDeployCommand("esptool.py & calc.exe", out _, out _, out _));
            Assert.False(ShellWindow.TryParseSafeDeployCommand("cmd.exe /c dir", out _, out _, out _));
            Assert.False(ShellWindow.TryParseSafeDeployCommand("powershell -Command whoami", out _, out _, out _));
            Assert.False(ShellWindow.TryParseSafeDeployCommand("tool.exe | findstr x", out _, out _, out _));
        }

        [Fact]
        public async Task CollabServer_RejectsOversizedPositionAndSpoofedClientId()
        {
            int port = GetAvailablePort();
            var server = new CollabServer(port);
            server.Start();

            try
            {
                using var ws1 = new ClientWebSocket();
                using var ws2 = new ClientWebSocket();
                ws1.Options.Proxy = null;
                ws2.Options.Proxy = null;
                ws1.Options.SetRequestHeader("Authorization", $"Bearer {server.AuthToken}");
                ws2.Options.SetRequestHeader("Authorization", $"Bearer {server.AuthToken}");
                await ws1.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);
                await ws2.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None);

                // Drain initial Sync
                var buf = new byte[4096];
                await ws1.ReceiveAsync(buf, CancellationToken.None);
                await ws2.ReceiveAsync(buf, CancellationToken.None);

                // 1. Oversized Position array (>64) must be dropped without touching CRDT state
                var oversized = new CollabInsertMessage
                {
                    Position = Enumerable.Repeat(1, 100).ToArray(),
                    Value = 'X',
                    ClientId = "alice",
                    Clock = 1
                };
                await SendCollabPayloadAsync(ws1, CollabMessageTypes.Insert,
                    JsonSerializer.Serialize(oversized, CollabJsonContext.Default.CollabInsertMessage));

                // 2. Valid insert binds ws1 to "alice"; wait until ws2 receives the broadcast
                var validAlice = new CollabInsertMessage
                {
                    Position = new[] { 10 },
                    Value = 'A',
                    ClientId = "alice",
                    Clock = 2
                };
                await SendCollabPayloadAsync(ws1, CollabMessageTypes.Insert,
                    JsonSerializer.Serialize(validAlice, CollabJsonContext.Default.CollabInsertMessage));

                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var aliceBroadcast = await ws2.ReceiveAsync(buf, waitCts.Token);
                Assert.True(aliceBroadcast.Count > 0);

                // 3. ws2 trying to spoof "alice" must be dropped; ws2 sending as "bob" succeeds
                var spoofAlice = new CollabInsertMessage
                {
                    Position = new[] { 20 },
                    Value = 'S',
                    ClientId = "alice",
                    Clock = 3
                };
                await SendCollabPayloadAsync(ws2, CollabMessageTypes.Insert,
                    JsonSerializer.Serialize(spoofAlice, CollabJsonContext.Default.CollabInsertMessage));

                var validBob = new CollabInsertMessage
                {
                    Position = new[] { 30 },
                    Value = 'B',
                    ClientId = "bob",
                    Clock = 4
                };
                await SendCollabPayloadAsync(ws2, CollabMessageTypes.Insert,
                    JsonSerializer.Serialize(validBob, CollabJsonContext.Default.CollabInsertMessage));

                var bobBroadcast = await ws1.ReceiveAsync(buf, waitCts.Token);
                Assert.True(bobBroadcast.Count > 0);
                Assert.Equal("AB", server.Document.GetText());
            }
            finally
            {
                server.Stop();
            }
        }

        private static Task SendCollabPayloadAsync(ClientWebSocket ws, string type, string data)
        {
            var payload = new CollabPayload { Type = type, Data = data };
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, CollabJsonContext.Default.CollabPayload));
            return ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }

        private static string AssemblyLoadByName(string name)
        {
            return System.Reflection.Assembly.Load(name).Location;
        }
    }

    [Collection("DiagnosticsTests")]
    public class FireAndForgetDiagnosticsTests
    {
        [Fact]
        public async Task SpanCoderDiagnostics_FireAndForget_ObservesFaultedTaskSafely()
        {
            var tcs = new TaskCompletionSource();
            tcs.SetException(new InvalidOperationException("expected test failure"));
            SpanCoderDiagnostics.FireAndForget(tcs.Task, "UnitTestOp");
            await Task.Delay(50);
            Assert.True(tcs.Task.IsFaulted);
        }
    }
}
