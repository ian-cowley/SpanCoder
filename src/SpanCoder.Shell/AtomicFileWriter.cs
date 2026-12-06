using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SpanCoder.Shell;

/// <summary>
/// Provides crash-safe atomic file writes using a unique same-directory temporary file
/// flushed to disk and atomically moved over the destination path with UTF-8 (no BOM).
/// </summary>
public static class AtomicFileWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const int MoveRetryBudgetMs = 2000;

    public static void WriteAllText(string targetPath, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        content ??= string.Empty;

        string fullTarget = Path.GetFullPath(targetPath);
        string? directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = CreateTempPath(fullTarget);
        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                FileOptions.WriteThrough))
            using (var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 4096, leaveOpen: true))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            MoveWithSharingRetry(tempPath, fullTarget);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    public static void WriteAllLines(string targetPath, IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var sb = new StringBuilder();
        foreach (string line in lines)
        {
            sb.AppendLine(line ?? string.Empty);
        }

        WriteAllText(targetPath, sb.ToString());
    }

    public static async Task WriteAllTextAsync(string targetPath, string content, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        content ??= string.Empty;
        cancellationToken.ThrowIfCancellationRequested();

        string fullTarget = Path.GetFullPath(targetPath);
        string? directory = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = CreateTempPath(fullTarget);
        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 4096, leaveOpen: true))
            {
                await writer.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await MoveWithSharingRetryAsync(tempPath, fullTarget, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static string CreateTempPath(string fullTarget)
    {
        string dir = Path.GetDirectoryName(fullTarget) ?? ".";
        string name = Path.GetFileName(fullTarget);
        return Path.Combine(dir, $".{name}.{Guid.NewGuid():N}.tmp");
    }

    private static void MoveWithSharingRetry(string tempPath, string fullTarget)
    {
        var sw = Stopwatch.StartNew();
        var spin = new SpinWait();
        while (true)
        {
            try
            {
                File.Move(tempPath, fullTarget, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && sw.ElapsedMilliseconds < MoveRetryBudgetMs)
            {
                // Yield to concurrent NTFS readers/writers without invoking Thread.Sleep.
                Thread.Yield();
                spin.SpinOnce();
            }
        }
    }

    private static async Task MoveWithSharingRetryAsync(string tempPath, string fullTarget, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempPath, fullTarget, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && sw.ElapsedMilliseconds < MoveRetryBudgetMs)
            {
                await Task.Delay(GetRetryDelayMs(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static int GetRetryDelayMs(int attempt) => attempt switch
    {
        1 => 1,
        2 => 2,
        3 => 4,
        4 => 8,
        5 => 16,
        6 => 25,
        _ => 35
    };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of orphaned temp file.
        }
    }
}
