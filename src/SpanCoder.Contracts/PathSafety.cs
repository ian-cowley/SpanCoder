using System;
using System.Collections.Generic;
using System.IO;

namespace SpanCoder.Contracts
{
    /// <summary>
    /// Canonical, symlink-aware path containment helpers shared by App, Engine, and Shell.
    /// </summary>
    public static class PathSafety
    {
        private const int MaxLinkHops = 64;

        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private static string NormalizeExtendedPrefix(string fullPath)
        {
            if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + fullPath.Substring(@"\\?\UNC\".Length);
            if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
                return fullPath.Substring(@"\\?\".Length);
            return fullPath;
        }

        /// <summary>
        /// Resolves a path root-down, following every symlink / junction / reparse point.
        /// Non-existent trailing segments are appended verbatim.
        /// </summary>
        public static string ResolveCanonicalPath(string path)
        {
            string fullPath = NormalizeExtendedPrefix(Path.GetFullPath(path));
            int hopCount = 0;

            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                return fullPath;

            var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            var remaining = new Queue<string>(fullPath.Substring(root.Length).Split(separators, StringSplitOptions.RemoveEmptyEntries));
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

                if ((attrs & FileAttributes.ReparsePoint) == 0)
                    continue;

                FileSystemInfo? target = (attrs & FileAttributes.Directory) != 0
                    ? new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)
                    : new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);

                if (target == null)
                    continue;

                if (++hopCount > MaxLinkHops)
                    throw new UnauthorizedAccessException($"Symbolic link depth exceeded {MaxLinkHops} hops for '{fullPath}'.");

                string targetFull = NormalizeExtendedPrefix(Path.GetFullPath(target.FullName));
                string? targetRoot = Path.GetPathRoot(targetFull);
                if (string.IsNullOrEmpty(targetRoot))
                    throw new UnauthorizedAccessException($"Invalid link target '{targetFull}' for '{fullPath}'.");

                var next = new Queue<string>(targetFull.Substring(targetRoot.Length).Split(separators, StringSplitOptions.RemoveEmptyEntries));
                while (remaining.Count > 0)
                {
                    next.Enqueue(remaining.Dequeue());
                }
                current = targetRoot;
                remaining = next;
            }

            return NormalizeExtendedPrefix(Path.GetFullPath(current));
        }

        /// <summary>True when <paramref name="canonicalPath"/> equals or is below <paramref name="canonicalRoot"/>.</summary>
        public static bool IsWithin(string canonicalRoot, string canonicalPath)
        {
            string root = Path.TrimEndingDirectorySeparator(canonicalRoot);
            string candidate = Path.TrimEndingDirectorySeparator(canonicalPath);
            return candidate.Equals(root, PathComparison) ||
                   candidate.StartsWith(root + Path.DirectorySeparatorChar, PathComparison);
        }

        /// <summary>
        /// Resolves a relative user path under <paramref name="baseDir"/>, rejecting rooted paths,
        /// <c>..</c> escapes, NUL characters and symlinks that leave the base directory.
        /// The result is strictly below the base directory (never the base itself).
        /// </summary>
        public static bool TryResolveContained(string baseDir, string userPath, out string fullPath)
        {
            fullPath = "";
            if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(userPath))
                return false;
            if (Path.IsPathRooted(userPath) || userPath.Contains('\0'))
                return false;

            try
            {
                string canonicalBase = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(baseDir));
                string combined = Path.GetFullPath(Path.Combine(canonicalBase, userPath));
                string canonicalCandidate = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(combined));
                if (!canonicalCandidate.StartsWith(canonicalBase + Path.DirectorySeparatorChar, PathComparison))
                    return false;
                fullPath = canonicalCandidate;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        /// <summary>True when an absolute path canonically resolves inside <paramref name="canonicalRoot"/>.</summary>
        public static bool IsPathInsideRoot(string root, string absolutePath)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(absolutePath) || absolutePath.Contains('\0'))
                return false;
            try
            {
                string canonicalRoot = ResolveCanonicalPath(root);
                string canonicalPath = ResolveCanonicalPath(absolutePath);
                return IsWithin(canonicalRoot, canonicalPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
    }
}
