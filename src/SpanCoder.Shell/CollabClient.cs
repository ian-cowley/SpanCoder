using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public class CollabClient : IDisposable
    {
        public const int MaxWebSocketMessageBytes = 4 * 1024 * 1024;

        private WebSocket? _webSocket;
        private CancellationTokenSource? _cts;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly object _crdtLock = new();
        private CrdtDocument? _crdtDoc;
        private readonly string _username;
        private readonly string _clientId;
        private volatile bool _isConnected;
        private int _activeTasks;
        private int _disposed;
        private int _sendLockDisposed;

        public CrdtDocument? CrdtDocument => _crdtDoc;
        public string ClientId => _clientId;
        public string Username => _username;
        public bool IsConnected => _isConnected;

        // Events
        public event Action<string>? SyncReceived;
        public event Action<int, char>? RemoteInsertReceived; // visibleOffset, value
        public event Action<int>? RemoteDeleteReceived; // visibleOffset
        public event Action<CollabCursorMessage>? RemoteCursorMoved;

        public CollabClient(string username)
        {
            _username = username;
            _clientId = "client_" + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        public async Task ConnectAsync(string ipAddress, int port, string? authToken = null)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(CollabClient));
            }

            Disconnect();

            var ws = new ClientWebSocket();
            if (ipAddress.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                ipAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                ipAddress.Equals("::1", StringComparison.OrdinalIgnoreCase))
            {
                ws.Options.Proxy = null;
            }
            if (!string.IsNullOrWhiteSpace(authToken))
            {
                ws.Options.SetRequestHeader("Authorization", $"Bearer {authToken}");
            }

            var connectCts = new CancellationTokenSource();
            var uri = new Uri($"ws://{ipAddress}:{port}/collab/");
            SpanCoderDiagnostics.LogInformation($"[CollabClient] Connecting to {uri}...");
            try
            {
                await ws.ConnectAsync(uri, connectCts.Token);
            }
            catch
            {
                connectCts.Dispose();
                ws.Dispose();
                throw;
            }

            AttachConnectedWebSocket(ws, connectCts);
            SpanCoderDiagnostics.LogInformation("[CollabClient] Connected successfully.");
        }

        internal void AttachConnectedWebSocket(WebSocket ws, CancellationTokenSource? existingCts = null)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                existingCts?.Dispose();
                throw new ObjectDisposedException(nameof(CollabClient));
            }

            Disconnect();

            lock (_crdtLock)
            {
                _crdtDoc = new CrdtDocument(_clientId);
            }

            var cts = existingCts ?? new CancellationTokenSource();
            var previousCts = Interlocked.Exchange(ref _cts, cts);
            if (previousCts != null)
            {
                try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
                previousCts.Dispose();
            }

            _webSocket = ws;
            _isConnected = true;

            // Start listening for incoming server messages
            Interlocked.Increment(ref _activeTasks);
            _ = Task.Run(() => RunReadLoopAsync(ws, cts, trackTask: true, disposeCtsOnExit: true));
        }

        public void Disconnect()
        {
            _isConnected = false;
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
                if (Volatile.Read(ref _activeTasks) == 0)
                {
                    cts.Dispose();
                }
            }

            var ws = Interlocked.Exchange(ref _webSocket, null);
            if (ws != null)
            {
                Interlocked.Increment(ref _activeTasks);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        bool lockAcquired = false;
                        try
                        {
                            if (Volatile.Read(ref _sendLockDisposed) == 0)
                            {
                                await _sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                                lockAcquired = true;
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                        }

                        try
                        {
                            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                            {
                                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Disconnecting", closeCts.Token).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            if (lockAcquired)
                            {
                                try { _sendLock.Release(); }
                                catch (ObjectDisposedException) { }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is WebSocketException or System.IO.IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        SpanCoderDiagnostics.LogDebug($"[CollabClient] Close during disconnect: {ex.Message}");
                    }
                    finally
                    {
                        ws.Dispose();
                        OnBackgroundTaskCompleted();
                    }
                });
            }
        }

        public async Task SendInsertAsync(int visibleOffset, char val)
        {
            if (!_isConnected || _webSocket == null) return;

            CrdtNodeState node;
            lock (_crdtLock)
            {
                if (_crdtDoc == null) return;
                node = _crdtDoc.LocalInsert(visibleOffset, val);
            }

            var insertMsg = new CollabInsertMessage
            {
                Position = node.Position,
                Value = node.Value,
                ClientId = node.ClientId,
                Clock = node.Clock
            };

            var payload = new CollabPayload
            {
                Type = CollabMessageTypes.Insert,
                Data = JsonSerializer.Serialize(insertMsg, CollabJsonContext.Default.CollabInsertMessage)
            };

            await SendPayloadAsync(payload);
        }

        public async Task SendDeleteAsync(int visibleOffset)
        {
            if (!_isConnected || _webSocket == null) return;

            CrdtNodeState? node;
            lock (_crdtLock)
            {
                if (_crdtDoc == null) return;
                node = _crdtDoc.LocalDelete(visibleOffset);
            }
            if (node == null) return;

            var deleteMsg = new CollabDeleteMessage
            {
                Position = node.Position,
                ClientId = node.ClientId,
                Clock = node.Clock
            };

            var payload = new CollabPayload
            {
                Type = CollabMessageTypes.Delete,
                Data = JsonSerializer.Serialize(deleteMsg, CollabJsonContext.Default.CollabDeleteMessage)
            };

            await SendPayloadAsync(payload);
        }

        public async Task SendCursorAsync(int line, int character, int selStart, int selEnd)
        {
            if (!_isConnected || _webSocket == null) return;

            var cursorMsg = new CollabCursorMessage
            {
                ClientId = _clientId,
                Username = _username,
                Line = line,
                Character = character,
                SelectionStartOffset = selStart,
                SelectionEndOffset = selEnd,
                ColorHex = GetUserColorHex(_clientId)
            };

            var payload = new CollabPayload
            {
                Type = CollabMessageTypes.Cursor,
                Data = JsonSerializer.Serialize(cursorMsg, CollabJsonContext.Default.CollabCursorMessage)
            };

            await SendPayloadAsync(payload);
        }

        private async Task SendPayloadAsync(CollabPayload payload)
        {
            var ws = _webSocket;
            var cts = _cts;
            if (!_isConnected || ws == null || cts == null || Volatile.Read(ref _disposed) != 0) return;

            CancellationToken token;
            try
            {
                token = cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            Interlocked.Increment(ref _activeTasks);
            try
            {
                bool lockAcquired = false;
                try
                {
                    await _sendLock.WaitAsync(token).ConfigureAwait(false);
                    lockAcquired = true;

                    if (!_isConnected || !ReferenceEquals(ws, _webSocket) || ws.State != WebSocketState.Open || token.IsCancellationRequested)
                    {
                        return;
                    }

                    string json = JsonSerializer.Serialize(payload, CollabJsonContext.Default.CollabPayload);
                    byte[] bytes = Encoding.UTF8.GetBytes(json);
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[CollabClient] Send canceled/disposed: {ex.Message}");
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[CollabClient] Error sending message: {ex.Message}");
                }
                finally
                {
                    if (lockAcquired)
                    {
                        try { _sendLock.Release(); }
                        catch (ObjectDisposedException) { }
                    }
                }
            }
            finally
            {
                OnBackgroundTaskCompleted();
            }
        }

        private Task ReadLoop()
        {
            var ws = _webSocket;
            if (ws == null)
            {
                return Task.CompletedTask;
            }

            var existingCts = _cts;
            var cts = existingCts ?? new CancellationTokenSource();
            return RunReadLoopAsync(ws, cts, trackTask: false, disposeCtsOnExit: existingCts == null);
        }

        private async Task RunReadLoopAsync(WebSocket ws, CancellationTokenSource cts, bool trackTask, bool disposeCtsOnExit)
        {
            byte[] buffer = new byte[65536];
            using var ms = new System.IO.MemoryStream();

            try
            {
                CancellationToken token;
                try
                {
                    token = cts.Token;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                while (_isConnected && ReferenceEquals(ws, _webSocket) && ws.State == WebSocketState.Open && !token.IsCancellationRequested)
                {
                    try
                    {
                        var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            break;
                        }

                        if (result.MessageType == WebSocketMessageType.Text || result.MessageType == WebSocketMessageType.Binary)
                        {
                            if (result.Count < 0 || result.Count > buffer.Length)
                            {
                                break;
                            }

                            if (ms.Length + result.Count > MaxWebSocketMessageBytes)
                            {
                                SpanCoderDiagnostics.LogWarning($"[CollabClient] Incoming message exceeded max size ({MaxWebSocketMessageBytes} bytes). Closing connection.");
                                ms.SetLength(0);
                                _isConnected = false;
                                try
                                {
                                    bool lockAcquired = false;
                                    try
                                    {
                                        await _sendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                                        lockAcquired = true;
                                        if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                                        {
                                            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                                            await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", closeCts.Token).ConfigureAwait(false);
                                        }
                                    }
                                    finally
                                    {
                                        if (lockAcquired)
                                        {
                                            try { _sendLock.Release(); }
                                            catch (ObjectDisposedException) { }
                                        }
                                    }
                                }
                                catch (Exception ex) when (ex is WebSocketException or System.IO.IOException or ObjectDisposedException or OperationCanceledException)
                                {
                                    SpanCoderDiagnostics.LogDebug($"[CollabClient] Oversized message close completed/timed out: {ex.Message}");
                                }
                                break;
                            }

                            ms.Write(buffer, 0, result.Count);

                            if (result.EndOfMessage)
                            {
                                ms.Position = 0;
                                CollabPayload? payload = null;

                                if (ms.TryGetBuffer(out var segment))
                                {
                                    payload = JsonSerializer.Deserialize(segment.AsSpan(), CollabJsonContext.Default.CollabPayload);
                                }
                                else
                                {
                                    payload = JsonSerializer.Deserialize(ms.ToArray(), CollabJsonContext.Default.CollabPayload);
                                }

                                if (payload != null)
                                {
                                    ProcessServerPayload(payload);
                                }

                                ms.SetLength(0); // Clear for next message
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (_isConnected)
                        {
                            SpanCoderDiagnostics.LogError($"[CollabClient] Read loop exception: {ex.Message}");
                        }
                        break;
                    }
                }
            }
            finally
            {
                _isConnected = false;
                if (disposeCtsOnExit)
                {
                    cts.Dispose();
                }
                if (trackTask)
                {
                    OnBackgroundTaskCompleted();
                }
            }
        }

        private void ProcessServerPayload(CollabPayload payload)
        {
            if (_crdtDoc == null) return;

            switch (payload.Type)
            {
                case CollabMessageTypes.Sync:
                    {
                        var syncState = JsonSerializer.Deserialize(payload.Data, CollabJsonContext.Default.CollabSyncState);
                        if (syncState != null)
                        {
                            string text;
                            lock (_crdtLock)
                            {
                                if (_crdtDoc == null) return;
                                _crdtDoc.InitializeFromState(syncState.Nodes);
                                text = _crdtDoc.GetText();
                            }
                            SyncReceived?.Invoke(text);
                        }
                        break;
                    }
                case CollabMessageTypes.Insert:
                    {
                        var msg = JsonSerializer.Deserialize(payload.Data, CollabJsonContext.Default.CollabInsertMessage);
                        if (msg != null)
                        {
                            int visibleOffset = -1;
                            lock (_crdtLock)
                            {
                                if (_crdtDoc == null) return;
                                if (_crdtDoc.ApplyRemoteInsert(msg))
                                {
                                    visibleOffset = _crdtDoc.GetVisibleOffsetOf(msg.Position, msg.ClientId);
                                }
                            }
                            if (visibleOffset >= 0)
                            {
                                RemoteInsertReceived?.Invoke(visibleOffset, msg.Value);
                            }
                        }
                        break;
                    }
                case CollabMessageTypes.Delete:
                    {
                        var msg = JsonSerializer.Deserialize(payload.Data, CollabJsonContext.Default.CollabDeleteMessage);
                        if (msg != null)
                        {
                            int visibleOffset = -1;
                            lock (_crdtLock)
                            {
                                if (_crdtDoc == null) return;
                                visibleOffset = _crdtDoc.GetVisibleOffsetOf(msg.Position, msg.ClientId);
                                if (!_crdtDoc.ApplyRemoteDelete(msg))
                                {
                                    visibleOffset = -1;
                                }
                            }
                            if (visibleOffset >= 0)
                            {
                                RemoteDeleteReceived?.Invoke(visibleOffset);
                            }
                        }
                        break;
                    }
                case CollabMessageTypes.Cursor:
                    {
                        var msg = JsonSerializer.Deserialize(payload.Data, CollabJsonContext.Default.CollabCursorMessage);
                        if (msg != null)
                        {
                            RemoteCursorMoved?.Invoke(msg);
                        }
                        break;
                    }
            }
        }

        public static string GetUserColorHex(string clientId)
        {
            // Compute a stable color based on clientId hash
            int hash = clientId.GetHashCode();
            // Generate beautiful pastel colors
            int r = (hash & 0xFF0000) >> 16;
            int g = (hash & 0x00FF00) >> 8;
            int b = (hash & 0x0000FF);
            // Mix with white to pastel-ize
            r = (r + 255) / 2;
            g = (g + 255) / 2;
            b = (b + 255) / 2;
            return $"#{r:X2}{g:X2}{b:X2}";
        }

        private void OnBackgroundTaskCompleted()
        {
            if (Interlocked.Decrement(ref _activeTasks) == 0)
            {
                TryDisposeSendLock();
            }
        }

        private void TryDisposeSendLock()
        {
            if (Volatile.Read(ref _disposed) != 0 &&
                Volatile.Read(ref _activeTasks) == 0 &&
                Interlocked.Exchange(ref _sendLockDisposed, 1) == 0)
            {
                _sendLock.Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Disconnect();
            TryDisposeSendLock();
        }
    }
}
