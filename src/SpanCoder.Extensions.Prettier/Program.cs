using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Extensions.Prettier
{
    internal class Program
    {
        internal const int MaxIpcFrameBytes = 64 * 1024 * 1024;
        private static readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

        internal static bool IsValidFrameLength(int length) =>
            length >= BinaryMessageSerializer.HeaderSize && length <= MaxIpcFrameBytes;

        internal static async Task Main(string[] args)
        {
            int port = 0;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length)
                {
                    int.TryParse(args[i + 1], out port);
                }
            }

            if (port == 0)
            {
                SpanCoderDiagnostics.LogInformation("Usage: plugin --port <port>");
                return;
            }

            if (ReferenceEquals(SpanCoderDiagnostics.Logger, NullGlacierLogger.Instance))
            {
                SpanCoderDiagnostics.Logger = new ConsoleGlacierLogger(LogLevel.Information);
            }

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string manifestPath = Path.Combine(exeDir, "plugin.json");
            await RunAsync(port, manifestPath);
        }

        internal static async Task RunAsync(int port, string manifestPath, CancellationToken cancellationToken = default)
        {
            SpanCoderDiagnostics.LogInformation($"[PrettierPlugin] Connecting to port {port}...");

            TcpClient? client = null;
            NetworkStream? stream = null;
            try
            {
                client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port, cancellationToken);
                stream = client.GetStream();

                if (!File.Exists(manifestPath))
                {
                    SpanCoderDiagnostics.LogError($"[PrettierPlugin] Manifest not found at {manifestPath}");
                    return;
                }

                string token = Environment.GetEnvironmentVariable("SPANCODER_EXT_TOKEN") ?? "";
                string manifestJson = File.ReadAllText(manifestPath);
                byte[] jsonBytes = Encoding.UTF8.GetBytes(manifestJson);
                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + token.Length * sizeof(char) + sizeof(int) + jsonBytes.Length];
                int len = BinaryMessageSerializer.WriteRegisterExtension(buffer, token, jsonBytes);

                SpanCoderDiagnostics.LogInformation("[PrettierPlugin] Registering extension...");
                await SendMessageAsync(stream, buffer, len, cancellationToken);

                byte[] headerBuffer = new byte[BinaryMessageSerializer.HeaderSize];
                while (client.Connected && !cancellationToken.IsCancellationRequested)
                {
                    int readBytes = await ReadExactlyAsync(stream, headerBuffer, 0, headerBuffer.Length, cancellationToken);
                    if (readBytes <= 0) break;

                    if (!BinaryMessageSerializer.TryParseHeader(headerBuffer, out var header) || !IsValidFrameLength(header.Length))
                    {
                        SpanCoderDiagnostics.LogWarning($"[PrettierPlugin] Rejected invalid frame length: {header.Length}");
                        break;
                    }

                    byte[] payload = new byte[header.Length];
                    Array.Copy(headerBuffer, 0, payload, 0, headerBuffer.Length);
                    if (header.Length > headerBuffer.Length)
                    {
                        int bodyBytes = await ReadExactlyAsync(stream, payload, headerBuffer.Length, header.Length - headerBuffer.Length, cancellationToken);
                        if (bodyBytes < header.Length - headerBuffer.Length) break;
                    }

                    if (header.Type == MessageTypes.ExecuteExtensionCommand)
                    {
                        string commandId = BinaryMessageSerializer.ParseExecuteExtensionCommand(payload);
                        SpanCoderDiagnostics.LogInformation($"[PrettierPlugin] Received command: {commandId}");
                    }
                    else if (header.Type == MessageTypes.ExtensionSettingChanged)
                    {
                        BinaryMessageSerializer.ParseExtensionSettingChanged(payload, out string settingId, out string value);
                        SpanCoderDiagnostics.LogInformation($"[PrettierPlugin] Setting changed: {settingId} = {value}");
                    }
                    else if (header.Type == MessageTypes.FormatDocumentRequest)
                    {
                        BinaryMessageSerializer.ParseFormatDocumentRequest(payload, out int docId, out string filePath, out string content);
                        SpanCoderDiagnostics.LogInformation($"[PrettierPlugin] Format request for: {filePath} (doc {docId})");

                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                string formatted = await FormatContentAsync(filePath, content);
                                
                                int respSizeNeeded = BinaryMessageSerializer.HeaderSize + sizeof(int) + formatted.Length * sizeof(char);
                                byte[] respBuffer = new byte[respSizeNeeded];
                                int respLen = BinaryMessageSerializer.WriteFormatDocumentResponse(respBuffer, docId, formatted);

                                await SendMessageAsync(stream, respBuffer, respLen, cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                            }
                            catch (Exception ex)
                            {
                                SpanCoderDiagnostics.LogError($"[PrettierPlugin] Error processing format request: {ex.Message}");
                            }
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[PrettierPlugin] Error: {ex.Message}");
            }
            finally
            {
                stream?.Dispose();
                client?.Dispose();
            }
        }

        internal static ProcessStartInfo BuildPrettierProcessStartInfo(string filePath)
        {
            string? resolvedPrettierScript = ResolvePrettierScriptPath(filePath);
            var psi = new ProcessStartInfo
            {
                FileName = resolvedPrettierScript != null ? "node" : "npx",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (resolvedPrettierScript != null)
            {
                psi.ArgumentList.Add(resolvedPrettierScript);
            }
            else
            {
                if (OperatingSystem.IsWindows())
                {
                    // Never invoke npx.cmd (implicit cmd.exe /c batch injection risk, CVE-2024-24576).
                    // Require node + local prettier script on Windows.
                    psi.FileName = "node";
                    psi.ArgumentList.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "node_modules", "prettier", "bin", "prettier.cjs"));
                }
                else
                {
                    psi.ArgumentList.Add("--no-install");
                    psi.ArgumentList.Add("prettier");
                }
            }
            psi.ArgumentList.Add("--stdin-filepath");
            psi.ArgumentList.Add(filePath);
            return psi;
        }

        private static string? ResolvePrettierScriptPath(string filePath)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                string cjsCandidate = Path.Combine(dir, "node_modules", "prettier", "bin", "prettier.cjs");
                if (File.Exists(cjsCandidate)) return cjsCandidate;
                string legacyCandidate = Path.Combine(dir, "node_modules", "prettier", "bin-prettier.js");
                if (File.Exists(legacyCandidate)) return legacyCandidate;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        private static async Task<string> FormatContentAsync(string filePath, string content)
        {
            try
            {
                var psi = BuildPrettierProcessStartInfo(filePath);
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

                using (var proc = Process.Start(psi))
                {
                    if (proc != null)
                    {
                        Task writeTask = Task.Run(async () =>
                        {
                            try
                            {
                                using var writer = proc.StandardInput;
                                await writer.WriteAsync(content.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                                await writer.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                            }
                            catch (IOException)
                            {
                                // Process exited early before reading all stdin.
                            }
                        }, timeoutCts.Token);

                        var outputTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                        var errorTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

                        try
                        {
                            await Task.WhenAll(writeTask, outputTask, errorTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                            throw;
                        }

                        string output = await outputTask.ConfigureAwait(false);
                        string error = await errorTask.ConfigureAwait(false);

                        if (proc.ExitCode == 0 && !string.IsNullOrEmpty(output))
                        {
                            return output;
                        }
                        else
                        {
                            SpanCoderDiagnostics.LogWarning($"[PrettierPlugin] Prettier process failed (ExitCode: {proc.ExitCode}). Error: {error}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogWarning($"[PrettierPlugin] Prettier execution failed: {ex.Message}. Falling back to mock.");
            }

            return FormatFallback(filePath, content);
        }

        internal static string FormatFallback(string filePath, string content)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext == ".json")
            {
                try
                {
                    using var doc = JsonDocument.Parse(content);
                    using var ms = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                    {
                        doc.WriteTo(writer);
                    }
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
                catch (JsonException ex)
                {
                    SpanCoderDiagnostics.LogWarning($"[PrettierPlugin] Invalid JSON fallback for '{filePath}': {ex.Message}");
                }
            }
            else if (ext == ".js" || ext == ".css")
            {
                return FormatMockJs(content);
            }

            return content;
        }

        internal static string FormatMockJs(string code)
        {
            var lines = code.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            int indentLevel = 0;
            var result = new System.Collections.Generic.List<string>();
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("}"))
                {
                    indentLevel = Math.Max(0, indentLevel - 1);
                }
                string indent = new string(' ', indentLevel * 4);
                result.Add(trimmed.Length > 0 ? indent + trimmed : "");
                if (trimmed.EndsWith("{"))
                {
                    indentLevel++;
                }
            }
            return string.Join(Environment.NewLine, result);
        }

        private static async Task SendMessageAsync(NetworkStream stream, byte[] buffer, int length, CancellationToken cancellationToken = default)
        {
            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await stream.WriteAsync(buffer.AsMemory(0, length), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private static async Task<int> ReadExactlyAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken = default)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(offset + totalRead, count - totalRead), cancellationToken);
                if (read <= 0) return totalRead;
                totalRead += read;
            }
            return totalRead;
        }
    }
}
