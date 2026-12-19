using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;
using SpanCoder.Shell;

namespace SpanCoder.App
{
    public class ExtensionManager : IExtensionManager, IDisposable
    {
        private const int MaxPendingTokens = 64;
        private const int MaxConcurrentExtensionConnections = 64;
        private static readonly TimeSpan PendingTokenTtl = TimeSpan.FromSeconds(60);

        private sealed record PendingTokenEntry(byte[] TokenHash, string ExtensionId, DateTimeOffset ExpiresUtc);

        private sealed class PendingFormatRequest
        {
            public long RequestId { get; }
            public TaskCompletionSource<string?> Tcs { get; }

            public PendingFormatRequest(long requestId, TaskCompletionSource<string?> tcs)
            {
                RequestId = requestId;
                Tcs = tcs;
            }
        }

        private sealed class FormatQueueEntry
        {
            public SemaphoreSlim Gate { get; } = new(1, 1);
            private int _refs = 1;

            public bool TryAddRef()
            {
                while (true)
                {
                    int current = Volatile.Read(ref _refs);
                    if (current <= 0)
                        return false;
                    if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                        return true;
                }
            }

            public void ReleaseRef()
            {
                if (Interlocked.Decrement(ref _refs) == 0)
                {
                    Gate.Dispose();
                }
            }
        }

        private TcpListener? _listener;
        private readonly ConcurrentDictionary<string, (TcpClient Client, NetworkStream Stream, object WriteLock)> _activeExtensions = new();
        private readonly ConcurrentDictionary<string, PendingTokenEntry> _pendingTokens = new();
        private readonly ConcurrentDictionary<string, Process> _extensionProcesses = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _connectionGate = new(MaxConcurrentExtensionConnections, MaxConcurrentExtensionConnections);
        private readonly CancellationTokenSource _cts = new();
        private readonly string _pluginsDirectory;
        private readonly ConcurrentDictionary<(string ExtensionId, int DocumentId), PendingFormatRequest> _pendingFormatRequests = new();
        private readonly ConcurrentDictionary<(string ExtensionId, int DocumentId), FormatQueueEntry> _formatQueues = new();
        private long _nextFormatRequestId;
        private int _disposed;

        public void AddPendingToken(string token, string extensionId)
        {
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(extensionId))
                throw new ArgumentException("Token and extensionId must be non-empty.");

            PruneExpiredPendingTokens();
            if (_pendingTokens.Count >= MaxPendingTokens)
                throw new InvalidOperationException($"Pending extension token limit ({MaxPendingTokens}) reached.");

            byte[] tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            string hashKey = Convert.ToHexString(tokenHash);
            _pendingTokens[hashKey] = new PendingTokenEntry(tokenHash, extensionId, DateTimeOffset.UtcNow + PendingTokenTtl);
        }

        private void PruneExpiredPendingTokens()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (var kvp in _pendingTokens)
            {
                if (kvp.Value.ExpiresUtc <= now)
                {
                    _pendingTokens.TryRemove(kvp.Key, out _);
                }
            }
        }

        private bool VerifyAndConsumePendingToken(string? providedToken, string extensionId)
        {
            if (string.IsNullOrEmpty(providedToken) || string.IsNullOrEmpty(extensionId))
                return false;

            PruneExpiredPendingTokens();
            byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedToken));
            string hashKey = Convert.ToHexString(providedHash);

            if (_pendingTokens.TryGetValue(hashKey, out PendingTokenEntry? entry) &&
                CryptographicOperations.FixedTimeEquals(providedHash, entry.TokenHash) &&
                string.Equals(entry.ExtensionId, extensionId, StringComparison.Ordinal) &&
                entry.ExpiresUtc > DateTimeOffset.UtcNow)
            {
                return _pendingTokens.TryRemove(hashKey, out _);
            }

            return false;
        }

        public int Port { get; private set; }

        public event Action<string, ExtensionManifest>? ExtensionRegistered;
        public event Action<string, string>? PanelContentUpdated;
        public event Action<string>? ExtensionUnregistered;
        public event Action<string, string, string, string, string>? StatusBarItemUpdated;

        public ExtensionManager(string pluginsDirectory)
        {
            _pluginsDirectory = pluginsDirectory;
            SettingsManager.SettingChanged += OnSettingChanged;
        }

        public void Start()
        {
            // 1. Start TCP Listener on a dynamic port
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            SpanCoderDiagnostics.LogInformation($"[ExtensionManager] Listening on port {Port}");

            // 2. Start Accept Loop
            CancellationToken hostToken = _cts.Token;
            Task.Run(() => AcceptLoop(Port, hostToken));

            // 3. Scan and Launch plugins
            ScanAndLaunchPlugins(Port);
        }

        public static (string FileName, string? AssemblyArg) ResolveLaunchTarget(string entryPointPath)
        {
            if (entryPointPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                string? dir = Path.GetDirectoryName(entryPointPath);
                string baseName = Path.GetFileNameWithoutExtension(entryPointPath);
                string nativeName = OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;
                string nativeCandidate = string.IsNullOrEmpty(dir) ? nativeName : Path.Combine(dir, nativeName);
                if (File.Exists(nativeCandidate))
                {
                    return (nativeCandidate, null);
                }
                return ("dotnet", entryPointPath);
            }

            return (entryPointPath, null);
        }

        private static bool CanLaunchEntryPoint(string fullPath)
        {
            if (File.Exists(fullPath))
            {
                return true;
            }
            if (fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var (nativeExe, assemblyArg) = ResolveLaunchTarget(fullPath);
                return assemblyArg == null && File.Exists(nativeExe);
            }
            return false;
        }

        private void ScanAndLaunchPlugins(int port)
        {
            if (!Directory.Exists(_pluginsDirectory))
            {
                Directory.CreateDirectory(_pluginsDirectory);
            }

            foreach (var dir in Directory.GetDirectories(_pluginsDirectory))
            {
                string manifestPath = Path.Combine(dir, "plugin.json");
                if (File.Exists(manifestPath))
                {
                    try
                    {
                        string json = File.ReadAllText(manifestPath);
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        string extensionId = root.GetProperty("id").GetString() ?? "";
                        if (root.TryGetProperty("entryPoint", out var entryPointEl))
                        {
                            string entryPoint = entryPointEl.GetString() ?? "";
                            if (TryResolveContainedEntryPoint(dir, entryPoint, out string fullPath) &&
                                CanLaunchEntryPoint(fullPath))
                            {
                                LaunchPlugin(extensionId, fullPath, port);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogError($"[ExtensionManager] Failed to launch plugin in {dir}: {ex.Message}", ex);
                    }
                }
            }
        }

        public static bool TryResolveContainedEntryPoint(string pluginDir, string entryPoint, out string resolvedPath)
        {
            resolvedPath = "";
            if (string.IsNullOrWhiteSpace(pluginDir) || string.IsNullOrWhiteSpace(entryPoint))
                return false;

            if (!PathSafety.TryResolveContained(pluginDir, entryPoint, out resolvedPath))
            {
                SpanCoderDiagnostics.LogWarning($"[ExtensionManager] Rejected unsafe plugin entryPoint '{entryPoint}'.");
                resolvedPath = "";
                return false;
            }
            return true;
        }

        private void LaunchPlugin(string extensionId, string path, int port)
        {
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            AddPendingToken(token, extensionId);

            var (executable, assemblyArg) = ResolveLaunchTarget(path);

            SpanCoderDiagnostics.LogInformation($"[ExtensionManager] Launching plugin process '{extensionId}' on port {port} using '{Path.GetFileName(executable)}'.");
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (!string.IsNullOrEmpty(assemblyArg))
            {
                psi.ArgumentList.Add(assemblyArg);
            }
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.EnvironmentVariables["SPANCODER_EXT_TOKEN"] = token;

            var proc = Process.Start(psi);
            if (proc != null)
            {
                if (_extensionProcesses.TryRemove(extensionId, out var oldProc))
                {
                    try
                    {
                        if (!oldProc.HasExited) oldProc.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        SpanCoderDiagnostics.LogDebug($"[ExtensionManager] Previous process cleanup for '{extensionId}': {ex.Message}");
                    }
                    oldProc.Dispose();
                }
                _extensionProcesses[extensionId] = proc;
            }
        }

        public void InstallAndLaunchPlugin(string pluginDir)
        {
            string manifestPath = Path.Combine(pluginDir, "plugin.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    string json = File.ReadAllText(manifestPath);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    string extensionId = root.GetProperty("id").GetString() ?? "";
                    if (root.TryGetProperty("entryPoint", out var entryPointEl))
                    {
                        string entryPoint = entryPointEl.GetString() ?? "";
                        if (TryResolveContainedEntryPoint(pluginDir, entryPoint, out string fullPath) &&
                            CanLaunchEntryPoint(fullPath))
                        {
                            LaunchPlugin(extensionId, fullPath, Port);
                        }
                    }
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[ExtensionManager] Failed to launch dynamic plugin: {ex.Message}", ex);
                }
            }
        }

        public void UninstallPlugin(string extensionId)
        {
            if (_activeExtensions.TryRemove(extensionId, out var ext))
            {
                try
                {
                    ext.Client.Close();
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[ExtensionManager] Close during uninstall for '{extensionId}': {ex.Message}");
                }

                ExtensionUnregistered?.Invoke(extensionId);
            }

            if (_extensionProcesses.TryRemove(extensionId, out var proc))
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[ExtensionManager] Kill during uninstall for '{extensionId}': {ex.Message}");
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        private async Task AcceptLoop(int port, CancellationToken hostToken)
        {
            try
            {
                while (!hostToken.IsCancellationRequested && _listener != null)
                {
                    var client = await _listener.AcceptTcpClientAsync(hostToken);
                    if (!_connectionGate.Wait(0))
                    {
                        SpanCoderDiagnostics.LogWarning("[ExtensionManager] Connection limit reached; rejecting excess extension connection.");
                        client.Close();
                        continue;
                    }
                    _ = Task.Run(() => HandleClientAsync(client, hostToken));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                SpanCoderDiagnostics.LogDebug("[ExtensionManager] Accept loop stopped.");
            }
            catch (Exception ex)
            {
                if (!hostToken.IsCancellationRequested)
                {
                    SpanCoderDiagnostics.LogError($"[ExtensionManager] Accept error: {ex.Message}", ex);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken hostToken)
        {
            var stream = client.GetStream();
            string? registeredExtensionId = null;

            try
            {
                // Enforce a 2-second timeout for initial authentication/registration handshake
                using var ctsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken, ctsTimeout.Token);

                byte[] headerBuffer = new byte[BinaryMessageSerializer.HeaderSize];
                
                // 1. Read first message (MUST be RegisterExtension, strictly bounded pre-auth)
                int readBytes = await ReadExactlyAsync(stream, headerBuffer, 0, headerBuffer.Length, linkedCts.Token);
                if (readBytes == 0) return;

                if (!BinaryMessageSerializer.TryParseHeader(headerBuffer, out var header) || header.Type != MessageTypes.RegisterExtension)
                {
                    SpanCoderDiagnostics.LogWarning("[ExtensionManager] Client connection rejected: First message was not RegisterExtension.");
                    return;
                }

                const int maxPreAuthFrameBytes = 256 * 1024;
                const int maxExtensionMessageBytes = 64 * 1024 * 1024;
                if (header.Length < BinaryMessageSerializer.HeaderSize || header.Length > maxPreAuthFrameBytes)
                {
                    SpanCoderDiagnostics.LogWarning($"[ExtensionManager] Rejected invalid or oversized pre-auth registration frame length: {header.Length}");
                    return;
                }

                byte[] payload = new byte[header.Length];
                Array.Copy(headerBuffer, 0, payload, 0, headerBuffer.Length);
                if (header.Length > headerBuffer.Length)
                {
                    await ReadExactlyAsync(stream, payload, headerBuffer.Length, header.Length - headerBuffer.Length, linkedCts.Token);
                }

                var jsonSpan = BinaryMessageSerializer.ParseRegisterExtension(payload, out string token);
                string json = Encoding.UTF8.GetString(jsonSpan);
                var manifest = ParseManifest(json);

                // Verify token presence and association without leaking token material into logs
                if (!VerifyAndConsumePendingToken(token, manifest.Id))
                {
                    SpanCoderDiagnostics.LogWarning($"[ExtensionManager] Client connection rejected: Invalid or unauthorized token for extension '{manifest.Id}'.");
                    return;
                }

                // Close any previous socket registered under the same extension id
                if (_activeExtensions.TryGetValue(manifest.Id, out var prevExt))
                {
                    try { prevExt.Client.Close(); } catch { }
                }
                registeredExtensionId = manifest.Id;
                _activeExtensions[manifest.Id] = (client, stream, new object());

                SpanCoderDiagnostics.LogInformation($"[ExtensionManager] Extension '{manifest.Id}' authenticated and registered successfully.");
                ExtensionRegistered?.Invoke(manifest.Id, manifest);

                // 2. Enter standard message loop (no handshake timeout, only host shutdown cancellation)
                while (!hostToken.IsCancellationRequested && client.Connected)
                {
                    readBytes = await ReadExactlyAsync(stream, headerBuffer, 0, headerBuffer.Length, hostToken);
                    if (readBytes <= 0) break;

                    if (!BinaryMessageSerializer.TryParseHeader(headerBuffer, out header))
                    {
                        throw new InvalidDataException("Invalid binary header from extension");
                    }

                    if (header.Length < BinaryMessageSerializer.HeaderSize || header.Length > maxExtensionMessageBytes)
                    {
                        throw new InvalidDataException($"Invalid extension frame length: {header.Length}");
                    }

                    payload = new byte[header.Length];
                    Array.Copy(headerBuffer, 0, payload, 0, headerBuffer.Length);
                    if (header.Length > headerBuffer.Length)
                    {
                        await ReadExactlyAsync(stream, payload, headerBuffer.Length, header.Length - headerBuffer.Length, hostToken);
                    }

                    if (header.Type == MessageTypes.UpdateExtensionPanel)
                    {
                        BinaryMessageSerializer.ParseUpdateExtensionPanel(payload, out string panelId, out string content);
                        PanelContentUpdated?.Invoke(panelId, content);
                    }
                    else if (header.Type == MessageTypes.UpdateExtensionStatusBarItem)
                    {
                        BinaryMessageSerializer.ParseUpdateExtensionStatusBarItem(payload, out string itemId, out string text, out string tooltip, out string commandId);
                        StatusBarItemUpdated?.Invoke(registeredExtensionId ?? "", itemId, text, tooltip, commandId);
                    }
                    else if (header.Type == MessageTypes.FormatDocumentResponse)
                    {
                        string formattedContent = BinaryMessageSerializer.ParseFormatDocumentResponse(payload, out int docId);
                        var key = (registeredExtensionId ?? "", docId);
                        if (_pendingFormatRequests.TryRemove(key, out var pending))
                        {
                            pending.Tcs.TrySetResult(formattedContent);
                        }
                    }
                    else if (header.Type == MessageTypes.RegisterExtension)
                    {
                        throw new InvalidDataException("Extension already registered");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                SpanCoderDiagnostics.LogInformation("[ExtensionManager] Extension connection closed (canceled).");
            }
            catch (Exception ex)
            {
                if (hostToken.IsCancellationRequested)
                {
                    SpanCoderDiagnostics.LogInformation("[ExtensionManager] Extension connection closed during shutdown.");
                }
                else
                {
                    SpanCoderDiagnostics.LogError($"[ExtensionManager] Extension communication error: {ex.Message}", ex);
                }
            }
            finally
            {
                if (registeredExtensionId != null)
                {
                    _activeExtensions.TryRemove(registeredExtensionId, out _);
                    foreach (var kvp in _pendingFormatRequests)
                    {
                        if (string.Equals(kvp.Key.ExtensionId, registeredExtensionId, StringComparison.Ordinal) &&
                            _pendingFormatRequests.TryRemove(kvp.Key, out var pending))
                        {
                            pending.Tcs.TrySetCanceled();
                        }
                    }
                    ExtensionUnregistered?.Invoke(registeredExtensionId);
                }
                client.Close();
                try { _connectionGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }

        private async Task<int> ReadExactlyAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken token)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset + totalRead, count - totalRead), token);
                if (read <= 0)
                {
                    if (totalRead == 0) return 0;
                    throw new EndOfStreamException($"Unexpected EOF after {totalRead} of {count} bytes.");
                }
                totalRead += read;
            }
            return totalRead;
        }

        public void ExecuteCommand(string extensionId, string commandId)
        {
            if (_activeExtensions.TryGetValue(extensionId, out var ext))
            {
                byte[] temp = new byte[BinaryMessageSerializer.HeaderSize + 4 + commandId.Length * sizeof(char)];
                int len = BinaryMessageSerializer.WriteExecuteExtensionCommand(temp, commandId);
                byte[] payload = new byte[len];
                Array.Copy(temp, 0, payload, 0, len);

                lock (ext.WriteLock)
                {
                    try
                    {
                        ext.Stream.Write(payload, 0, len);
                        ext.Stream.Flush();
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogError($"[ExtensionManager] Failed to dispatch command '{commandId}' to extension '{extensionId}': {ex.Message}", ex);
                    }
                }
            }
            else
            {
                SpanCoderDiagnostics.LogWarning($"[ExtensionManager] Cannot execute command '{commandId}': Extension '{extensionId}' is not connected.");
            }
        }

        public void ExecuteCommandWithContext(string extensionId, string commandId, string activeFilePath, string activeContent)
        {
            if (_activeExtensions.TryGetValue(extensionId, out var ext))
            {
                int sizeNeeded = BinaryMessageSerializer.HeaderSize + 4 + commandId.Length * sizeof(char) + 4 + activeFilePath.Length * sizeof(char) + 4 + activeContent.Length * sizeof(char);
                byte[] temp = new byte[sizeNeeded];
                int len = BinaryMessageSerializer.WriteExecuteExtensionCommandWithContext(temp, commandId, activeFilePath, activeContent);
                byte[] payload = new byte[len];
                Array.Copy(temp, 0, payload, 0, len);

                lock (ext.WriteLock)
                {
                    try
                    {
                        ext.Stream.Write(payload, 0, len);
                        ext.Stream.Flush();
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogError($"[ExtensionManager] Failed to dispatch command '{commandId}' with context to extension '{extensionId}': {ex.Message}", ex);
                    }
                }
            }
            else
            {
                SpanCoderDiagnostics.LogWarning($"[ExtensionManager] Cannot execute command '{commandId}' with context: Extension '{extensionId}' is not connected.");
            }
        }

        private FormatQueueEntry? TryAcquireFormatQueue((string ExtensionId, int DocumentId) key)
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                var candidate = _formatQueues.GetOrAdd(key, _ => new FormatQueueEntry());
                if (candidate.TryAddRef())
                {
                    if (Volatile.Read(ref _disposed) == 0)
                        return candidate;
                    candidate.ReleaseRef();
                    return null;
                }

                _formatQueues.TryRemove(new KeyValuePair<(string, int), FormatQueueEntry>(key, candidate));
            }

            return null;
        }

        public async Task<string?> FormatDocumentAsync(string extensionId, int documentId, string filePath, string content)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_activeExtensions.ContainsKey(extensionId))
            {
                return null;
            }

            var key = (extensionId, documentId);
            FormatQueueEntry? queue = TryAcquireFormatQueue(key);
            if (queue == null)
            {
                return null;
            }

            bool gateAcquired = false;
            PendingFormatRequest? entry = null;
            try
            {
                CancellationToken hostToken;
                try
                {
                    hostToken = _cts.Token;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }

                await queue.Gate.WaitAsync(hostToken);
                gateAcquired = true;

                if (Volatile.Read(ref _disposed) != 0 || !_activeExtensions.TryGetValue(extensionId, out var ext))
                {
                    return null;
                }

                long requestId = Interlocked.Increment(ref _nextFormatRequestId);
                var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                entry = new PendingFormatRequest(requestId, tcs);

                _pendingFormatRequests.AddOrUpdate(
                    key,
                    entry,
                    (_, existing) =>
                    {
                        existing.Tcs.TrySetCanceled();
                        return entry;
                    });

                int sizeNeeded = BinaryMessageSerializer.HeaderSize + 4 + filePath.Length * sizeof(char) + 4 + content.Length * sizeof(char);
                byte[] temp = new byte[sizeNeeded];
                int len = BinaryMessageSerializer.WriteFormatDocumentRequest(temp, documentId, filePath, content);
                byte[] payload = new byte[len];
                Array.Copy(temp, 0, payload, 0, len);

                lock (ext.WriteLock)
                {
                    ext.Stream.Write(payload, 0, len);
                    ext.Stream.Flush();
                }

                return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3), hostToken);
            }
            catch (TimeoutException)
            {
                SpanCoderDiagnostics.LogWarning($"[ExtensionManager] Formatting request timed out for extension '{extensionId}' and document {documentId}.");
                if (entry != null)
                {
                    _pendingFormatRequests.TryRemove(new KeyValuePair<(string, int), PendingFormatRequest>(key, entry));
                }
                return null;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                if (entry != null)
                {
                    _pendingFormatRequests.TryRemove(new KeyValuePair<(string, int), PendingFormatRequest>(key, entry));
                }
                return null;
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[ExtensionManager] Error during formatting request: {ex.Message}", ex);
                if (entry != null)
                {
                    _pendingFormatRequests.TryRemove(new KeyValuePair<(string, int), PendingFormatRequest>(key, entry));
                }
                return null;
            }
            finally
            {
                if (gateAcquired)
                {
                    queue.Gate.Release();
                }
                queue.ReleaseRef();
            }
        }

        private ExtensionManifest ParseManifest(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string id = root.GetProperty("id").GetString() ?? "";
            
            var commands = new List<CommandDescriptor>();
            if (root.TryGetProperty("commands", out var cmdEl))
            {
                foreach (var el in cmdEl.EnumerateArray())
                {
                    string cmdId = el.GetProperty("id").GetString() ?? "";
                    string displayName = el.GetProperty("displayName").GetString() ?? "";
                    string category = el.TryGetProperty("category", out var catEl) ? (catEl.GetString() ?? "") : "";
                    string defaultShortcut = el.TryGetProperty("defaultShortcut", out var scEl) ? (scEl.GetString() ?? "") : "";
                    commands.Add(new CommandDescriptor(cmdId, displayName, category, defaultShortcut));
                }
            }

            var menuItems = new List<MenuItemDescriptor>();
            if (root.TryGetProperty("menuItems", out var menuEl))
            {
                foreach (var el in menuEl.EnumerateArray())
                {
                    string commandId = el.GetProperty("commandId").GetString() ?? "";
                    string menuPath = el.GetProperty("menuPath").GetString() ?? "";
                    int order = el.GetProperty("orderPriority").GetInt32();
                    menuItems.Add(new MenuItemDescriptor(commandId, menuPath, order));
                }
            }

            var panels = new List<PanelDescriptor>();
            if (root.TryGetProperty("panels", out var panelsEl))
            {
                foreach (var el in panelsEl.EnumerateArray())
                {
                    string panelId = el.GetProperty("id").GetString() ?? "";
                    string title = el.GetProperty("title").GetString() ?? "";
                    panels.Add(new PanelDescriptor(panelId, title));
                }
            }

            var languages = new List<LanguageConfigDescriptor>();
            if (root.TryGetProperty("languages", out var langEl))
            {
                foreach (var el in langEl.EnumerateArray())
                {
                    string ext = el.GetProperty("extension").GetString() ?? "";
                    string? lineComment = el.TryGetProperty("lineComment", out var lc) ? lc.GetString() : null;
                    string? blockStart = el.TryGetProperty("blockCommentStart", out var bs) ? bs.GetString() : null;
                    string? blockEnd = el.TryGetProperty("blockCommentEnd", out var be) ? be.GetString() : null;
                    
                    var keywords = new List<string>();
                    if (el.TryGetProperty("keywords", out var kwEl))
                    {
                        foreach (var kw in kwEl.EnumerateArray())
                        {
                            keywords.Add(kw.GetString() ?? "");
                        }
                    }

                    var types = new List<string>();
                    if (el.TryGetProperty("types", out var tyEl))
                    {
                        foreach (var ty in tyEl.EnumerateArray())
                        {
                            types.Add(ty.GetString() ?? "");
                        }
                    }

                    languages.Add(new LanguageConfigDescriptor(ext, lineComment, blockStart, blockEnd, keywords, types));
                }
            }

            var toolbarItems = new List<ToolbarItemDescriptor>();
            if (root.TryGetProperty("toolbarItems", out var tbEl))
            {
                foreach (var el in tbEl.EnumerateArray())
                {
                    string commandId = el.GetProperty("commandId").GetString() ?? "";
                    string displayName = el.GetProperty("displayName").GetString() ?? "";
                    string? iconPath = el.TryGetProperty("iconPath", out var ip) ? ip.GetString() : null;
                    int order = el.TryGetProperty("orderPriority", out var op) ? op.GetInt32() : 100;
                    toolbarItems.Add(new ToolbarItemDescriptor(commandId, displayName, iconPath, order));
                }
            }

            var settings = new List<SettingDescriptor>();
            if (root.TryGetProperty("settings", out var settingsEl))
            {
                foreach (var el in settingsEl.EnumerateArray())
                {
                    string settingId = el.GetProperty("id").GetString() ?? "";
                    string displayName = el.GetProperty("displayName").GetString() ?? "";
                    string type = el.TryGetProperty("type", out var typeProp) ? (typeProp.GetString() ?? "string") : "string";
                    string defaultValue = el.TryGetProperty("defaultValue", out var defProp) ? (defProp.GetString() ?? "") : "";
                    settings.Add(new SettingDescriptor(settingId, displayName, type, defaultValue));
                }
            }

            var statusBarItems = new List<StatusBarItemDescriptor>();
            if (root.TryGetProperty("statusBarItems", out var sbEl))
            {
                foreach (var el in sbEl.EnumerateArray())
                {
                    string sbId = el.GetProperty("id").GetString() ?? "";
                    string text = el.GetProperty("text").GetString() ?? "";
                    string? tooltip = el.TryGetProperty("tooltip", out var ttProp) ? ttProp.GetString() : null;
                    string? commandId = el.TryGetProperty("commandId", out var cmdProp) ? cmdProp.GetString() : null;
                    int alignment = el.TryGetProperty("alignment", out var alignProp) ? alignProp.GetInt32() : 1; // 1 = Right default
                    int order = el.TryGetProperty("orderPriority", out var orderProp) ? orderProp.GetInt32() : 100;
                    statusBarItems.Add(new StatusBarItemDescriptor(sbId, text, tooltip, commandId, alignment, order));
                }
            }

            var formatters = new List<string>();
            if (root.TryGetProperty("formatters", out var formattersEl))
            {
                foreach (var el in formattersEl.EnumerateArray())
                {
                    formatters.Add(el.GetString() ?? "");
                }
            }

            return new ExtensionManifest(id, commands, menuItems, panels, languages, toolbarItems, settings, statusBarItems, formatters);
        }

        private void OnSettingChanged(string settingId)
        {
            foreach (var extId in _activeExtensions.Keys)
            {
                if (settingId.StartsWith(extId + ".", StringComparison.OrdinalIgnoreCase))
                {
                    string value = SettingsManager.Get(settingId);
                    SendSettingChanged(extId, settingId, value);
                }
            }
        }

        private void SendSettingChanged(string extensionId, string settingId, string value)
        {
            if (_activeExtensions.TryGetValue(extensionId, out var ext))
            {
                byte[] temp = new byte[BinaryMessageSerializer.HeaderSize + 8 + (settingId.Length + value.Length) * sizeof(char)];
                int len = BinaryMessageSerializer.WriteExtensionSettingChanged(temp, settingId, value);
                byte[] payload = new byte[len];
                Array.Copy(temp, 0, payload, 0, len);

                lock (ext.WriteLock)
                {
                    try
                    {
                        ext.Stream.Write(payload, 0, len);
                        ext.Stream.Flush();
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogError($"[ExtensionManager] Failed to send setting changed notification to '{extensionId}': {ex.Message}", ex);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            SettingsManager.SettingChanged -= OnSettingChanged;
            _cts.Cancel();
            _listener?.Stop();

            foreach (var kvp in _pendingFormatRequests)
            {
                if (_pendingFormatRequests.TryRemove(kvp.Key, out var pending))
                {
                    pending.Tcs.TrySetCanceled();
                }
            }

            foreach (var kvp in _formatQueues)
            {
                if (_formatQueues.TryRemove(kvp.Key, out var queue))
                {
                    queue.ReleaseRef();
                }
            }

            foreach (var kvp in _extensionProcesses)
            {
                if (_extensionProcesses.TryRemove(kvp.Key, out var proc))
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        SpanCoderDiagnostics.LogDebug($"[ExtensionManager] Dispose kill for '{kvp.Key}': {ex.Message}");
                    }
                    proc.Dispose();
                }
            }

            foreach (var ext in _activeExtensions.Values)
            {
                try
                {
                    ext.Client.Close();
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[ExtensionManager] Dispose socket close: {ex.Message}");
                }
            }
            _activeExtensions.Clear();
            _cts.Dispose();
            _connectionGate.Dispose();
        }
    }
}
