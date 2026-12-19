using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SpanCoder.Contracts;

namespace SpanCoder.Engine
{
    public class Program
    {
        private const int MaxIpcMessageBytes = 100 * 1024 * 1024;
        private const int MaxAuthFrameBytes = 4096;
        private const int AuthTimeoutMs = 2000;

        public static void Main(string[] args)
        {
            SpanCoderDiagnostics.Logger = new ConsoleGlacierLogger(LogLevel.Information);

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--mock-lsp")
                {
                    MockLspServer.Run();
                    return;
                }
                if (args[i] == "--mock-dap")
                {
                    MockDapServer.Run();
                    return;
                }
                if (args[i] == "--mock-silicon-dap")
                {
                    MockSiliconDapServer.Run();
                    return;
                }
            }

            int port = 0;
            bool listen = false;
            IPAddress bindAddress = IPAddress.Loopback;
            string? cliToken = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--listen" || args[i] == "-l")
                {
                    listen = true;
                }
                else if ((args[i] == "--port" || args[i] == "-p") && i + 1 < args.Length)
                {
                    int.TryParse(args[i + 1], out port);
                    i++;
                }
                else if (args[i] == "--bind" && i + 1 < args.Length)
                {
                    if (IPAddress.TryParse(args[i + 1], out var parsedIp))
                    {
                        bindAddress = parsedIp;
                    }
                    i++;
                }
                else if (args[i] == "--token" && i + 1 < args.Length)
                {
                    cliToken = args[i + 1];
                    i++;
                }
            }

            if (port == 0)
            {
                SpanCoderDiagnostics.LogInformation("Usage: SpanCoder.Engine --port <port> [--listen] [--bind <ip>] [--token <token>]");
                return;
            }

            if (listen)
            {
                string effectiveToken = !string.IsNullOrWhiteSpace(cliToken)
                    ? cliToken
                    : Environment.GetEnvironmentVariable("SPANCODER_IPC_TOKEN") ?? "";
                if (string.IsNullOrWhiteSpace(effectiveToken))
                {
                    effectiveToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                }
                byte[] expectedTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(effectiveToken));

                var listener = new TcpListener(bindAddress, port);
                listener.Start();
                SpanCoderDiagnostics.LogInformation($"[Engine] Listening for authenticated connections on {bindAddress}:{port}...");
                while (true)
                {
                    try
                    {
                        var client = listener.AcceptTcpClient();
                        HandleClient(client, requireAuth: true, expectedTokenHash);
                    }
                    catch (Exception ex)
                    {
                        SpanCoderDiagnostics.LogError($"[Engine] Listener error: {ex.Message}");
                        Thread.Sleep(1000);
                    }
                }
            }
            else
            {
                SpanCoderDiagnostics.LogInformation($"[Engine] Connecting to host on port {port}...");
                TcpClient client;
                try
                {
                    client = new TcpClient();
                    client.Connect("127.0.0.1", port);

                    string ipcToken = !string.IsNullOrWhiteSpace(cliToken)
                        ? cliToken
                        : Environment.GetEnvironmentVariable("SPANCODER_IPC_TOKEN") ?? "";
                    var stream = client.GetStream();
                    byte[] authBuf = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + ipcToken.Length * sizeof(char)];
                    int authLen = BinaryMessageSerializer.WriteAuthHandshake(authBuf, ipcToken);
                    stream.Write(authBuf, 0, authLen);
                    stream.Flush();
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[Engine] Failed to connect: {ex.Message}");
                    return;
                }

                HandleClient(client, requireAuth: false, expectedTokenHash: null);
            }
        }

        private static void HandleClient(TcpClient client, bool requireAuth, byte[]? expectedTokenHash)
        {
            SpanCoderDiagnostics.LogInformation("[Engine] Client connected. Starting message loop.");
            using var stream = client.GetStream();

            if (requireAuth)
            {
                try
                {
                    stream.ReadTimeout = AuthTimeoutMs;
                    byte[] authHeaderBuf = new byte[BinaryMessageSerializer.HeaderSize];
                    ReadExactly(stream, authHeaderBuf, 0, authHeaderBuf.Length);
                    if (!BinaryMessageSerializer.TryParseHeader(authHeaderBuf, out var authHeader))
                    {
                        throw new InvalidDataException("Failed to parse auth handshake header.");
                    }

                    if (authHeader.Length < BinaryMessageSerializer.HeaderSize || authHeader.Length > MaxAuthFrameBytes)
                    {
                        throw new InvalidDataException($"Invalid handshake frame length: {authHeader.Length}");
                    }

                    if (authHeader.Type != MessageTypes.AuthHandshake)
                    {
                        throw new InvalidDataException($"Expected AuthHandshake message, got type {authHeader.Type}.");
                    }

                    byte[] authPayload = new byte[authHeader.Length];
                    Array.Copy(authHeaderBuf, 0, authPayload, 0, authHeaderBuf.Length);
                    if (authHeader.Length > authHeaderBuf.Length)
                    {
                        ReadExactly(stream, authPayload, authHeaderBuf.Length, authHeader.Length - authHeaderBuf.Length);
                    }

                    string providedToken = BinaryMessageSerializer.ParseAuthHandshake(authPayload);
                    byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedToken));
                    if (expectedTokenHash == null || !CryptographicOperations.FixedTimeEquals(providedHash, expectedTokenHash))
                    {
                        SpanCoderDiagnostics.LogWarning("[Engine] Rejected unauthenticated IPC client.");
                        client.Close();
                        return;
                    }

                    stream.ReadTimeout = Timeout.Infinite;
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogWarning($"[Engine] Auth handshake failed or invalid frame: {ex.Message}");
                    client.Close();
                    return;
                }
            }

            var engineHost = new EngineHost();
            if (requireAuth)
            {
                // Remote (--listen) sessions are confined to an explicit workspace root (default: current directory).
                string remoteRoot = Environment.GetEnvironmentVariable("SPANCODER_WORKSPACE_ROOT") ?? Directory.GetCurrentDirectory();
                engineHost.AllowedWorkspaceRoot = remoteRoot;
            }
            object socketLock = new object();

            // Subscribe to output events and write back to the socket
            engineHost.MessageReceived += (responsePayload) =>
            {
                try
                {
                    lock (socketLock)
                    {
                        stream.Write(responsePayload, 0, responsePayload.Length);
                        stream.Flush();
                    }
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogError($"[Engine] Error writing response: {ex.Message}");
                }
            };

            engineHost.Start();

            byte[] headerBuffer = new byte[BinaryMessageSerializer.HeaderSize];
            try
            {
                while (client.Connected)
                {
                    // Read header (13 bytes)
                    ReadExactly(stream, headerBuffer, 0, headerBuffer.Length);
                    
                    // Parse header length (total packet size)
                    if (!BinaryMessageSerializer.TryParseHeader(headerBuffer, out var header))
                    {
                        throw new InvalidDataException("Failed to parse message header.");
                    }

                    int messageLength = header.Length;
                    if (messageLength < headerBuffer.Length || messageLength > MaxIpcMessageBytes)
                    {
                        throw new InvalidDataException($"Invalid message length: {messageLength}");
                    }

                    byte[] fullMessage = new byte[messageLength];
                    Array.Copy(headerBuffer, 0, fullMessage, 0, headerBuffer.Length);

                    if (messageLength > headerBuffer.Length)
                    {
                        ReadExactly(stream, fullMessage, headerBuffer.Length, messageLength - headerBuffer.Length);
                    }

                    // Enqueue message into engine host
                    engineHost.Input.TryWrite(fullMessage);
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[Engine] Connection closed or error: {ex.Message}");
            }
            finally
            {
                engineHost.Stop();
                client.Close();
                SpanCoderDiagnostics.LogInformation("[Engine] Client disconnected.");
            }
        }

        private static void ReadExactly(NetworkStream stream, byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, offset + totalRead, count - totalRead);
                if (read <= 0)
                    throw new IOException("Socket closed prematurely");
                totalRead += read;
            }
        }
    }
}
