using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Extensions.HtmlPreview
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

        private const string StrictPreviewCsp =
            "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; base-uri 'none'; form-action 'none';\" />";

        internal static string GetPreviewContent(string activeContent)
        {
            if (string.IsNullOrEmpty(activeContent))
            {
                return StrictPreviewCsp + "<h1>No active document</h1><p>Open an HTML file to preview it.</p>";
            }

            string sanitized = System.Text.RegularExpressions.Regex.Replace(
                activeContent,
                @"<script\b[^>]*>.*?</script>",
                "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline,
                TimeSpan.FromSeconds(1));
            sanitized = System.Text.RegularExpressions.Regex.Replace(
                sanitized,
                @"<script\b[^>]*/?>|</script>",
                "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
            sanitized = System.Text.RegularExpressions.Regex.Replace(
                sanitized,
                @"<(?:iframe|object|embed|meta\s+http-equiv\s*=\s*[""']?refresh)\b[^>]*>",
                "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
            sanitized = System.Text.RegularExpressions.Regex.Replace(
                sanitized,
                @"\s+on[a-z0-9_-]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
                "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
            sanitized = System.Text.RegularExpressions.Regex.Replace(
                sanitized,
                @"(href|src|action|formaction)\s*=\s*(?:""\s*(?:javascript|vbscript):[^""]*""|'\s*(?:javascript|vbscript):[^']*'|(?:javascript|vbscript):[^\s>]+)",
                "$1=\"#\"",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));

            return StrictPreviewCsp + "\n" + sanitized;
        }

        internal static async Task RunAsync(int port, string manifestPath, CancellationToken cancellationToken = default)
        {
            SpanCoderDiagnostics.LogInformation($"[HtmlPreviewPlugin] Connecting to port {port}...");

            TcpClient? client = null;
            NetworkStream? stream = null;
            try
            {
                client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port, cancellationToken);
                stream = client.GetStream();

                if (!File.Exists(manifestPath))
                {
                    SpanCoderDiagnostics.LogError($"[HtmlPreviewPlugin] Manifest not found at {manifestPath}");
                    return;
                }

                string token = Environment.GetEnvironmentVariable("SPANCODER_EXT_TOKEN") ?? "";
                string manifestJson = File.ReadAllText(manifestPath);
                byte[] jsonBytes = Encoding.UTF8.GetBytes(manifestJson);
                byte[] buffer = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) + token.Length * sizeof(char) + sizeof(int) + jsonBytes.Length];
                int len = BinaryMessageSerializer.WriteRegisterExtension(buffer, token, jsonBytes);

                SpanCoderDiagnostics.LogInformation("[HtmlPreviewPlugin] Registering extension...");
                await SendMessageAsync(stream, buffer, len, cancellationToken);

                byte[] headerBuffer = new byte[BinaryMessageSerializer.HeaderSize];
                while (client.Connected && !cancellationToken.IsCancellationRequested)
                {
                    int readBytes = await ReadExactlyAsync(stream, headerBuffer, 0, headerBuffer.Length, cancellationToken);
                    if (readBytes <= 0) break;

                    if (!BinaryMessageSerializer.TryParseHeader(headerBuffer, out var header) || !IsValidFrameLength(header.Length))
                    {
                        SpanCoderDiagnostics.LogWarning($"[HtmlPreviewPlugin] Rejected invalid frame length: {header.Length}");
                        break;
                    }

                    byte[] payload = new byte[header.Length];
                    Array.Copy(headerBuffer, 0, payload, 0, headerBuffer.Length);
                    if (header.Length > headerBuffer.Length)
                    {
                        int bodyBytes = await ReadExactlyAsync(stream, payload, headerBuffer.Length, header.Length - headerBuffer.Length, cancellationToken);
                        if (bodyBytes < header.Length - headerBuffer.Length) break;
                    }

                    if (header.Type == MessageTypes.ExecuteExtensionCommandWithContext)
                    {
                        BinaryMessageSerializer.ParseExecuteExtensionCommandWithContext(payload, out string commandId, out string activeFilePath, out string activeContent);
                        SpanCoderDiagnostics.LogInformation($"[HtmlPreviewPlugin] Received command: {commandId} for path {activeFilePath}");

                        if (commandId == "html-preview.show")
                        {
                            string content = GetPreviewContent(activeContent);

                            // Send panel content update
                            int updateSize = BinaryMessageSerializer.HeaderSize + 8 + "html-preview-panel".Length * sizeof(char) + content.Length * sizeof(char);
                            byte[] updateBuf = new byte[updateSize];
                            int written = BinaryMessageSerializer.WriteUpdateExtensionPanel(updateBuf, "html-preview-panel", content);

                            await SendMessageAsync(stream, updateBuf, written, cancellationToken);
                        }
                    }
                    else if (header.Type == MessageTypes.ExtensionSettingChanged)
                    {
                        BinaryMessageSerializer.ParseExtensionSettingChanged(payload, out string settingId, out string value);
                        SpanCoderDiagnostics.LogInformation($"[HtmlPreviewPlugin] Setting changed: {settingId} = {value}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[HtmlPreviewPlugin] Error: {ex.Message}");
            }
            finally
            {
                stream?.Dispose();
                client?.Dispose();
            }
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
