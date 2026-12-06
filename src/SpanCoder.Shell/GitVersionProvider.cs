using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public enum GitLineChangeType
    {
        Added,
        Modified,
        Deleted
    }

    public class GitFileStatus
    {
        public string FilePath { get; set; } = "";
        public string Status { get; set; } = ""; // "M", "A", "D", "U" (Untracked)
        public bool Staged { get; set; }
    }

    public class GitVersionProvider
    {
        public event Action<List<GitFileStatus>>? StatusChanged;
        public event Action<string, Dictionary<int, GitLineChangeType>>? LineChangesUpdated;
        public event Action<string>? BranchChanged;

        private readonly object _statusLock = new();
        private bool _lastCommandSucceeded = true;
        private string? _lastError;

        public bool LastCommandSucceeded
        {
            get { lock (_statusLock) return _lastCommandSucceeded; }
        }

        public string? LastError
        {
            get { lock (_statusLock) return _lastError; }
        }

        private string? _workingDirectory;
        private string? _activeFilePath;
        private bool _isQuerying;

        private void SetLastCommandResult(bool succeeded, string? error)
        {
            lock (_statusLock)
            {
                _lastCommandSucceeded = succeeded;
                _lastError = error;
            }
        }

        public static bool IsSafeBranchName(string? branchName)
        {
            if (string.IsNullOrWhiteSpace(branchName)) return false;
            if (branchName.StartsWith("-", StringComparison.Ordinal)) return false;
            if (branchName.StartsWith("/", StringComparison.Ordinal) || branchName.EndsWith("/", StringComparison.Ordinal)) return false;
            if (branchName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) return false;
            if (branchName.Contains("..", StringComparison.Ordinal) || branchName.Contains("@{", StringComparison.Ordinal)) return false;

            for (int i = 0; i < branchName.Length; i++)
            {
                char ch = branchName[i];
                if (ch < 0x20 || ch == 0x7f || char.IsWhiteSpace(ch)) return false;
                if (ch is '\\' or '~' or '^' or ':' or '?' or '*' or '[') return false;
            }

            return true;
        }

        public void SetWorkingDirectory(string? workingDir)
        {
            if (string.IsNullOrEmpty(workingDir)) return;

            if (File.Exists(workingDir))
            {
                _workingDirectory = Path.GetDirectoryName(workingDir);
            }
            else
            {
                _workingDirectory = workingDir;
            }
        }

        public async Task RefreshAsync(string? activeFilePath)
        {
            if (string.IsNullOrEmpty(_workingDirectory) || _isQuerying) return;
            _isQuerying = true;

            _activeFilePath = activeFilePath;

            try
            {
                // 1. Get status changes
                var changes = await QueryStatusChangesAsync();
                StatusChanged?.Invoke(changes);

                // 2. Get line diff for active file
                if (!string.IsNullOrEmpty(_activeFilePath) && File.Exists(_activeFilePath))
                {
                    var lineChanges = await QueryLineChangesAsync(_activeFilePath);
                    LineChangesUpdated?.Invoke(_activeFilePath, lineChanges);
                }

                // 3. Get current branch
                string branch = await GetCurrentBranchAsync();
                BranchChanged?.Invoke(branch);
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[GitVersionProvider] Refresh failed: {ex.Message}");
            }
            finally
            {
                _isQuerying = false;
            }
        }

        private async Task<List<GitFileStatus>> QueryStatusChangesAsync()
        {
            var changes = new List<GitFileStatus>();
            var (output, _, _, _) = await RunGitCommandDetailedAsync(updateLastStatus: true, "status", "--porcelain");

            using var reader = new StringReader(output);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (line.Length < 3) continue;

                char stagedCode = line[0];
                char unstagedCode = line[1];
                string filePath = line.Substring(3).Trim();

                // Clean up quotes around path if any
                if (filePath.StartsWith("\"") && filePath.EndsWith("\""))
                {
                    filePath = filePath.Substring(1, filePath.Length - 2);
                }

                if (stagedCode == '?' && unstagedCode == '?')
                {
                    changes.Add(new GitFileStatus { FilePath = filePath, Status = "U", Staged = false });
                }
                else
                {
                    if (stagedCode != ' ' && stagedCode != '\0')
                    {
                        changes.Add(new GitFileStatus
                        {
                            FilePath = filePath,
                            Status = MapStatusChar(stagedCode),
                            Staged = true
                        });
                    }
                    if (unstagedCode != ' ' && unstagedCode != '\0' && unstagedCode != '?')
                    {
                        changes.Add(new GitFileStatus
                        {
                            FilePath = filePath,
                            Status = MapStatusChar(unstagedCode),
                            Staged = false
                        });
                    }
                }
            }

            return changes;
        }

        private string MapStatusChar(char c)
        {
            switch (c)
            {
                case 'M': return "M";
                case 'A': return "A";
                case 'D': return "D";
                case 'R': return "R"; // Renamed
                default: return "M";
            }
        }

        private async Task<Dictionary<int, GitLineChangeType>> QueryLineChangesAsync(string filePath)
        {
            var lineChanges = new Dictionary<int, GitLineChangeType>();
            
            // Get relative path of the file
            string relativePath = filePath;
            if (!string.IsNullOrEmpty(_workingDirectory))
            {
                relativePath = Path.GetRelativePath(_workingDirectory, filePath).Replace("\\", "/");
            }

            // Run git diff HEAD -U0 (read-only background query: must not clobber user command error state)
            string output = await RunGitCommandAsync("diff", "HEAD", "-U0", "--", relativePath);

            using var reader = new StringReader(output);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (line.StartsWith("@@"))
                {
                    // Format: @@ -oldStart,oldLen +newStart,newLen @@
                    int plusIdx = line.IndexOf('+');
                    if (plusIdx != -1)
                    {
                        int endIdx = line.IndexOf("@@", plusIdx);
                        if (endIdx != -1)
                        {
                            string part = line.Substring(plusIdx + 1, endIdx - (plusIdx + 1)).Trim();
                            int comma = part.IndexOf(',');
                            int newStart = 0;
                            int newLen = 1;
                            if (comma != -1)
                            {
                                int.TryParse(part.Substring(0, comma), out newStart);
                                int.TryParse(part.Substring(comma + 1), out newLen);
                            }
                            else
                            {
                                int.TryParse(part, out newStart);
                            }

                            // Old length check
                            int minusIdx = line.IndexOf('-');
                            int oldLen = 1;
                            if (minusIdx != -1)
                            {
                                string oldPart = line.Substring(minusIdx + 1, plusIdx - (minusIdx + 1)).Trim();
                                int oldComma = oldPart.IndexOf(',');
                                if (oldComma != -1)
                                {
                                    int.TryParse(oldPart.Substring(oldComma + 1), out oldLen);
                                }
                            }

                            if (oldLen == 0)
                            {
                                for (int l = 0; l < newLen; l++)
                                    lineChanges[newStart + l] = GitLineChangeType.Added;
                            }
                            else if (newLen == 0)
                            {
                                lineChanges[newStart] = GitLineChangeType.Deleted;
                            }
                            else
                            {
                                for (int l = 0; l < newLen; l++)
                                    lineChanges[newStart + l] = GitLineChangeType.Modified;
                            }
                        }
                    }
                }
            }

            return lineChanges;
        }

        public async Task<(bool Succeeded, string? Error)> StageFileWithResultAsync(string relativePath)
        {
            var (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "add", "--", relativePath);
            return (ok, err);
        }

        public Task StageFileAsync(string relativePath) => StageFileWithResultAsync(relativePath);

        public async Task<(bool Succeeded, string? Error)> UnstageFileWithResultAsync(string relativePath)
        {
            var (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "restore", "--staged", "--", relativePath);
            if (!ok && !string.IsNullOrEmpty(_workingDirectory))
            {
                (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "rm", "--cached", "--ignore-unmatch", "--", relativePath);
            }
            return (ok, err);
        }

        public Task UnstageFileAsync(string relativePath) => UnstageFileWithResultAsync(relativePath);

        public async Task<(bool Succeeded, string? Error)> CommitWithResultAsync(string message)
        {
            var (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "commit", "-m", message);
            return (ok, err);
        }

        public Task CommitAsync(string message) => CommitWithResultAsync(message);

        public async Task<(bool Succeeded, string? Error)> PushWithResultAsync()
        {
            var (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "push");
            return (ok, err);
        }

        public Task PushAsync() => PushWithResultAsync();

        public async Task<string> GetHeadFileContentAsync(string relativePath)
        {
            if (string.IsNullOrEmpty(_workingDirectory)) return "";
            string gitPath = relativePath.Replace("\\", "/");
            return await RunGitCommandAsync("show", $"HEAD:{gitPath}");
        }

        private async Task<string> RunGitCommandAsync(params string[] args)
        {
            var (output, _, _, _) = await RunGitCommandDetailedAsync(updateLastStatus: false, args);
            return output;
        }

        private async Task<(string Output, string Error, bool Success, string? NormalizedError)> RunGitCommandDetailedAsync(
            bool updateLastStatus,
            params string[] args)
        {
            if (string.IsNullOrEmpty(_workingDirectory))
            {
                const string noDirErr = "No working directory set.";
                if (updateLastStatus) SetLastCommandResult(false, noDirErr);
                return ("", noDirErr, false, noDirErr);
            }

            try
            {
                using var process = new Process();
                process.StartInfo.FileName = "git";
                for (int i = 0; i < args.Length; i++)
                {
                    process.StartInfo.ArgumentList.Add(args[i]);
                }
                process.StartInfo.WorkingDirectory = _workingDirectory;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.CreateNoWindow = true;

                process.Start();

                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                async Task WaitIoAndExitAsync()
                {
                    await Task.WhenAll(stdoutTask, stderrTask);
                    await process.WaitForExitAsync();
                }

                var workTask = WaitIoAndExitAsync();
                if (await Task.WhenAny(workTask, Task.Delay(3000)) == workTask)
                {
                    await workTask;
                    string stdout = await stdoutTask;
                    string stderr = await stderrTask;
                    bool ok = process.ExitCode == 0;
                    string? normalizedErr = null;
                    if (!ok)
                    {
                        string msg = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
                        normalizedErr = string.IsNullOrEmpty(msg) ? $"git exited with code {process.ExitCode}" : msg;
                    }
                    if (updateLastStatus) SetLastCommandResult(ok, normalizedErr);
                    return (stdout, stderr, ok, normalizedErr);
                }
                else
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // Best-effort process kill on timeout
                    }
                    const string timeoutErr = "Git command timed out.";
                    if (updateLastStatus) SetLastCommandResult(false, timeoutErr);
                    return ("", timeoutErr, false, timeoutErr);
                }
            }
            catch (Exception ex)
            {
                if (updateLastStatus) SetLastCommandResult(false, ex.Message);
                return ("", ex.Message, false, ex.Message);
            }
        }

        public async Task<string?> GetLineBlameAsync(string filePath, int line)
        {
            if (string.IsNullOrEmpty(_workingDirectory) || line < 1) return null;

            string relativePath = filePath;
            if (File.Exists(filePath))
            {
                try
                {
                    relativePath = Path.GetRelativePath(_workingDirectory, filePath).Replace("\\", "/");
                }
                catch
                {
                    relativePath = filePath;
                }
            }

            string output = await RunGitCommandAsync("blame", "-L", $"{line},{line}", "--porcelain", "--", relativePath);
            if (string.IsNullOrEmpty(output)) return null;

            string author = "Unknown";
            string summary = "";
            long authorTime = 0;
            string shaAbbrev = "";

            using var reader = new StringReader(output);
            string? firstLine = await reader.ReadLineAsync();
            if (firstLine != null && firstLine.Length >= 8)
            {
                shaAbbrev = firstLine.Substring(0, 8);
                if (shaAbbrev.StartsWith("00000000"))
                {
                    return "You • Uncommitted changes";
                }
            }

            string? blameLine;
            while ((blameLine = await reader.ReadLineAsync()) != null)
            {
                if (blameLine.StartsWith("author "))
                {
                    author = blameLine.Substring(7).Trim();
                }
                else if (blameLine.StartsWith("author-time "))
                {
                    long.TryParse(blameLine.Substring(12).Trim(), out authorTime);
                }
                else if (blameLine.StartsWith("summary "))
                {
                    summary = blameLine.Substring(8).Trim();
                }
            }

            if (string.IsNullOrEmpty(shaAbbrev)) return null;

            string timeStr = authorTime > 0 ? GetRelativeTime(authorTime) : "";
            string timeAndAuthor = string.IsNullOrEmpty(timeStr) ? author : $"{author}, {timeStr}";
            
            return $"{shaAbbrev} ({timeAndAuthor}) • {summary}";
        }

        private string GetRelativeTime(long epochSeconds)
        {
            try
            {
                var time = DateTimeOffset.FromUnixTimeSeconds(epochSeconds).LocalDateTime;
                var span = DateTime.Now - time;
                if (span.TotalDays > 365)
                {
                    int years = (int)(span.TotalDays / 365);
                    return $"{years} year{(years > 1 ? "s" : "")} ago";
                }
                if (span.TotalDays > 30)
                {
                    int months = (int)(span.TotalDays / 30);
                    return $"{months} month{(months > 1 ? "s" : "")} ago";
                }
                if (span.TotalDays >= 1)
                {
                    int days = (int)span.TotalDays;
                    return $"{days} day{(days > 1 ? "s" : "")} ago";
                }
                if (span.TotalHours >= 1)
                {
                    int hours = (int)span.TotalHours;
                    return $"{hours} hour{(hours > 1 ? "s" : "")} ago";
                }
                if (span.TotalMinutes >= 1)
                {
                    int minutes = (int)span.TotalMinutes;
                    return $"{minutes} minute{(minutes > 1 ? "s" : "")} ago";
                }
                return "just now";
            }
            catch
            {
                return "";
            }
        }

        public async Task<string> GetCurrentBranchAsync()
        {
            if (string.IsNullOrEmpty(_workingDirectory)) return "";
            string output = await RunGitCommandAsync("rev-parse", "--abbrev-ref", "HEAD");
            return output.Trim();
        }

        public async Task<List<string>> GetLocalBranchesAsync()
        {
            var branches = new List<string>();
            if (string.IsNullOrEmpty(_workingDirectory)) return branches;

            string output = await RunGitCommandAsync("branch");
            using var reader = new StringReader(output);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                string name = line.Replace("*", "").Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    branches.Add(name);
                }
            }
            return branches;
        }

        public async Task<(bool Succeeded, string? Error)> CheckoutBranchWithResultAsync(string branchName)
        {
            if (string.IsNullOrEmpty(_workingDirectory))
            {
                const string err = "No working directory set.";
                SetLastCommandResult(false, err);
                return (false, err);
            }
            if (!IsSafeBranchName(branchName))
            {
                const string err = "Invalid branch name.";
                SetLastCommandResult(false, err);
                return (false, err);
            }
            var (_, _, ok, cmdErr) = await RunGitCommandDetailedAsync(updateLastStatus: true, "switch", "--", branchName);
            return (ok, cmdErr);
        }

        public async Task<bool> CheckoutBranchAsync(string branchName)
        {
            var (ok, _) = await CheckoutBranchWithResultAsync(branchName);
            return ok;
        }

        public async Task<(bool Succeeded, string? Error)> CreateAndCheckoutBranchWithResultAsync(string branchName)
        {
            if (string.IsNullOrEmpty(_workingDirectory))
            {
                const string err = "No working directory set.";
                SetLastCommandResult(false, err);
                return (false, err);
            }
            if (!IsSafeBranchName(branchName))
            {
                const string err = "Invalid branch name.";
                SetLastCommandResult(false, err);
                return (false, err);
            }
            var (_, _, ok, cmdErr) = await RunGitCommandDetailedAsync(updateLastStatus: true, "switch", "-c", branchName);
            return (ok, cmdErr);
        }

        public async Task<bool> CreateAndCheckoutBranchAsync(string branchName)
        {
            var (ok, _) = await CreateAndCheckoutBranchWithResultAsync(branchName);
            return ok;
        }

        public async Task<(bool Succeeded, string? Error)> PullWithResultAsync()
        {
            var (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "pull");
            return (ok, err);
        }

        public Task PullAsync() => PullWithResultAsync();

        public async Task<(bool Succeeded, string? Error)> StageAllWithResultAsync()
        {
            var (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "add", "--", ".");
            return (ok, err);
        }

        public Task StageAllAsync() => StageAllWithResultAsync();

        public async Task<(bool Succeeded, string? Error)> UnstageAllWithResultAsync()
        {
            var (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "restore", "--staged", "--", ".");
            if (!ok && !string.IsNullOrEmpty(_workingDirectory))
            {
                // Fallback for unborn HEAD (0 commits) where `git restore --staged` fails
                (_, _, ok, err) = await RunGitCommandDetailedAsync(updateLastStatus: true, "rm", "--cached", "-r", "--ignore-unmatch", "--", ".");
            }
            return (ok, err);
        }

        public Task UnstageAllAsync() => UnstageAllWithResultAsync();
    }
}
