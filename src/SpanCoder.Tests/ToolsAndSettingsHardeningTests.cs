using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using SpanCoder.Contracts;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class ToolsAndSettingsHardeningTests
    {
        private static string CreateTempDir(string prefix)
        {
            string path = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteTempDirSafe(string? path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            try
            {
                foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        private static async Task<(bool Available, string StdOut)> RunGitRawAsync(string workingDir, params string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "git",
                    WorkingDirectory = workingDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (string a in args) psi.ArgumentList.Add(a);

                using var proc = Process.Start(psi);
                if (proc == null) return (false, "");
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                await Task.WhenAll(stdoutTask, stderrTask);
                await proc.WaitForExitAsync();
                return (proc.ExitCode == 0, await stdoutTask);
            }
            catch
            {
                return (false, "");
            }
        }

        [Fact]
        public void SettingsManager_GetGeneric_ParsesDecimalsUnderCommaDecimalCultures()
        {
            const string prefix = "hardeninglocale";
            const string key = "hardeninglocale.scale";
            CultureInfo prevCulture = CultureInfo.CurrentCulture;
            CultureInfo prevUiCulture = CultureInfo.CurrentUICulture;

            try
            {
                SettingsManager.RegisterExtensionSetting(new SettingDescriptor(key, "Scale", "double", "1.0"));
                SettingsManager.Set(key, "14.5");

                foreach (string cultureName in new[] { "fr-FR", "de-DE", "en-US" })
                {
                    var culture = new CultureInfo(cultureName);
                    CultureInfo.CurrentCulture = culture;
                    CultureInfo.CurrentUICulture = culture;

                    Assert.Equal(14.5, SettingsManager.Get(key, 0.0));
                    Assert.Equal(14.5f, SettingsManager.Get(key, 0.0f));
                    Assert.Equal(14.5m, SettingsManager.Get(key, 0.0m));
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = prevCulture;
                CultureInfo.CurrentUICulture = prevUiCulture;
                SettingsManager.UnregisterExtensionSettings(prefix);
            }
        }

        [Theory]
        [InlineData("main", true)]
        [InlineData("feature/safe-branch_1.0", true)]
        [InlineData("-evil", false)]
        [InlineData("--upload-pack=calc", false)]
        [InlineData("", false)]
        [InlineData("   ", false)]
        [InlineData("bad branch", false)]
        [InlineData("feat..other", false)]
        [InlineData("branch.lock", false)]
        public void GitVersionProvider_IsSafeBranchName_ValidatesStrictly(string branchName, bool expected)
        {
            Assert.Equal(expected, GitVersionProvider.IsSafeBranchName(branchName));
        }

        [Fact]
        public async Task GitVersionProvider_ArgumentListSafety_DashFilesSpecialCommitsAndBranchValidation()
        {
            string repoDir = CreateTempDir("SpanCoder_GitArgsSafety");
            try
            {
                var (initOk, _) = await RunGitRawAsync(repoDir, "init");
                if (!initOk) return;

                await RunGitRawAsync(repoDir, "config", "user.email", "test@spancoder.local");
                await RunGitRawAsync(repoDir, "config", "user.name", "SpanCoder Hardening");

                string dashFile = "-dash & 'quote' file.txt";
                File.WriteAllText(Path.Combine(repoDir, dashFile), "line1\n");

                var provider = new GitVersionProvider();
                provider.SetWorkingDirectory(repoDir);

                // Must reject flag-injection branch names before invoking git
                var (badCreateOk, badCreateErr) = await provider.CreateAndCheckoutBranchWithResultAsync("--orphan=pwn");
                Assert.False(badCreateOk);
                Assert.False(string.IsNullOrWhiteSpace(badCreateErr));
                Assert.False(await provider.CheckoutBranchAsync("--upload-pack=evil"));

                // Staging/unstaging a file starting with '-' and containing '&' and quotes works safely via ArgumentList + '--'
                var (stageOk, stageErr) = await provider.StageFileWithResultAsync(dashFile);
                Assert.True(stageOk, $"Stage failed: {stageErr}");

                var (unstageOk, unstageErr) = await provider.UnstageFileWithResultAsync(dashFile);
                Assert.True(unstageOk, $"Unstage failed: {unstageErr}");

                await provider.StageFileWithResultAsync(dashFile);
                string trickyMsg = "fix \"quotes\" & trailing \\ backslash";
                var (commitOk, commitErr) = await provider.CommitWithResultAsync(trickyMsg);
                Assert.True(commitOk, $"Commit failed: {commitErr}");

                var (logOk, logBody) = await RunGitRawAsync(repoDir, "log", "-1", "--pretty=%B");
                Assert.True(logOk);
                Assert.Equal(trickyMsg, logBody.Trim());

                string baseBranch = await provider.GetCurrentBranchAsync();
                Assert.False(string.IsNullOrWhiteSpace(baseBranch));

                var (branchCreateOk, branchCreateErr) = await provider.CreateAndCheckoutBranchWithResultAsync("feature/arg-safe");
                Assert.True(branchCreateOk, $"Create branch failed: {branchCreateErr}");
                Assert.Equal("feature/arg-safe", await provider.GetCurrentBranchAsync());

                var (checkoutOk, checkoutErr) = await provider.CheckoutBranchWithResultAsync(baseBranch);
                Assert.True(checkoutOk, $"Checkout back failed: {checkoutErr}");
                Assert.Equal(baseBranch, await provider.GetCurrentBranchAsync());
            }
            finally
            {
                DeleteTempDirSafe(repoDir);
            }
        }

        [Fact]
        public async Task GitVersionProvider_BackgroundBlameQueries_DoNotOverwriteLastCommandStatus()
        {
            string repoDir = CreateTempDir("SpanCoder_GitStatusIsolation");
            try
            {
                var (initOk, _) = await RunGitRawAsync(repoDir, "init");
                if (!initOk) return;

                await RunGitRawAsync(repoDir, "config", "user.email", "test@spancoder.local");
                await RunGitRawAsync(repoDir, "config", "user.name", "SpanCoder Hardening");

                string mainFile = Path.Combine(repoDir, "main.txt");
                File.WriteAllText(mainFile, "alpha\nbeta\n");

                var provider = new GitVersionProvider();
                provider.SetWorkingDirectory(repoDir);
                await provider.StageAllWithResultAsync();
                await provider.CommitWithResultAsync("initial commit");

                // Trigger a real user command failure (pull without remote)
                var (pullOk, pullErr) = await provider.PullWithResultAsync();
                Assert.False(pullOk);
                Assert.False(provider.LastCommandSucceeded);
                Assert.False(string.IsNullOrWhiteSpace(pullErr));

                // Successful background read-only queries must NOT clobber LastCommandSucceeded / LastError
                var bgTasks = new List<Task>();
                bgTasks.AddRange(Enumerable.Range(0, 6).Select(_ => (Task)provider.GetLineBlameAsync(mainFile, 1)));
                bgTasks.AddRange(Enumerable.Range(0, 4).Select(_ => (Task)provider.GetHeadFileContentAsync("main.txt")));
                bgTasks.Add(provider.GetCurrentBranchAsync());
                bgTasks.Add(provider.GetLocalBranchesAsync());
                await Task.WhenAll(bgTasks);

                Assert.False(provider.LastCommandSucceeded);
                Assert.Equal(pullErr, provider.LastError);

                // Conversely, a failing background blame query must NOT clobber a succeeding user command
                File.WriteAllText(mainFile, "alpha\nbeta\ngamma\n");
                var (stageOk, _) = await provider.StageAllWithResultAsync();
                Assert.True(stageOk);
                Assert.True(provider.LastCommandSucceeded);
                Assert.Null(provider.LastError);

                string? missingBlame = await provider.GetLineBlameAsync(Path.Combine(repoDir, "does-not-exist.txt"), 1);
                Assert.Null(missingBlame);
                Assert.True(provider.LastCommandSucceeded);
                Assert.Null(provider.LastError);
            }
            finally
            {
                DeleteTempDirSafe(repoDir);
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(5)]
        public void SerialReplControl_DecodeUtf8Chunk_PreservesSplitMultiByteSequences(int chunkSize)
        {
            const string original = "MicroPython REPL: café ─│┌┐ └─┘ temp=24.5°C 🚀🔥\r\n>>> ";
            byte[] utf8 = Encoding.UTF8.GetBytes(original);
            Decoder decoder = Encoding.UTF8.GetDecoder();
            var rebuilt = new StringBuilder();

            for (int offset = 0; offset < utf8.Length; offset += chunkSize)
            {
                int len = Math.Min(chunkSize, utf8.Length - offset);
                string piece = SerialReplControl.DecodeUtf8Chunk(decoder, utf8.AsSpan(offset, len), flush: false);
                rebuilt.Append(piece);
            }

            rebuilt.Append(SerialReplControl.DecodeUtf8Chunk(decoder, ReadOnlySpan<byte>.Empty, flush: true));

            string actual = rebuilt.ToString();
            Assert.DoesNotContain('\uFFFD', actual);
            Assert.Equal(original, actual);
        }

        [AvaloniaFact]
        public async Task SerialReplControl_ConcurrentDisconnectAndDispose_DoesNotThrow()
        {
            var control = new SerialReplControl();
            var disconnectMethod = typeof(SerialReplControl).GetMethod("Disconnect", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(disconnectMethod);

            await Task.WhenAll(
                Task.Run(() =>
                {
                    for (int i = 0; i < 10; i++)
                    {
                        control.Dispose();
                    }
                }),
                Task.Run(() =>
                {
                    for (int i = 0; i < 10; i++)
                    {
                        disconnectMethod!.Invoke(control, null);
                    }
                }));
        }

        [Fact]
        public async Task PtyHost_StartAndDispose_ExitsCleanlyWithoutDeadlock()
        {
            using var pty = new PtyHost();
            var exitedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var received = new StringBuilder();
            object recvLock = new();

            pty.DataReceived += (bytes, count) =>
            {
                string chunk = Encoding.UTF8.GetString(bytes, 0, count);
                lock (recvLock)
                {
                    received.Append(chunk);
                }
            };
            pty.Exited += () => exitedTcs.TrySetResult(true);

            string shell = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "cmd.exe" : "/bin/sh";
            string[] args = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? new[] { "/c", "echo spancoder_pty_ok" }
                : new[] { "-c", "echo spancoder_pty_ok" };

            bool started = pty.Start(shell, args, Path.GetTempPath(), 80, 24);
            Assert.True(started);

            Task completed = await Task.WhenAny(exitedTcs.Task, Task.Delay(5000));
            Assert.Same(exitedTcs.Task, completed);

            pty.Dispose();
            pty.Dispose(); // Idempotent double-dispose
        }

        [Fact]
        public void PtyHost_Write_ThrowsOnInvalidSliceBounds()
        {
            using var pty = new PtyHost();
            byte[] buffer = new byte[4];

            Assert.Throws<ArgumentNullException>(() => pty.Write(null!, 0, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => pty.Write(buffer, -1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => pty.Write(buffer, 5, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => pty.Write(buffer, 0, -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => pty.Write(buffer, 2, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => pty.Write(buffer, int.MaxValue, 1));

            // Valid empty slice and empty string must not throw
            pty.Write(buffer, 4, 0);
            pty.Write("");
        }

        [Fact]
        public void PtyHost_FormatPosixShellCommand_QuotesSpacesAndSingleQuotesSafely()
        {
            string formatted = PtyHost.FormatPosixShellCommand(
                "/usr/local/bin/my shell",
                new[] { "-c", "echo 'it works' && ls \"$HOME\" ; id" });

            Assert.Equal(
                "'/usr/local/bin/my shell' '-c' 'echo '\\''it works'\\'' && ls \"$HOME\" ; id'",
                formatted);
        }
    }
}
