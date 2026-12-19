using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.App;
using SpanCoder.Contracts;
using Xunit;

namespace SpanCoder.Tests
{
    [Collection("DiagnosticsTests")]
    public class ExtensionsUnitAndIpcTests
    {
        private static string FindPluginManifestPath(string projectFolderName)
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "src", projectFolderName, "plugin.json");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = Path.GetDirectoryName(dir);
            }
            throw new FileNotFoundException($"Could not locate plugin.json for {projectFolderName}");
        }

        private static async Task<byte[]> ReadFrameAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] headerBuf = new byte[BinaryMessageSerializer.HeaderSize];
            await ReadExactlyAsync(stream, headerBuf, 0, headerBuf.Length, ct);
            Assert.True(BinaryMessageSerializer.TryParseHeader(headerBuf, out var header));

            byte[] frame = new byte[header.Length];
            Array.Copy(headerBuf, 0, frame, 0, headerBuf.Length);
            if (header.Length > headerBuf.Length)
            {
                await ReadExactlyAsync(stream, frame, headerBuf.Length, header.Length - headerBuf.Length, ct);
            }
            return frame;
        }

        private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int total = 0;
            while (total < count)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), ct);
                if (read <= 0) throw new EndOfStreamException("Stream closed prematurely.");
                total += read;
            }
        }

        // -----------------------------------------------------------------
        // SpanCoder.Extensions.HtmlPreview
        // -----------------------------------------------------------------

        [Fact]
        public void HtmlPreview_GetPreviewContent_ReturnsFallbackWhenEmptyAndPreservesHtml()
        {
            string fallback = SpanCoder.Extensions.HtmlPreview.Program.GetPreviewContent("");
            Assert.Contains("No active document", fallback);

            string html = "<html><body><h1>Hello</h1></body></html>";
            string preview = SpanCoder.Extensions.HtmlPreview.Program.GetPreviewContent(html);
            Assert.Contains("Content-Security-Policy", preview, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(html, preview, StringComparison.Ordinal);
        }

        [Fact]
        public async Task HtmlPreview_MainWithoutPort_ExitsCleanly()
        {
            await SpanCoder.Extensions.HtmlPreview.Program.Main(Array.Empty<string>());
        }

        [Fact]
        public void HtmlPreview_ManifestJson_IsValid()
        {
            string json = File.ReadAllText(FindPluginManifestPath("SpanCoder.Extensions.HtmlPreview"));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            Assert.Equal("html-preview", root.GetProperty("id").GetString());
            Assert.Equal("html-preview.show", root.GetProperty("commands")[0].GetProperty("id").GetString());
            Assert.Equal("html-preview-panel", root.GetProperty("panels")[0].GetProperty("id").GetString());
            Assert.Equal(1, root.GetProperty("menuItems").GetArrayLength());
            Assert.Equal(1, root.GetProperty("toolbarItems").GetArrayLength());
        }

        [Fact]
        public async Task HtmlPreview_TcpIpc_RegistersAndRespondsWithPanelUpdate()
        {
            string manifestPath = FindPluginManifestPath("SpanCoder.Extensions.HtmlPreview");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var clientTask = SpanCoder.Extensions.HtmlPreview.Program.RunAsync(port, manifestPath, cts.Token);

            using var serverClient = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = serverClient.GetStream();

            // 1. Expect RegisterExtension
            byte[] regFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(regFrame, out var regHeader));
            Assert.Equal(MessageTypes.RegisterExtension, regHeader.Type);
            var jsonBytes = BinaryMessageSerializer.ParseRegisterExtension(regFrame, out _);
            Assert.Contains("html-preview", System.Text.Encoding.UTF8.GetString(jsonBytes));

            // 2. Send ExecuteExtensionCommandWithContext for non-empty HTML
            string cmd = "html-preview.show";
            string file = "index.html";
            string html = "<p>Preview</p>";
            byte[] cmdBuf = new byte[BinaryMessageSerializer.HeaderSize + 12 + (cmd.Length + file.Length + html.Length) * 2];
            int cmdLen = BinaryMessageSerializer.WriteExecuteExtensionCommandWithContext(cmdBuf, cmd, file, html);
            await stream.WriteAsync(cmdBuf.AsMemory(0, cmdLen), cts.Token);
            await stream.FlushAsync(cts.Token);

            byte[] updateFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(updateFrame, out var updateHeader));
            Assert.Equal(MessageTypes.UpdateExtensionPanel, updateHeader.Type);
            BinaryMessageSerializer.ParseUpdateExtensionPanel(updateFrame, out string panelId, out string content);
            Assert.Equal("html-preview-panel", panelId);
            Assert.Contains("Content-Security-Policy", content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(html, content, StringComparison.Ordinal);

            // 3. Send ExecuteExtensionCommandWithContext for empty content -> fallback HTML
            byte[] emptyCmdBuf = new byte[BinaryMessageSerializer.HeaderSize + 12 + (cmd.Length + file.Length) * 2];
            int emptyCmdLen = BinaryMessageSerializer.WriteExecuteExtensionCommandWithContext(emptyCmdBuf, cmd, file, "");
            await stream.WriteAsync(emptyCmdBuf.AsMemory(0, emptyCmdLen), cts.Token);
            await stream.FlushAsync(cts.Token);

            byte[] fallbackFrame = await ReadFrameAsync(stream, cts.Token);
            BinaryMessageSerializer.ParseUpdateExtensionPanel(fallbackFrame, out string panelId2, out string content2);
            Assert.Equal("html-preview-panel", panelId2);
            Assert.Contains("No active document", content2);

            cts.Cancel();
            serverClient.Close();
            await clientTask;
        }

        // -----------------------------------------------------------------
        // SpanCoder.Extensions.Languages
        // -----------------------------------------------------------------

        [Fact]
        public void Languages_FindCargoProjectDir_FindsNearestCargoTomlOrEmpty()
        {
            Assert.Equal("", SpanCoder.Extensions.Languages.Program.FindCargoProjectDir(""));

            string tempRoot = Path.Combine(Path.GetTempPath(), "SpanCoder_CargoTest_" + Guid.NewGuid().ToString("N"));
            string nestedSrc = Path.Combine(tempRoot, "src", "nested");
            Directory.CreateDirectory(nestedSrc);
            try
            {
                string mainRs = Path.Combine(nestedSrc, "main.rs");
                File.WriteAllText(mainRs, "fn main() {}");

                // No Cargo.toml yet
                Assert.Equal("", SpanCoder.Extensions.Languages.Program.FindCargoProjectDir(mainRs));

                // Create Cargo.toml at tempRoot
                File.WriteAllText(Path.Combine(tempRoot, "Cargo.toml"), "[package]\nname = \"demo\"");
                Assert.Equal(tempRoot, SpanCoder.Extensions.Languages.Program.FindCargoProjectDir(mainRs));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
        }

        [Fact]
        public async Task Languages_MainWithoutPort_ExitsCleanly()
        {
            await SpanCoder.Extensions.Languages.Program.Main(Array.Empty<string>());
        }

        [Fact]
        public void Languages_ManifestJson_DefinesCoreLanguagesAndCommands()
        {
            string json = File.ReadAllText(FindPluginManifestPath("SpanCoder.Extensions.Languages"));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            Assert.Equal("languages-extension", root.GetProperty("id").GetString());
            Assert.Equal(9, root.GetProperty("languages").GetArrayLength());
            Assert.Equal(".py", root.GetProperty("languages")[0].GetProperty("extension").GetString());
            Assert.Equal("#", root.GetProperty("languages")[0].GetProperty("lineComment").GetString());
            Assert.Equal(1, root.GetProperty("commands").GetArrayLength());
            Assert.Equal("languages.cargoBuild", root.GetProperty("commands")[0].GetProperty("id").GetString());
            Assert.Equal(1, root.GetProperty("settings").GetArrayLength());
            Assert.Equal(1, root.GetProperty("statusBarItems").GetArrayLength());
        }

        [Fact]
        public async Task Languages_TcpIpc_RegistersAndUpdatesStatusBarOnCargoBuild()
        {
            string manifestPath = FindPluginManifestPath("SpanCoder.Extensions.Languages");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var clientTask = SpanCoder.Extensions.Languages.Program.RunAsync(port, manifestPath, cts.Token);

            using var serverClient = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = serverClient.GetStream();

            byte[] regFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(regFrame, out var regHeader));
            Assert.Equal(MessageTypes.RegisterExtension, regHeader.Type);

            string cmd = "languages.cargoBuild";
            byte[] cmdBuf = new byte[BinaryMessageSerializer.HeaderSize + 4 + cmd.Length * 2];
            int cmdLen = BinaryMessageSerializer.WriteExecuteExtensionCommand(cmdBuf, cmd);
            await stream.WriteAsync(cmdBuf.AsMemory(0, cmdLen), cts.Token);
            await stream.FlushAsync(cts.Token);

            // Expect "Cargo: Building..." then completion status
            byte[] status1 = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(status1, out var h1));
            Assert.Equal(MessageTypes.UpdateExtensionStatusBarItem, h1.Type);
            BinaryMessageSerializer.ParseUpdateExtensionStatusBarItem(status1, out string id1, out string text1, out _, out _);
            Assert.Equal("languages-status", id1);
            Assert.Equal("Cargo: Building...", text1);

            byte[] status2 = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(status2, out var h2));
            Assert.Equal(MessageTypes.UpdateExtensionStatusBarItem, h2.Type);
            BinaryMessageSerializer.ParseUpdateExtensionStatusBarItem(status2, out string id2, out string text2, out _, out _);
            Assert.Equal("languages-status", id2);
            Assert.StartsWith("Cargo: ", text2);

            cts.Cancel();
            serverClient.Close();
            await clientTask;
        }

        // -----------------------------------------------------------------
        // SpanCoder.Extensions.Prettier
        // -----------------------------------------------------------------

        [Fact]
        public void Prettier_FormatMockJs_IndentsBlocksAndClampsUnmatchedBraces()
        {
            string input = "function test() {\nconst x = 1;\nif (x > 0) {\nreturn x;\n}\n}\n}";
            string formatted = SpanCoder.Extensions.Prettier.Program.FormatMockJs(input);

            string expected = string.Join(Environment.NewLine, new[]
            {
                "function test() {",
                "    const x = 1;",
                "    if (x > 0) {",
                "        return x;",
                "    }",
                "}",
                "}"
            });
            Assert.Equal(expected, formatted);
        }

        [Fact]
        public void Prettier_FormatFallback_HandlesJsonJsCssInvalidJsonAndUnknown()
        {
            string formattedJson = SpanCoder.Extensions.Prettier.Program.FormatFallback("data.json", "{\"a\":1,\"b\":[2,3]}");
            Assert.Contains("  \"a\": 1,", formattedJson);

            string invalidJson = "{not valid json";
            Assert.Equal(invalidJson, SpanCoder.Extensions.Prettier.Program.FormatFallback("bad.json", invalidJson));

            string formattedCss = SpanCoder.Extensions.Prettier.Program.FormatFallback("styles.css", ".btn {\ncolor: red;\n}");
            Assert.Equal($".btn {{{Environment.NewLine}    color: red;{Environment.NewLine}}}", formattedCss);

            string plain = "hello   world";
            Assert.Equal(plain, SpanCoder.Extensions.Prettier.Program.FormatFallback("notes.txt", plain));
        }

        [Fact]
        public async Task Prettier_MainWithoutPort_ExitsCleanly()
        {
            await SpanCoder.Extensions.Prettier.Program.Main(Array.Empty<string>());
        }

        [Fact]
        public void Prettier_ManifestJson_IsValid()
        {
            string json = File.ReadAllText(FindPluginManifestPath("SpanCoder.Extensions.Prettier"));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            Assert.Equal("prettier-extension", root.GetProperty("id").GetString());
            Assert.Equal(3, root.GetProperty("formatters").GetArrayLength());
            Assert.Equal("prettier.format", root.GetProperty("commands")[0].GetProperty("id").GetString());
            Assert.Equal(1, root.GetProperty("settings").GetArrayLength());
        }

        [Fact]
        public async Task Prettier_TcpIpc_RegistersWithHost()
        {
            string manifestPath = FindPluginManifestPath("SpanCoder.Extensions.Prettier");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var clientTask = SpanCoder.Extensions.Prettier.Program.RunAsync(port, manifestPath, cts.Token);

            using var serverClient = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = serverClient.GetStream();

            byte[] regFrame = await ReadFrameAsync(stream, cts.Token);
            Assert.True(BinaryMessageSerializer.TryParseHeader(regFrame, out var regHeader));
            Assert.Equal(MessageTypes.RegisterExtension, regHeader.Type);
            var jsonBytes = BinaryMessageSerializer.ParseRegisterExtension(regFrame, out _);
            Assert.Contains("prettier-extension", System.Text.Encoding.UTF8.GetString(jsonBytes));

            cts.Cancel();
            serverClient.Close();
            await clientTask;
        }

        // -----------------------------------------------------------------
        // ExtensionManager & Extension Hardening Tests
        // -----------------------------------------------------------------

        [Fact]
        public void ExtensionManager_ResolveLaunchTarget_PrefersNativeApphostAndFallsBackToDotnet()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SpanCoder_ExtTarget_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string dllPath = Path.Combine(tempDir, "MySampleExtension.dll");
                File.WriteAllText(dllPath, "");

                // 1. No native executable yet -> falls back to dotnet <dll>
                var (exeFallback, argFallback) = ExtensionManager.ResolveLaunchTarget(dllPath);
                Assert.Equal("dotnet", exeFallback);
                Assert.Equal(dllPath, argFallback);

                // 2. Native apphost present -> launches directly without dotnet
                string nativeExePath = Path.Combine(
                    tempDir,
                    OperatingSystem.IsWindows() ? "MySampleExtension.exe" : "MySampleExtension");
                File.WriteAllText(nativeExePath, "");

                var (exeNative, argNative) = ExtensionManager.ResolveLaunchTarget(dllPath);
                Assert.Equal(nativeExePath, exeNative);
                Assert.Null(argNative);

                // 3. Explicit non-dll entry point -> launched directly
                var (exeDirect, argDirect) = ExtensionManager.ResolveLaunchTarget(nativeExePath);
                Assert.Equal(nativeExePath, exeDirect);
                Assert.Null(argDirect);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void Prettier_BuildProcessStartInfo_AvoidsCmdExeAndBatchWrappers()
        {
            const string dangerousPath = "src/dir&calc|echo^%PATH%/sample.js";
            ProcessStartInfo psi = SpanCoder.Extensions.Prettier.Program.BuildPrettierProcessStartInfo(dangerousPath);

            Assert.False(psi.UseShellExecute);
            string exe = Path.GetFileName(psi.FileName);
            Assert.NotEqual("cmd.exe", exe, StringComparer.OrdinalIgnoreCase);
            Assert.False(exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase), $"Must not invoke batch wrapper '{exe}' (BatBadBut risk).");
            Assert.False(exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase), $"Must not invoke batch wrapper '{exe}' (BatBadBut risk).");
            Assert.Contains("--stdin-filepath", psi.ArgumentList);
            Assert.Contains(dangerousPath, psi.ArgumentList);
        }

        [Fact]
        public async Task ExtensionIpc_RejectsInvalidAndOversizedFramesWithoutOom()
        {
            Assert.False(SpanCoder.Extensions.Prettier.Program.IsValidFrameLength(0));
            Assert.False(SpanCoder.Extensions.Prettier.Program.IsValidFrameLength(BinaryMessageSerializer.HeaderSize - 1));
            Assert.False(SpanCoder.Extensions.Prettier.Program.IsValidFrameLength(int.MaxValue));
            Assert.True(SpanCoder.Extensions.Prettier.Program.IsValidFrameLength(BinaryMessageSerializer.HeaderSize));

            Assert.False(SpanCoder.Extensions.Languages.Program.IsValidFrameLength(-1));
            Assert.False(SpanCoder.Extensions.Languages.Program.IsValidFrameLength(int.MaxValue));
            Assert.False(SpanCoder.Extensions.HtmlPreview.Program.IsValidFrameLength(4));
            Assert.False(SpanCoder.Extensions.HtmlPreview.Program.IsValidFrameLength(int.MaxValue));

            // Send an oversized frame header over TCP to HtmlPreview and confirm clean exit (no OOM)
            string manifestPath = FindPluginManifestPath("SpanCoder.Extensions.HtmlPreview");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var clientTask = SpanCoder.Extensions.HtmlPreview.Program.RunAsync(port, manifestPath, cts.Token);

            using var serverClient = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = serverClient.GetStream();

            _ = await ReadFrameAsync(stream, cts.Token);

            byte[] bogusHeader = new byte[BinaryMessageSerializer.HeaderSize];
            BinaryMessageSerializer.WriteHeader(bogusHeader, MessageTypes.ExecuteExtensionCommandWithContext, int.MaxValue, 1, 0);
            await stream.WriteAsync(bogusHeader, cts.Token);
            await stream.FlushAsync(cts.Token);

            var completed = await Task.WhenAny(clientTask, Task.Delay(TimeSpan.FromSeconds(5), cts.Token));
            Assert.Same(clientTask, completed);
            await clientTask;
        }

        [Fact]
        public async Task ExtensionManager_OverlappingFormatRequests_SerializesAndNeverMisattributesDelayedResponse()
        {
            string tempPluginsDir = Path.Combine(Path.GetTempPath(), "SpanCoder_ExtFmtOverlap_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempPluginsDir);
            try
            {
                using var manager = new ExtensionManager(tempPluginsDir);
                var registeredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                manager.ExtensionRegistered += (id, _) =>
                {
                    if (id == "prettier-extension") registeredTcs.TrySetResult(true);
                };

                manager.Start();

                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", manager.Port);
                using var stream = client.GetStream();

                string token = Guid.NewGuid().ToString("N");
                manager.AddPendingToken(token, "prettier-extension");
                byte[] jsonBytes = Encoding.UTF8.GetBytes("{\"id\":\"prettier-extension\",\"formatters\":[\".js\"]}");
                byte[] regBuf = new byte[BinaryMessageSerializer.HeaderSize + 16 + token.Length * 2 + jsonBytes.Length];
                int regLen = BinaryMessageSerializer.WriteRegisterExtension(regBuf, token, jsonBytes);
                await stream.WriteAsync(regBuf.AsMemory(0, regLen));
                await stream.FlushAsync();

                Assert.True(await registeredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                bool secondArrivedBeforeFirstReply = false;
                var mockExtTask = Task.Run(async () =>
                {
                    byte[] req1 = await ReadFrameAsync(stream, cts.Token);
                    BinaryMessageSerializer.ParseFormatDocumentRequest(req1, out int docId1, out _, out string content1);

                    // Delay replying to req1 while second caller is already queued; req2 must NOT be on the wire yet
                    await Task.Delay(80, cts.Token);
                    secondArrivedBeforeFirstReply = stream.DataAvailable;

                    string formatted1 = content1 + " // formatted";
                    byte[] respBuf1 = new byte[BinaryMessageSerializer.HeaderSize + 16 + formatted1.Length * 2];
                    int respLen1 = BinaryMessageSerializer.WriteFormatDocumentResponse(respBuf1, docId1, formatted1);
                    await stream.WriteAsync(respBuf1.AsMemory(0, respLen1), cts.Token);
                    await stream.FlushAsync(cts.Token);

                    byte[] req2 = await ReadFrameAsync(stream, cts.Token);
                    BinaryMessageSerializer.ParseFormatDocumentRequest(req2, out int docId2, out _, out string content2);

                    string formatted2 = content2 + " // formatted";
                    byte[] respBuf2 = new byte[BinaryMessageSerializer.HeaderSize + 16 + formatted2.Length * 2];
                    int respLen2 = BinaryMessageSerializer.WriteFormatDocumentResponse(respBuf2, docId2, formatted2);
                    await stream.WriteAsync(respBuf2.AsMemory(0, respLen2), cts.Token);
                    await stream.FlushAsync(cts.Token);
                }, cts.Token);

                Task<string?> firstTask = manager.FormatDocumentAsync("prettier-extension", 42, "a.js", "v1");
                await Task.Delay(25);
                Task<string?> secondTask = manager.FormatDocumentAsync("prettier-extension", 42, "a.js", "v2");

                string? firstResult = await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
                string? secondResult = await secondTask.WaitAsync(TimeSpan.FromSeconds(5));
                await mockExtTask;

                Assert.False(secondArrivedBeforeFirstReply, "Second overlapping format request must wait on per-key semaphore until first completes");
                Assert.Equal("v1 // formatted", firstResult);
                Assert.Equal("v2 // formatted", secondResult);
            }
            finally
            {
                if (Directory.Exists(tempPluginsDir))
                    Directory.Delete(tempPluginsDir, recursive: true);
            }
        }

        [Fact]
        public async Task ExtensionManager_Dispose_CancelsPendingFormatRequestsImmediately()
        {
            string tempPluginsDir = Path.Combine(Path.GetTempPath(), "SpanCoder_ExtDispose_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempPluginsDir);
            try
            {
                var manager = new ExtensionManager(tempPluginsDir);
                var registeredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                manager.ExtensionRegistered += (id, _) =>
                {
                    if (id == "prettier-extension") registeredTcs.TrySetResult(true);
                };

                manager.Start();

                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", manager.Port);
                using var stream = client.GetStream();

                string token = Guid.NewGuid().ToString("N");
                manager.AddPendingToken(token, "prettier-extension");
                byte[] jsonBytes = Encoding.UTF8.GetBytes("{\"id\":\"prettier-extension\",\"formatters\":[\".js\"]}");
                byte[] regBuf = new byte[BinaryMessageSerializer.HeaderSize + 16 + token.Length * 2 + jsonBytes.Length];
                int regLen = BinaryMessageSerializer.WriteRegisterExtension(regBuf, token, jsonBytes);
                await stream.WriteAsync(regBuf.AsMemory(0, regLen));
                await stream.FlushAsync();

                Assert.True(await registeredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

                var sw = Stopwatch.StartNew();
                Task<string?> pendingFormat = manager.FormatDocumentAsync("prettier-extension", 7, "a.js", "code1");
                await Task.Delay(25);
                Task<string?> queuedFormat = manager.FormatDocumentAsync("prettier-extension", 7, "a.js", "code2");
                await Task.Delay(25);
                manager.Dispose();
                manager.Dispose(); // Verify idempotent dispose

                string? result1 = await pendingFormat.WaitAsync(TimeSpan.FromSeconds(2));
                string? result2 = await queuedFormat.WaitAsync(TimeSpan.FromSeconds(2));
                sw.Stop();

                Assert.Null(result1);
                Assert.Null(result2);
                Assert.True(sw.ElapsedMilliseconds < 1500, $"Dispose should cancel pending and queued format calls immediately, took {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                if (Directory.Exists(tempPluginsDir))
                    Directory.Delete(tempPluginsDir, recursive: true);
            }
        }
    }
}
