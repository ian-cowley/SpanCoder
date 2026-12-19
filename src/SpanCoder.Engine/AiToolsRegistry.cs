using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SpanCoder.Contracts;

namespace SpanCoder.Engine
{
    public sealed class AiToolsRegistry
    {
        private const int MaxOutputChars = 256 * 1024;
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly string[] SensitiveEnvTokens =
        {
            "KEY", "TOKEN", "SECRET", "PASSWORD", "CREDENTIAL", "PASSPHRASE",
            "AUTH", "BEARER", "COOKIE", "PRIVATE", "CERT", "DATABASE_URL",
            "CONNECTION_STRING", "SESSION", "DSN"
        };

        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        private static readonly string[] DisallowedShellConstructs =
        {
            "$(", "`", "Invoke-Expression", "Invoke-Command", "Start-Process", "&", "||", ";", "|", ">", "<", "\r", "\n", "\0"
        };

        private static readonly Regex DisallowedCmdletRegex = new(
            @"\b(iex|icm|saps|Start-Job|sajb|Invoke-Item|ii|New-Service|Register-ScheduledTask)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DisallowedEncodedFlagRegex = new(
            @"(?:^|\s)--?(?:e|ec|en(?:c(?:o(?:d(?:e(?:d(?:c(?:o(?:m(?:m(?:a(?:nd?)?)?)?)?)?)?)?)?)?)?)?)(?=\s|$|:|=)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DisallowedNestedShellRegex = new(
            @"(?:^|[\s""'/\\])(powershell(?:\.exe)?|pwsh(?:\.exe)?|cmd(?:\.exe)?|sh|bash|zsh|wsl(?:\.exe)?)(?=$|[\s""'])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly IReadOnlyList<LlmTool> CachedTools = BuildToolsDefinition();

        private string _workspaceRoot = "";
        private string _canonicalWorkspaceRoot = "";

        public string WorkspaceRoot => _workspaceRoot;

        public AiToolsRegistry(string? workspaceRoot = null)
        {
            SetWorkspaceRoot(string.IsNullOrWhiteSpace(workspaceRoot) ? Directory.GetCurrentDirectory() : workspaceRoot);
        }

        public void SetWorkspaceRoot(string workspaceRoot)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
                throw new ArgumentException("Workspace root cannot be empty.", nameof(workspaceRoot));

            string full = Path.GetFullPath(workspaceRoot);
            _workspaceRoot = full;
            _canonicalWorkspaceRoot = ResolveCanonicalPath(full);
        }

        private static List<LlmTool> BuildToolsDefinition()
        {
            return new List<LlmTool>
            {
                CreateTool("read_file", "Reads a specific line range or full content of a file in the workspace.", @"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""path"": { ""type"": ""string"", ""description"": ""Absolute path or relative path to the file."" },
                        ""startLine"": { ""type"": ""integer"", ""description"": ""1-based starting line number (optional)."" },
                        ""endLine"": { ""type"": ""integer"", ""description"": ""1-based ending line number (optional)."" }
                    },
                    ""required"": [""path""]
                }"),
                CreateTool("write_file", "Overwrites or creates a file in the workspace with new content.", @"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""path"": { ""type"": ""string"", ""description"": ""Absolute path or relative path to the file."" },
                        ""content"": { ""type"": ""string"", ""description"": ""Full contents of the file."" }
                    },
                    ""required"": [""path"", ""content""]
                }"),
                CreateTool("edit_file_replace", "Replaces a specific unique contiguous block of text in an existing file.", @"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""path"": { ""type"": ""string"", ""description"": ""Absolute path or relative path to the file."" },
                        ""target"": { ""type"": ""string"", ""description"": ""The exact text to be replaced (must match existing content exactly)."" },
                        ""replacement"": { ""type"": ""string"", ""description"": ""The replacement text."" }
                    },
                    ""required"": [""path"", ""target"", ""replacement""]
                }"),
                CreateTool("list_workspace_files", "Recursively lists all files in the workspace (excluding bin, obj, .git, and .vs folders).", @"{
                    ""type"": ""object"",
                    ""properties"": {}
                }"),
                CreateTool("search_grep", "Performs a regex text search across all workspace files.", @"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""pattern"": { ""type"": ""string"", ""description"": ""Regular expression search pattern."" }
                    },
                    ""required"": [""pattern""]
                }"),
                CreateTool("execute_terminal_command", "Executes a shell command in the project directory and returns output.", @"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""command"": { ""type"": ""string"", ""description"": ""The shell command line to run."" }
                    },
                    ""required"": [""command""]
                }"),
                CreateTool("run_build_and_test", "Compiles the solution and runs the unit/UI test suite.", @"{
                    ""type"": ""object"",
                    ""properties"": {}
                }")
            };
        }

        private static LlmTool CreateTool(string name, string description, string schemaJson)
        {
            using var doc = JsonDocument.Parse(schemaJson);
            return new LlmTool
            {
                Function = new LlmFunctionDefinition
                {
                    Name = name,
                    Description = description,
                    Parameters = doc.RootElement.Clone()
                }
            };
        }

        public static List<LlmTool> GetToolsDefinition()
        {
            return new List<LlmTool>(CachedTools);
        }

        public static Task<string> ExecuteToolAsync(string name, string argumentsJson, string? workspaceRoot, CancellationToken cancellationToken = default)
        {
            var instance = new AiToolsRegistry(workspaceRoot);
            return instance.ExecuteToolInstanceAsync(name, argumentsJson, cancellationToken);
        }

        public static Task<string> ExecuteToolAsync(string name, string argumentsJson, CancellationToken cancellationToken = default)
        {
            var instance = new AiToolsRegistry(Directory.GetCurrentDirectory());
            return instance.ExecuteToolInstanceAsync(name, argumentsJson, cancellationToken);
        }

        public async Task<string> ExecuteToolInstanceAsync(string name, string argumentsJson, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(argumentsJson);
                var root = doc.RootElement;

                return name switch
                {
                    "read_file" => ExecuteReadFile(root),
                    "write_file" => ExecuteWriteFile(root),
                    "edit_file_replace" => ExecuteEditFileReplace(root),
                    "list_workspace_files" => ExecuteListWorkspaceFiles(),
                    "search_grep" => ExecuteSearchGrep(root),
                    "execute_terminal_command" => await ExecuteTerminalCommandAsync(root, cancellationToken).ConfigureAwait(false),
                    "run_build_and_test" => await ExecuteBuildAndTestAsync(cancellationToken).ConfigureAwait(false),
                    _ => $"Error: Unknown tool name '{name}'"
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error parsing arguments: {ex.Message}";
            }
        }

        private static string NormalizeExtendedPrefix(string fullPath)
        {
            if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + fullPath.Substring(@"\\?\UNC\".Length);
            }
            if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return fullPath.Substring(@"\\?\".Length);
            }
            return fullPath;
        }

        internal static string ResolveCanonicalPath(string path)
        {
            string fullPath = NormalizeExtendedPrefix(Path.GetFullPath(path));
            const int maxLinkHops = 64;
            int hopCount = 0;

            try
            {
                string? root = Path.GetPathRoot(fullPath);
                if (string.IsNullOrEmpty(root))
                    return fullPath;

                var remaining = new Queue<string>(
                    fullPath.Substring(root.Length)
                        .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries));

                string current = root;
                while (remaining.Count > 0)
                {
                    string segment = remaining.Dequeue();
                    current = Path.Combine(current, segment);

                    FileAttributes attrs;
                    try
                    {
                        attrs = File.GetAttributes(current);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        while (remaining.Count > 0)
                        {
                            current = Path.Combine(current, remaining.Dequeue());
                        }
                        return NormalizeExtendedPrefix(Path.GetFullPath(current));
                    }

                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        FileSystemInfo? target = (attrs & FileAttributes.Directory) != 0
                            ? new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)
                            : new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);

                        if (target != null)
                        {
                            hopCount++;
                            if (hopCount > maxLinkHops)
                            {
                                throw new UnauthorizedAccessException($"Access denied: Symbolic link depth exceeded {maxLinkHops} hops for '{fullPath}'.");
                            }

                            string targetFull = NormalizeExtendedPrefix(Path.GetFullPath(target.FullName));
                            string? targetRoot = Path.GetPathRoot(targetFull);
                            if (string.IsNullOrEmpty(targetRoot))
                            {
                                throw new UnauthorizedAccessException($"Access denied: Invalid link target '{targetFull}' for '{fullPath}'.");
                            }

                            var nextQueue = new Queue<string>(
                                targetFull.Substring(targetRoot.Length)
                                    .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries));
                            while (remaining.Count > 0)
                            {
                                nextQueue.Enqueue(remaining.Dequeue());
                            }

                            current = targetRoot;
                            remaining = nextQueue;
                        }
                    }
                }

                return NormalizeExtendedPrefix(Path.GetFullPath(current));
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException)
            {
                SpanCoderDiagnostics.LogWarning($"[AiToolsRegistry] Failed resolving symlink target for '{fullPath}': {ex.Message}");
                throw new UnauthorizedAccessException($"Access denied: Failed resolving canonical path for '{fullPath}': {ex.Message}", ex);
            }
        }

        private bool IsWithinWorkspace(string canonicalPath)
        {
            string normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(canonicalPath));
            string normalizedRoot = Path.TrimEndingDirectorySeparator(_canonicalWorkspaceRoot);

            if (normalizedTarget.Equals(normalizedRoot, PathComparison))
                return true;

            string requiredPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;

            return normalizedTarget.StartsWith(requiredPrefix, PathComparison);
        }

        private bool TryGetSafeDirectoryCanonicalPath(string dirPath, out string canonicalPath)
        {
            canonicalPath = "";
            try
            {
                var info = new DirectoryInfo(dirPath);
                if (!info.Exists) return false;

                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target == null) return false;
                    canonicalPath = ResolveCanonicalPath(target.FullName);
                }
                else
                {
                    canonicalPath = ResolveCanonicalPath(info.FullName);
                }

                return IsWithinWorkspace(canonicalPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                SpanCoderDiagnostics.LogWarning($"[AiToolsRegistry] Skipping unsafe/unreadable directory '{dirPath}': {ex.Message}");
                return false;
            }
        }

        private bool IsSafeWorkspaceFile(string filePath)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) return false;

                string canonical;
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target == null) return false;
                    canonical = ResolveCanonicalPath(target.FullName);
                }
                else
                {
                    canonical = ResolveCanonicalPath(info.FullName);
                }

                return IsWithinWorkspace(canonical);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                SpanCoderDiagnostics.LogWarning($"[AiToolsRegistry] Skipping unsafe/unreadable file '{filePath}': {ex.Message}");
                return false;
            }
        }

        internal string GetFullPath(string path)
        {
            string fullPath = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(_workspaceRoot, path));

            string canonicalTarget = ResolveCanonicalPath(fullPath);

            if (!IsWithinWorkspace(canonicalTarget))
            {
                throw new UnauthorizedAccessException($"Access denied: Path '{path}' resolves to '{canonicalTarget}', which is outside the workspace root '{_canonicalWorkspaceRoot}'.");
            }

            return canonicalTarget;
        }

        private string ExecuteReadFile(JsonElement args)
        {
            if (!args.TryGetProperty("path", out var pathProp) || pathProp.GetString() is not string path)
                return "Error: Missing parameter 'path'";

            try
            {
                string fullPath = GetFullPath(path);
                if (!File.Exists(fullPath)) return $"Error: File not found at '{fullPath}'";

                if (IsBinaryFile(fullPath))
                    return $"Error: File '{path}' appears to be a binary file. Reading binary files is not supported.";

                string[] lines = File.ReadAllLines(fullPath);
                int startLine = args.TryGetProperty("startLine", out var sProp) ? sProp.GetInt32() : 1;
                int endLine = args.TryGetProperty("endLine", out var eProp) ? eProp.GetInt32() : lines.Length;

                startLine = Math.Max(1, startLine);
                endLine = Math.Min(lines.Length, endLine);

                if (startLine > endLine)
                {
                    return $"[File read successfully, but range {startLine}-{endLine} was empty. Total lines: {lines.Length}]";
                }

                var sb = new StringBuilder();
                for (int i = startLine - 1; i < endLine; i++)
                {
                    sb.AppendLine($"{i + 1}: {lines[i]}");
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                return $"Error reading file: {ex.Message}";
            }
        }

        private string ExecuteWriteFile(JsonElement args)
        {
            if (!args.TryGetProperty("path", out var pathProp) || pathProp.GetString() is not string path)
                return "Error: Missing parameter 'path'";
            if (!args.TryGetProperty("content", out var contentProp) || contentProp.GetString() is not string content)
                return "Error: Missing parameter 'content'";

            try
            {
                string fullPath = GetFullPath(path);
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(fullPath, content, Utf8NoBom);
                return $"Successfully wrote content to '{fullPath}'";
            }
            catch (Exception ex)
            {
                return $"Error writing file: {ex.Message}";
            }
        }

        private string ExecuteEditFileReplace(JsonElement args)
        {
            if (!args.TryGetProperty("path", out var pathProp) || pathProp.GetString() is not string path)
                return "Error: Missing parameter 'path'";
            if (!args.TryGetProperty("target", out var targetProp) || targetProp.GetString() is not string target)
                return "Error: Missing parameter 'target'";
            if (!args.TryGetProperty("replacement", out var replacementProp) || replacementProp.GetString() is not string replacement)
                return "Error: Missing parameter 'replacement'";

            try
            {
                string fullPath = GetFullPath(path);
                if (!File.Exists(fullPath)) return $"Error: File not found at '{fullPath}'";

                if (IsBinaryFile(fullPath))
                    return $"Error: File '{path}' appears to be a binary file. Editing binary files is not supported.";

                string content = File.ReadAllText(fullPath);

                int index = content.IndexOf(target, StringComparison.Ordinal);
                if (index == -1)
                {
                    return $"Error: Target text was not found in '{fullPath}'. Check formatting and indentation.";
                }

                int secondIndex = content.IndexOf(target, index + target.Length, StringComparison.Ordinal);
                if (secondIndex != -1)
                {
                    return $"Error: Target text matches multiple sections in '{fullPath}'. Provide a larger unique context.";
                }

                string newContent = content.Substring(0, index) + replacement + content.Substring(index + target.Length);
                File.WriteAllText(fullPath, newContent, Utf8NoBom);
                return $"Successfully edited '{fullPath}'";
            }
            catch (Exception ex)
            {
                return $"Error editing file: {ex.Message}";
            }
        }

        private string ExecuteListWorkspaceFiles()
        {
            try
            {
                var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", "bin", "obj", "nuget-local", "node_modules" };
                var visitedDirs = new HashSet<string>(PathComparer);
                var files = new List<string>();

                void Walk(string dir)
                {
                    if (!TryGetSafeDirectoryCanonicalPath(dir, out string canonicalDir) || !visitedDirs.Add(canonicalDir))
                        return;

                    foreach (var file in Directory.GetFiles(dir))
                    {
                        if (!IsSafeWorkspaceFile(file)) continue;
                        files.Add(Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/'));
                    }
                    foreach (var subDir in Directory.GetDirectories(dir))
                    {
                        var name = Path.GetFileName(subDir);
                        if (!ignoredDirs.Contains(name))
                        {
                            Walk(subDir);
                        }
                    }
                }

                Walk(_workspaceRoot);
                return string.Join("\n", files);
            }
            catch (Exception ex)
            {
                return $"Error listing files: {ex.Message}";
            }
        }

        private string ExecuteSearchGrep(JsonElement args)
        {
            if (!args.TryGetProperty("pattern", out var patProp) || patProp.GetString() is not string pattern)
                return "Error: Missing parameter 'pattern'";

            try
            {
                var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(2));
                var results = new List<string>();
                var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", "bin", "obj", "nuget-local", "node_modules" };
                var visitedDirs = new HashSet<string>(PathComparer);

                void Scan(string dir)
                {
                    if (results.Count > 100) return;
                    if (!TryGetSafeDirectoryCanonicalPath(dir, out string canonicalDir) || !visitedDirs.Add(canonicalDir))
                        return;

                    foreach (var file in Directory.GetFiles(dir))
                    {
                        if (!IsSafeWorkspaceFile(file)) continue;

                        string ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext == ".dll" || ext == ".exe" || ext == ".nupkg" || ext == ".pdb" || ext == ".png") continue;

                        try
                        {
                            string[] lines = File.ReadAllLines(file);
                            for (int i = 0; i < lines.Length; i++)
                            {
                                if (regex.IsMatch(lines[i]))
                                {
                                    string relative = Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/');
                                    results.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
                                    if (results.Count > 100) return;
                                }
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
                        {
                            SpanCoderDiagnostics.LogWarning($"[AiToolsRegistry] Skipping file '{file}' during grep: {ex.Message}");
                        }
                    }
                    foreach (var subDir in Directory.GetDirectories(dir))
                    {
                        if (results.Count > 100) return;
                        var name = Path.GetFileName(subDir);
                        if (!ignoredDirs.Contains(name))
                        {
                            Scan(subDir);
                        }
                    }
                }

                Scan(_workspaceRoot);

                if (results.Count == 0) return "No matches found.";
                if (results.Count > 100) return string.Join("\n", results.Take(100)) + "\n... (more than 100 results found, list truncated)";
                return string.Join("\n", results);
            }
            catch (Exception ex)
            {
                return $"Error running grep: {ex.Message}";
            }
        }

        internal static bool ContainsDisallowedShellConstruct(string command, out string reason)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                reason = "Command cannot be empty.";
                return true;
            }

            foreach (var token in DisallowedShellConstructs)
            {
                if (command.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Command rejected: disallowed shell metacharacter or substitution '{token}' detected.";
                    return true;
                }
            }

            var cmdletMatch = DisallowedCmdletRegex.Match(command);
            if (cmdletMatch.Success)
            {
                reason = $"Command rejected: disallowed '{cmdletMatch.Value}' invocation detected.";
                return true;
            }

            if (DisallowedEncodedFlagRegex.IsMatch(command))
            {
                reason = "Command rejected: disallowed PowerShell encoded command flag detected.";
                return true;
            }

            var shellMatch = DisallowedNestedShellRegex.Match(command);
            if (shellMatch.Success)
            {
                reason = $"Command rejected: nested shell invocation '{shellMatch.Groups[1].Value}' detected.";
                return true;
            }

            reason = "";
            return false;
        }

        private static void ScrubSensitiveEnvironmentVariables(ProcessStartInfo psi)
        {
            var keysToRemove = new List<string>();
            foreach (var key in psi.Environment.Keys)
            {
                foreach (var sensitive in SensitiveEnvTokens)
                {
                    if (key.Contains(sensitive, StringComparison.OrdinalIgnoreCase))
                    {
                        keysToRemove.Add(key);
                        break;
                    }
                }
            }

            foreach (var key in keysToRemove)
            {
                psi.Environment.Remove(key);
            }
        }

        private static void AppendCappedLine(StringBuilder sb, object sbLock, string line)
        {
            lock (sbLock)
            {
                if (sb.Length >= MaxOutputChars) return;
                int remaining = MaxOutputChars - sb.Length;
                if (line.Length + Environment.NewLine.Length <= remaining)
                {
                    sb.AppendLine(line);
                }
                else
                {
                    sb.Append(line.AsSpan(0, Math.Max(0, remaining - 16)));
                    sb.Append("...[truncated]");
                }
            }
        }

        private static void TryKillProcessTree(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
            {
            }
        }

        private async Task<string> ExecuteTerminalCommandAsync(JsonElement args, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!args.TryGetProperty("command", out var cmdProp) || cmdProp.GetString() is not string command)
                return "Error: Missing parameter 'command'";

            if (ContainsDisallowedShellConstruct(command, out string rejectReason))
                return $"Error: {rejectReason}";

            string shell = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";

            try
            {
                using var process = new Process();
                var psi = new ProcessStartInfo
                {
                    FileName = shell,
                    WorkingDirectory = _workspaceRoot,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                if (OperatingSystem.IsWindows())
                {
                    psi.ArgumentList.Add("-NoProfile");
                    psi.ArgumentList.Add("-NonInteractive");
                    psi.ArgumentList.Add("-Command");
                    psi.ArgumentList.Add(command);
                }
                else
                {
                    psi.ArgumentList.Add("-c");
                    psi.ArgumentList.Add(command);
                }

                ScrubSensitiveEnvironmentVariables(psi);
                process.StartInfo = psi;

                var sb = new StringBuilder();
                var sbLock = new object();
                process.OutputDataReceived += (s, e) => { if (e.Data != null) AppendCappedLine(sb, sbLock, e.Data); };
                process.ErrorDataReceived += (s, e) => { if (e.Data != null) AppendCappedLine(sb, sbLock, $"[Error] {e.Data}"); };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                using var cancelReg = cancellationToken.Register(() => TryKillProcessTree(process));
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));

                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryKillProcessTree(process);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    lock (sbLock)
                    {
                        return sb.ToString() + "\n[Error: Command execution timed out after 60 seconds]";
                    }
                }

                process.WaitForExit();
                lock (sbLock)
                {
                    return sb.ToString();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error executing command: {ex.Message}";
            }
        }

        private async Task<string> ExecuteBuildAndTestAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string slnxFile = Path.Combine(_workspaceRoot, "SpanCoder.slnx");
            if (!File.Exists(slnxFile))
            {
                return "Error: SpanCoder.slnx solution file not found in the workspace root.";
            }

            var sb = new StringBuilder();
            sb.AppendLine("=== Triggering Build ===");

            var buildOutput = await RunCliAsync("dotnet", new[] { "build", slnxFile }, cancellationToken).ConfigureAwait(false);
            sb.AppendLine(buildOutput);

            if (buildOutput.Contains("Build FAILED") || buildOutput.Contains("error CS"))
            {
                sb.AppendLine("=== Result: Build Failed ===");
                return sb.ToString();
            }

            sb.AppendLine("=== Triggering Tests ===");

            var testOutput = await RunCliAsync("dotnet", new[] { "test", slnxFile, "--no-build" }, cancellationToken).ConfigureAwait(false);
            sb.AppendLine(testOutput);

            return sb.ToString();
        }

        private async Task<string> RunCliAsync(string filename, string[] arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var process = new Process();
                var psi = new ProcessStartInfo
                {
                    FileName = filename,
                    WorkingDirectory = _workspaceRoot,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                foreach (var arg in arguments)
                {
                    psi.ArgumentList.Add(arg);
                }
                ScrubSensitiveEnvironmentVariables(psi);
                process.StartInfo = psi;

                var sb = new StringBuilder();
                var sbLock = new object();
                process.OutputDataReceived += (s, e) => { if (e.Data != null) AppendCappedLine(sb, sbLock, e.Data); };
                process.ErrorDataReceived += (s, e) => { if (e.Data != null) AppendCappedLine(sb, sbLock, e.Data); };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                using var cancelReg = cancellationToken.Register(() => TryKillProcessTree(process));
                try
                {
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryKillProcessTree(process);
                    throw;
                }

                process.WaitForExit();
                lock (sbLock)
                {
                    return sb.ToString();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"Error running {filename}: {ex.Message}";
            }
        }

        private static bool IsBinaryFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] buffer = new byte[8000];
                int read = stream.Read(buffer, 0, buffer.Length);
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] == 0)
                    {
                        return true;
                    }
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SpanCoderDiagnostics.LogWarning($"[AiToolsRegistry] Failed binary check for '{path}': {ex.Message}");
                return false;
            }
        }
    }
}
