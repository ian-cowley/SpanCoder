using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public class CollabServer : IDisposable
    {
        public const int MaxConcurrentClients = 64;
        private const int MaxHandshakeBytes = 8192;
        public const int MaxWebSocketMessageBytes = 4 * 1024 * 1024;
        private const int MaxCrdtPositionLength = 64;
        private const int MaxCrdtClientIdLength = 64;

        private sealed class ClientConnection
        {
            public WebSocket Socket { get; }
            public SemaphoreSlim SendLock { get; } = new(1, 1);
            private int _refCount = 1; // Initial owner: RunWebSocketSessionAsync

            public ClientConnection(WebSocket socket)
            {
                Socket = socket;
            }

            public bool TryAddRef()
            {
                while (true)
                {
                    int current = Volatile.Read(ref _refCount);
                    if (current <= 0)
                    {
                        return false;
                    }
                    if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    {
                        return true;
                    }
                }
            }

            public void ReleaseRef()
            {
                if (Interlocked.Decrement(ref _refCount) == 0)
                {
                    SendLock.Dispose();
                }
            }

            public async Task SendTextAsync(ArraySegment<byte> segment, CancellationToken cancellationToken)
            {
                if (!TryAddRef())
                {
                    return;
                }
                try
                {
                    await SendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (Socket.State == WebSocketState.Open)
                        {
                            await Socket.SendAsync(segment, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        SendLock.Release();
                    }
                }
                finally
                {
                    ReleaseRef();
                }
            }

            public async Task CloseDuringStopAsync()
            {
                if (!TryAddRef())
                {
                    return;
                }
                try
                {
                    await SendLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        if (Socket.State == WebSocketState.Open || Socket.State == WebSocketState.CloseReceived)
                        {
                            using var stopCloseCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                            await Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Server stopping", stopCloseCts.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        SendLock.Release();
                    }
                }
                catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                    SpanCoderDiagnostics.LogDebug($"[CollabServer] Client close during shutdown: {ex.Message}");
                }
                finally
                {
                    Socket.Dispose();
                    ReleaseRef();
                }
            }
        }

        private readonly TcpListener _listener;
        private readonly ConcurrentDictionary<string, ClientConnection> _clients = new();
        private readonly ConcurrentDictionary<string, string> _claimedCrdtClientIds = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _clientGate = new(MaxConcurrentClients, MaxConcurrentClients);
        private readonly CancellationTokenSource _cts = new();
        private readonly CancellationToken _stopToken;
        private readonly CrdtDocument _crdtDoc;
        private readonly int _port;
        private readonly byte[] _authTokenHash;
        private int _activeHandlers;
        private int _disposed;
        private int _primitivesDisposed;
        private bool _isRunning;

        public CrdtDocument Document => _crdtDoc;
        public string AuthToken { get; }

        public CollabServer(int port, string? authToken = null, IPAddress? bindAddress = null)
        {
            _port = port;
            AuthToken = string.IsNullOrWhiteSpace(authToken)
                ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
                : authToken;
            _authTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(AuthToken));
            _listener = new TcpListener(bindAddress ?? IPAddress.Loopback, port);
            _crdtDoc = new CrdtDocument("host_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            _stopToken = _cts.Token;
        }

        public void Start()
        {
            _isRunning = true;
            _listener.Start();
            Interlocked.Increment(ref _activeHandlers);
            _ = Task.Run(AcceptLoop);
            SpanCoderDiagnostics.LogInformation($"[CollabServer] Started listening on port {_port}...");
        }

        public void Stop()
        {
            _isRunning = false;
            try
            {
                if (Volatile.Read(ref _primitivesDisposed) == 0)
                {
                    _cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
            _listener.Stop();
            var snapshot = new List<ClientConnection>(_clients.Values);
            _clients.Clear();

            if (snapshot.Count > 0)
            {
                Interlocked.Increment(ref _activeHandlers);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        foreach (var conn in snapshot)
                        {
                            await conn.CloseDuringStopAsync().ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        OnBackgroundHandlerCompleted();
                    }
                });
            }

            SpanCoderDiagnostics.LogInformation("[CollabServer] Stopped.");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Stop();
            TryDisposePrimitives();
        }

        private void OnBackgroundHandlerCompleted()
        {
            if (Interlocked.Decrement(ref _activeHandlers) == 0)
            {
                TryDisposePrimitives();
            }
        }

        private void TryDisposePrimitives()
        {
            if (Volatile.Read(ref _disposed) != 0 &&
                Volatile.Read(ref _activeHandlers) == 0 &&
                Interlocked.Exchange(ref _primitivesDisposed, 1) == 0)
            {
                _cts.Dispose();
                _clientGate.Dispose();
            }
        }

        private async Task AcceptLoop()
        {
            try
            {
                while (_isRunning && !_stopToken.IsCancellationRequested)
                {
                    try
                    {
                        var client = await _listener.AcceptTcpClientAsync(_stopToken);
                        if (!_clientGate.Wait(0))
                        {
                            SpanCoderDiagnostics.LogWarning($"[CollabServer] Max concurrent clients ({MaxConcurrentClients}) reached; rejecting connection.");
                            client.Close();
                            continue;
                        }
                        Interlocked.Increment(ref _activeHandlers);
                        _ = Task.Run(() => HandleTcpClient(client));
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException ex) when (!_isRunning)
                    {
                        SpanCoderDiagnostics.LogDebug($"[CollabServer] Listener stopped: {ex.Message}");
                        break;
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogError($"[CollabServer] Accept loop error: {ex.Message}", ex);
                        break;
                    }
                }
            }
            finally
            {
                OnBackgroundHandlerCompleted();
            }
        }

        private bool ValidateToken(string? providedToken)
        {
            if (string.IsNullOrEmpty(providedToken))
                return false;

            byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedToken));
            return CryptographicOperations.FixedTimeEquals(providedHash, _authTokenHash);
        }

        private async Task HandleTcpClient(TcpClient client)
        {
            string clientId = Guid.NewGuid().ToString("N").Substring(0, 8);
            using var stream = client.GetStream();

            try
            {
                // 1. Read HTTP Upgrade headers and write handshake response within a bounded 5s deadline
                byte[] buffer = new byte[MaxHandshakeBytes];
                int totalRead = 0;
                int headerEndIndex = -1;

                using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken))
                {
                    handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));
                    while (totalRead < buffer.Length)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), handshakeCts.Token);
                        if (read <= 0)
                            break;

                        totalRead += read;
                        headerEndIndex = buffer.AsSpan(0, totalRead).IndexOf("\r\n\r\n"u8);
                        if (headerEndIndex >= 0)
                            break;
                    }

                    if (headerEndIndex < 0)
                    {
                        client.Close();
                        return;
                    }

                    string rawHeaders = Encoding.UTF8.GetString(buffer, 0, headerEndIndex);
                    var headerDict = ParseHttpHeaders(rawHeaders);

                    if (!headerDict.TryGetValue("Upgrade", out string? upgradeVal) ||
                        !upgradeVal.Equals("websocket", StringComparison.OrdinalIgnoreCase))
                    {
                        client.Close();
                        return;
                    }

                    if (!headerDict.TryGetValue("Sec-WebSocket-Key", out string? wsKey) ||
                        string.IsNullOrWhiteSpace(wsKey))
                    {
                        client.Close();
                        return;
                    }

                    // Extract Bearer or X-SpanCoder-Token credential
                    string? token = null;
                    if (headerDict.TryGetValue("Authorization", out string? authHeader) &&
                        authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        token = authHeader.Substring("Bearer ".Length).Trim();
                    }
                    else if (headerDict.TryGetValue("X-SpanCoder-Token", out string? customToken))
                    {
                        token = customToken.Trim();
                    }

                    if (!ValidateToken(token))
                    {
                        byte[] unauthorizedBytes = "HTTP/1.1 401 Unauthorized\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
                        await stream.WriteAsync(unauthorizedBytes, handshakeCts.Token);
                        await stream.FlushAsync(handshakeCts.Token);
                        SpanCoderDiagnostics.LogWarning($"[CollabServer] Rejected unauthorized WebSocket connection '{clientId}'.");
                        client.Close();
                        return;
                    }

                    string acceptKey = Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(wsKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

                    string response = "HTTP/1.1 101 Switching Protocols\r\n" +
                                      "Upgrade: websocket\r\n" +
                                      "Connection: Upgrade\r\n" +
                                      "Sec-WebSocket-Accept: " + acceptKey + "\r\n\r\n";

                    byte[] responseBytes = Encoding.UTF8.GetBytes(response);
                    await stream.WriteAsync(responseBytes, handshakeCts.Token);
                    await stream.FlushAsync(handshakeCts.Token);
                }

                // 2. Upgrade stream to WebSocket and run session
                using WebSocket webSocket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));
                await RunWebSocketSessionAsync(webSocket, clientId);
            }
            catch (OperationCanceledException)
            {
                SpanCoderDiagnostics.LogDebug($"[CollabServer] Client '{clientId}' handshake canceled.");
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[CollabServer] Exception handling client '{clientId}': {ex.Message}");
            }
            finally
            {
                client.Close();
                try { _clientGate.Release(); }
                catch (ObjectDisposedException) { }
                OnBackgroundHandlerCompleted();
            }
        }

        internal async Task RunWebSocketSessionAsync(WebSocket webSocket, string? customClientId = null)
        {
            string clientId = string.IsNullOrWhiteSpace(customClientId)
                ? Guid.NewGuid().ToString("N").Substring(0, 8)
                : customClientId;
            string? boundCrdtClientId = null;
            ClientConnection? clientConn = null;
            bool registered = false;

            try
            {
                clientConn = new ClientConnection(webSocket);
                _clients[clientId] = clientConn;
                registered = true;

                SpanCoderDiagnostics.LogInformation($"[CollabServer] Client '{clientId}' connected.");

                // Send Sync State to new client
                var syncState = new CollabSyncState
                {
                    Nodes = _crdtDoc.GetState()
                };
                var syncPayload = new CollabPayload
                {
                    Type = CollabMessageTypes.Sync,
                    Data = JsonSerializer.Serialize(syncState, CollabJsonContext.Default.CollabSyncState)
                };
                byte[] syncBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(syncPayload, CollabJsonContext.Default.CollabPayload));
                await clientConn.SendTextAsync(new ArraySegment<byte>(syncBytes), _stopToken);

                // Run incoming message loop for this client with multi-frame reassembly
                byte[] receiveBuffer = new byte[65536];
                using var messageBuffer = new MemoryStream();
                while (webSocket.State == WebSocketState.Open && !_stopToken.IsCancellationRequested)
                {
                    var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), _stopToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (webSocket.State == WebSocketState.CloseReceived)
                        {
                            using var ackCloseCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
                            ackCloseCts.CancelAfter(TimeSpan.FromSeconds(2));
                            await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", ackCloseCts.Token);
                        }
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        if (messageBuffer.Length + result.Count > MaxWebSocketMessageBytes)
                        {
                            SpanCoderDiagnostics.LogWarning($"[CollabServer] Client '{clientId}' exceeded max message size ({MaxWebSocketMessageBytes} bytes). Closing.");
                            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
                            closeCts.CancelAfter(TimeSpan.FromSeconds(2));
                            try
                            {
                                await webSocket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", closeCts.Token);
                            }
                            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                            {
                                SpanCoderDiagnostics.LogDebug($"[CollabServer] Bounded CloseAsync completed/timed out for '{clientId}': {ex.Message}");
                            }
                            break;
                        }

                        messageBuffer.Write(receiveBuffer, 0, result.Count);
                        if (result.EndOfMessage)
                        {
                            ReadOnlySpan<byte> payloadSpan = messageBuffer.GetBuffer().AsSpan(0, (int)messageBuffer.Length);
                            var payload = JsonSerializer.Deserialize(payloadSpan, CollabJsonContext.Default.CollabPayload);
                            messageBuffer.SetLength(0);

                            if (payload != null)
                            {
                                await ProcessClientMessage(clientId, payload, boundCrdtClientId, claimed => boundCrdtClientId = claimed);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                SpanCoderDiagnostics.LogDebug($"[CollabServer] Client '{clientId}' connection canceled.");
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[CollabServer] Exception handling client '{clientId}': {ex.Message}");
            }
            finally
            {
                _clients.TryRemove(clientId, out _);
                clientConn?.ReleaseRef();
                if (boundCrdtClientId != null &&
                    _claimedCrdtClientIds.TryGetValue(boundCrdtClientId, out string? owner) &&
                    owner == clientId)
                {
                    _claimedCrdtClientIds.TryRemove(boundCrdtClientId, out _);
                }
                SpanCoderDiagnostics.LogInformation($"[CollabServer] Client '{clientId}' disconnected.");

                if (registered && !_stopToken.IsCancellationRequested)
                {
                    var removeCursor = new CollabCursorMessage
                    {
                        ClientId = clientId,
                        Username = "",
                        Line = -1,
                        Character = -1
                    };
                    var payload = new CollabPayload
                    {
                        Type = CollabMessageTypes.Cursor,
                        Data = JsonSerializer.Serialize(removeCursor, CollabJsonContext.Default.CollabCursorMessage)
                    };
                    await BroadcastAsync(clientId, payload);
                }
            }
        }

        private static Dictionary<string, string> ParseHttpHeaders(string rawHeaders)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string[] lines = rawHeaders.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string key = lines[i].Substring(0, colon).Trim();
                    string value = lines[i].Substring(colon + 1).Trim();
                    dict[key] = value;
                }
            }
            return dict;
        }

        private static bool IsValidCrdtPosition(int[]? position)
        {
            if (position == null || position.Length == 0 || position.Length > MaxCrdtPositionLength)
                return false;

            for (int i = 0; i < position.Length; i++)
            {
                if (position[i] < 0 || position[i] > CrdtDocument.Base)
                    return false;
            }
            return true;
        }

        private static bool IsValidCrdtClientId(string? clientId) =>
            !string.IsNullOrWhiteSpace(clientId) && clientId.Length <= MaxCrdtClientIdLength;

        private bool TryAuthorizeCrdtClientId(
            string senderId,
            string crdtClientId,
            string? boundCrdtClientId,
            Action<string> bindClientId,
            string operationName)
        {
            if (boundCrdtClientId == null)
            {
                if (!_claimedCrdtClientIds.TryAdd(crdtClientId, senderId) &&
                    (!_claimedCrdtClientIds.TryGetValue(crdtClientId, out string? existingOwner) || existingOwner != senderId))
                {
                    SpanCoderDiagnostics.LogWarning($"[CollabServer] Dropped spoofed CRDT {operationName} ClientId '{crdtClientId}' from '{senderId}'.");
                    return false;
                }
                bindClientId(crdtClientId);
                return true;
            }

            if (!string.Equals(boundCrdtClientId, crdtClientId, StringComparison.Ordinal))
            {
                SpanCoderDiagnostics.LogWarning($"[CollabServer] Dropped mismatched CRDT {operationName} ClientId '{crdtClientId}' from '{senderId}'.");
                return false;
            }

            return true;
        }

        private async Task ProcessClientMessage(
            string senderId,
            CollabPayload payload,
            string? boundCrdtClientId,
            Action<string> bindClientId)
        {
            switch (payload.Type)
            {
                case CollabMessageTypes.Insert:
                    {
                        var msg = JsonSerializer.Deserialize(payload.Data, CollabJsonContext.Default.CollabInsertMessage);
                        if (msg == null ||
                            !IsValidCrdtPosition(msg.Position) ||
                            msg.Clock < 0 ||
                            !IsValidCrdtClientId(msg.ClientId))
                        {
                            SpanCoderDiagnostics.LogWarning($"[CollabServer] Dropped invalid CRDT Insert from '{senderId}'.");
                            return;
                        }

                        if (!TryAuthorizeCrdtClientId(senderId, msg.ClientId, boundCrdtClientId, bindClientId, "Insert"))
                        {
                            return;
                        }

                        _crdtDoc.ApplyRemoteInsert(msg);
                        await BroadcastAsync(senderId, payload);
                        break;
                    }
                case CollabMessageTypes.Delete:
                    {
                        var msg = JsonSerializer.Deserialize(payload.Data, CollabJsonContext.Default.CollabDeleteMessage);
                        if (msg == null ||
                            !IsValidCrdtPosition(msg.Position) ||
                            msg.Clock < 0 ||
                            !IsValidCrdtClientId(msg.ClientId))
                        {
                            SpanCoderDiagnostics.LogWarning($"[CollabServer] Dropped invalid CRDT Delete from '{senderId}'.");
                            return;
                        }

                        if (!TryAuthorizeCrdtClientId(senderId, msg.ClientId, boundCrdtClientId, bindClientId, "Delete"))
                        {
                            return;
                        }

                        _crdtDoc.ApplyRemoteDelete(msg);
                        await BroadcastAsync(senderId, payload);
                        break;
                    }
                case CollabMessageTypes.Cursor:
                    {
                        var msg = JsonSerializer.Deserialize(payload.Data, CollabJsonContext.Default.CollabCursorMessage);
                        if (msg != null)
                        {
                            // Overwrite client ID to enforce uniqueness
                            msg.ClientId = senderId;
                            payload.Data = JsonSerializer.Serialize(msg, CollabJsonContext.Default.CollabCursorMessage);
                            await BroadcastAsync(senderId, payload);
                        }
                        break;
                    }
            }
        }

        private async Task BroadcastAsync(string senderId, CollabPayload payload)
        {
            if (_stopToken.IsCancellationRequested)
            {
                return;
            }

            byte[] messageBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, CollabJsonContext.Default.CollabPayload));
            var segment = new ArraySegment<byte>(messageBytes);

            foreach (var kvp in _clients)
            {
                if (kvp.Key != senderId && kvp.Value.Socket.State == WebSocketState.Open)
                {
                    try
                    {
                        await kvp.Value.SendTextAsync(segment, _stopToken);
                    }
                    catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        SpanCoderDiagnostics.LogWarning($"[CollabServer] Removing dead client '{kvp.Key}' after send failure: {ex.Message}");
                        _clients.TryRemove(kvp.Key, out _);
                    }
                }
            }
        }
    }
}
