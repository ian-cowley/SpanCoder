using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SpanCoder.Contracts;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class CollabAndDialogsHardeningTests
    {
        private sealed class DuplexPipeStream : Stream
        {
            private readonly Stream _readStream;
            private readonly Stream _writeStream;
            private readonly Action _onDispose;

            public DuplexPipeStream(Stream readStream, Stream writeStream, Action onDispose)
            {
                _readStream = readStream;
                _writeStream = writeStream;
                _onDispose = onDispose;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => _writeStream.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _writeStream.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => _readStream.Read(buffer, offset, count);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => _readStream.ReadAsync(buffer, offset, count, cancellationToken);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => _readStream.ReadAsync(buffer, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => _writeStream.Write(buffer, offset, count);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => _writeStream.WriteAsync(buffer, offset, count, cancellationToken);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
                => _writeStream.WriteAsync(buffer, cancellationToken);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _onDispose();
                    _readStream.Dispose();
                    _writeStream.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private static (WebSocket ClientWs, WebSocket ServerWs) CreateWebSocketPair()
        {
            var c2s = new Pipe();
            var s2c = new Pipe();

            var clientStream = new DuplexPipeStream(
                s2c.Reader.AsStream(),
                c2s.Writer.AsStream(),
                () =>
                {
                    c2s.Writer.Complete();
                    s2c.Reader.Complete();
                });

            var serverStream = new DuplexPipeStream(
                c2s.Reader.AsStream(),
                s2c.Writer.AsStream(),
                () =>
                {
                    s2c.Writer.Complete();
                    c2s.Reader.Complete();
                });

            WebSocket clientWs = WebSocket.CreateFromStream(clientStream, isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
            WebSocket serverWs = WebSocket.CreateFromStream(serverStream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
            return (clientWs, serverWs);
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000, string? failMessage = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!predicate())
            {
                if (sw.ElapsedMilliseconds >= timeoutMs)
                {
                    Assert.Fail(failMessage ?? $"Condition not met within {timeoutMs}ms.");
                }
                await Task.Delay(20);
            }
        }

        private static async Task<string> ReceiveSingleTextMessageAsync(WebSocket ws, CancellationToken ct)
        {
            byte[] buffer = new byte[65536];
            using var ms = new MemoryStream();
            while (true)
            {
                WebSocketReceiveResult res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    return string.Empty;
                }
                ms.Write(buffer, 0, res.Count);
                if (res.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }

        [Fact]
        public async Task CollabServer_RejectsForgedCrdtDelete_FromUnboundAndBoundSpoofingClients()
        {
            using var server = new CollabServer(0);
            using var victim = new CollabClient("victim");

            var (victimClientWs, victimServerWs) = CreateWebSocketPair();
            var (attackerClientWs, attackerServerWs) = CreateWebSocketPair();

            int victimSynced = 0;
            bool victimSawRemoteDelete = false;
            victim.SyncReceived += _ => Interlocked.Exchange(ref victimSynced, 1);
            victim.RemoteDeleteReceived += _ => victimSawRemoteDelete = true;

            Task victimSession = server.RunWebSocketSessionAsync(victimServerWs, "victim_conn");
            victim.AttachConnectedWebSocket(victimClientWs);

            try
            {
                await WaitUntilAsync(() => Volatile.Read(ref victimSynced) == 1, failMessage: "Victim failed to receive initial sync.");

                await victim.SendInsertAsync(0, 'A');
                await WaitUntilAsync(() => server.Document.GetText() == "A", failMessage: "Server did not receive victim insert.");

                Task attackerSession = server.RunWebSocketSessionAsync(attackerServerWs, "attacker_conn");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                string syncJson = await ReceiveSingleTextMessageAsync(attackerClientWs, cts.Token);
                CollabPayload? syncPayload = JsonSerializer.Deserialize(syncJson, CollabJsonContext.Default.CollabPayload);
                Assert.NotNull(syncPayload);
                CollabSyncState? syncState = JsonSerializer.Deserialize(syncPayload!.Data, CollabJsonContext.Default.CollabSyncState);
                Assert.NotNull(syncState);

                CrdtNodeState victimNode = syncState!.Nodes.First(n => !n.IsDeleted && n.Value == 'A');

                // 1) Unbound attacker tries to forge Delete using victim's ClientId
                var forgedDelete = new CollabDeleteMessage
                {
                    Position = victimNode.Position,
                    ClientId = victimNode.ClientId,
                    Clock = victimNode.Clock
                };
                var forgedPayload = new CollabPayload
                {
                    Type = CollabMessageTypes.Delete,
                    Data = JsonSerializer.Serialize(forgedDelete, CollabJsonContext.Default.CollabDeleteMessage)
                };
                byte[] forgedBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(forgedPayload, CollabJsonContext.Default.CollabPayload));
                await attackerClientWs.SendAsync(new ArraySegment<byte>(forgedBytes), WebSocketMessageType.Text, true, cts.Token);

                // 2) Bind attacker with its own ClientId via Insert, then attempt forged Delete under victim's ClientId
                var attackerInsert = new CollabInsertMessage
                {
                    Position = new[] { CrdtDocument.Base / 2 + 1 },
                    Value = 'Z',
                    ClientId = "attacker_real_id",
                    Clock = 1
                };
                var insertPayload = new CollabPayload
                {
                    Type = CollabMessageTypes.Insert,
                    Data = JsonSerializer.Serialize(attackerInsert, CollabJsonContext.Default.CollabInsertMessage)
                };
                byte[] insertBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(insertPayload, CollabJsonContext.Default.CollabPayload));
                await attackerClientWs.SendAsync(new ArraySegment<byte>(insertBytes), WebSocketMessageType.Text, true, cts.Token);
                await WaitUntilAsync(() => server.Document.GetText().Contains('Z'), failMessage: "Legitimate attacker insert should apply.");

                await attackerClientWs.SendAsync(new ArraySegment<byte>(forgedBytes), WebSocketMessageType.Text, true, cts.Token);
                await Task.Delay(150);

                Assert.Contains("A", server.Document.GetText());
                Assert.False(victimSawRemoteDelete, "Forged delete must not be broadcast to other clients.");

                // 3) Legitimate owner delete succeeds
                await victim.SendDeleteAsync(0);
                await WaitUntilAsync(() => !server.Document.GetText().Contains('A'), failMessage: "Legitimate owner delete should remove 'A'.");

                attackerClientWs.Dispose();
                await Task.WhenAny(attackerSession, Task.Delay(1000));
            }
            finally
            {
                victim.Disconnect();
                server.Stop();
                await Task.WhenAny(victimSession, Task.Delay(1000));
                attackerClientWs.Dispose();
                victimClientWs.Dispose();
                attackerServerWs.Dispose();
                victimServerWs.Dispose();
            }
        }

        [Fact]
        public async Task CollabServerAndClient_ConcurrentBroadcastsAndSends_SucceedWithoutSendAsyncCollision()
        {
            using var server = new CollabServer(0);
            using var c1 = new CollabClient("alice");
            using var c2 = new CollabClient("bob");
            using var c3 = new CollabClient("carol");

            var (c1ClientWs, c1ServerWs) = CreateWebSocketPair();
            var (c2ClientWs, c2ServerWs) = CreateWebSocketPair();
            var (c3ClientWs, c3ServerWs) = CreateWebSocketPair();

            int c1Synced = 0;
            int c2Synced = 0;
            int c3Synced = 0;
            c1.SyncReceived += _ => Interlocked.Exchange(ref c1Synced, 1);
            c2.SyncReceived += _ => Interlocked.Exchange(ref c2Synced, 1);
            c3.SyncReceived += _ => Interlocked.Exchange(ref c3Synced, 1);

            Task s1 = server.RunWebSocketSessionAsync(c1ServerWs, "c1");
            Task s2 = server.RunWebSocketSessionAsync(c2ServerWs, "c2");
            Task s3 = server.RunWebSocketSessionAsync(c3ServerWs, "c3");

            try
            {
                c1.AttachConnectedWebSocket(c1ClientWs);
                c2.AttachConnectedWebSocket(c2ClientWs);
                c3.AttachConnectedWebSocket(c3ClientWs);

                await WaitUntilAsync(
                    () => Volatile.Read(ref c1Synced) == 1 && Volatile.Read(ref c2Synced) == 1 && Volatile.Read(ref c3Synced) == 1,
                    failMessage: "All 3 collab clients should receive initial sync.");

                // Blast parallel inserts and cursor moves simultaneously across clients to stress WebSocket.SendAsync locks
                var sendTasks = new List<Task>();
                for (int i = 0; i < 20; i++)
                {
                    int idx = i;
                    sendTasks.Add(Task.Run(() => c1.SendInsertAsync(0, (char)('a' + (idx % 26)))));
                    sendTasks.Add(Task.Run(() => c2.SendInsertAsync(0, (char)('A' + (idx % 26)))));
                    sendTasks.Add(Task.Run(() => c1.SendCursorAsync(1, idx, 0, 0)));
                    sendTasks.Add(Task.Run(() => c2.SendCursorAsync(2, idx, 0, 0)));
                    sendTasks.Add(Task.Run(() => c3.SendCursorAsync(3, idx, 0, 0)));
                }

                await Task.WhenAll(sendTasks);
                await WaitUntilAsync(() => server.Document.GetText().Length == 40, failMessage: "All 40 concurrent inserts should reach server.");

                Assert.True(c1.IsConnected);
                Assert.True(c2.IsConnected);
                Assert.True(c3.IsConnected);
                Assert.Equal(40, server.Document.GetText().Length);
            }
            finally
            {
                c1.Disconnect();
                c2.Disconnect();
                c3.Disconnect();
                server.Stop();
                await Task.WhenAny(Task.WhenAll(s1, s2, s3), Task.Delay(1000));
                c1ClientWs.Dispose();
                c2ClientWs.Dispose();
                c3ClientWs.Dispose();
                c1ServerWs.Dispose();
                c2ServerWs.Dispose();
                c3ServerWs.Dispose();
            }
        }

        [Fact]
        public async Task CollabClient_OversizedIncomingFrame_Over4MiB_RejectedSafelyWithoutOom()
        {
            using var client = new CollabClient("reader");
            var (clientWs, serverWs) = CreateWebSocketPair();
            WebSocketCloseStatus? observedCloseStatus = null;

            Task serverTask = Task.Run(async () =>
            {
                byte[] chunk = new byte[65536];
                Array.Fill(chunk, (byte)'x');
                int totalTarget = CollabClient.MaxWebSocketMessageBytes + 8192;
                int sent = 0;
                try
                {
                    while (sent < totalTarget && serverWs.State == WebSocketState.Open)
                    {
                        int toSend = Math.Min(chunk.Length, totalTarget - sent);
                        bool end = sent + toSend >= totalTarget;
                        await serverWs.SendAsync(new ArraySegment<byte>(chunk, 0, toSend), WebSocketMessageType.Text, end, CancellationToken.None);
                        sent += toSend;
                    }

                    byte[] closeDrain = new byte[256];
                    using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    WebSocketReceiveResult rx = await serverWs.ReceiveAsync(new ArraySegment<byte>(closeDrain), drainCts.Token);
                    if (rx.MessageType == WebSocketMessageType.Close)
                    {
                        observedCloseStatus = rx.CloseStatus;
                    }
                }
                catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
                {
                    // Expected when client closes after rejecting >4MiB frame
                }
            });

            try
            {
                client.AttachConnectedWebSocket(clientWs);
                await WaitUntilAsync(() => !client.IsConnected, timeoutMs: 5000, failMessage: "CollabClient should close after rejecting >4MiB frame.");
                await Task.WhenAny(serverTask, Task.Delay(2000));

                Assert.False(client.IsConnected);
                if (observedCloseStatus.HasValue)
                {
                    Assert.Equal(WebSocketCloseStatus.MessageTooBig, observedCloseStatus.Value);
                }
            }
            finally
            {
                serverWs.Dispose();
                clientWs.Dispose();
            }
        }

        [Fact]
        public async Task CollabClient_DisposeAndReconnect_CleansResourcesWithoutException()
        {
            using var server = new CollabServer(0);
            using var client = new CollabClient("reconnecter");

            var (cWs1, sWs1) = CreateWebSocketPair();
            var (cWs2, sWs2) = CreateWebSocketPair();

            Task s1 = server.RunWebSocketSessionAsync(sWs1, "conn1");
            Task? s2 = null;

            try
            {
                client.AttachConnectedWebSocket(cWs1);
                Assert.True(client.IsConnected);

                client.Disconnect();
                Assert.False(client.IsConnected);
                await Task.WhenAny(s1, Task.Delay(1000));

                s2 = server.RunWebSocketSessionAsync(sWs2, "conn2");
                client.AttachConnectedWebSocket(cWs2);
                Assert.True(client.IsConnected);

                await client.SendInsertAsync(0, 'K');
                await WaitUntilAsync(() => server.Document.GetText() == "K", failMessage: "Reconnected client insert should reach server.");
            }
            finally
            {
                client.Disconnect();
                server.Stop();
                if (s2 != null)
                {
                    await Task.WhenAny(s2, Task.Delay(1000));
                }
                cWs1.Dispose();
                sWs1.Dispose();
                cWs2.Dispose();
                sWs2.Dispose();
            }
        }

        [AvaloniaFact]
        public async Task NuGetManagerWindow_ConcurrentRefreshAndUiSnapshot_NoCollectionModified()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"spancoder_nuget_hardening_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string csprojPath = Path.Combine(tempDir, "SampleProject.csproj");
            File.WriteAllText(csprojPath,
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
                "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n" +
                "  <ItemGroup>\n" +
                "    <PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />\n" +
                "    <PackageReference Include=\"Serilog\" Version=\"4.0.0\" />\n" +
                "  </ItemGroup>\n" +
                "</Project>");

            const string sampleDotnetList =
                "Project 'SampleProject' has the following package references\n" +
                "   [net10.0]:\n" +
                "   Top-level Package      Requested   Resolved\n" +
                "   > Newtonsoft.Json      13.0.3      13.0.3\n" +
                "   > Serilog              4.0.0       4.0.0\n\n" +
                "   Transitive Package     Resolved\n" +
                "   > System.Memory        4.5.5\n";

            var owner = new Window { Width = 400, Height = 300 };
            NuGetManagerWindow? nuget = null;
            try
            {
                owner.Show();
                nuget = new NuGetManagerWindow(csprojPath, owner);
                nuget.Show();
                nuget.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Button installedTab = nuget.GetVisualDescendants()
                    .OfType<Button>()
                    .First(b => string.Equals(b.Content as string, "Installed", StringComparison.Ordinal));
                installedTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Task writer1 = Task.Run(() =>
                {
                    for (int i = 0; i < 150 && !cts.IsCancellationRequested; i++)
                    {
                        nuget.LoadInstalledPackagesFromCsproj();
                    }
                }, cts.Token);

                Task writer2 = Task.Run(() =>
                {
                    for (int i = 0; i < 150 && !cts.IsCancellationRequested; i++)
                    {
                        nuget.ParseDotnetListOutput(sampleDotnetList);
                    }
                }, cts.Token);

                Task reader = Task.Run(() =>
                {
                    for (int i = 0; i < 200 && !cts.IsCancellationRequested; i++)
                    {
                        var (top, trans, updates) = nuget.GetPackageSnapshots();
                        Assert.NotNull(top);
                        Assert.NotNull(trans);
                        Assert.NotNull(updates);
                        _ = top.Count + trans.Count + updates.Count;
                    }
                }, cts.Token);

                for (int i = 0; i < 30; i++)
                {
                    nuget.UpdatePackageListUI();
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(5);
                }

                await Task.WhenAll(writer1, writer2, reader);
                var finalSnap = nuget.GetPackageSnapshots();
                Assert.True(finalSnap.TopLevel.Count >= 2);
            }
            finally
            {
                nuget?.Close();
                owner.Close();
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }
    }
}
