using System;
using System.Collections.Generic;

namespace SpanCoder.Shell
{
    public enum DiffType
    {
        Unchanged,
        Added,
        Deleted
    }

    public class DiffLine
    {
        public DiffType Type { get; set; }
        public int? LeftLineNumber { get; set; }
        public string LeftText { get; set; } = "";
        public int? RightLineNumber { get; set; }
        public string RightText { get; set; } = "";
    }

    public static class DiffAlgorithm
    {
        private const long MaxDpCells = 4_000_000;

        public static List<DiffLine> ComputeDiff(string[] leftLines, string[] rightLines)
        {
            int m = leftLines.Length;
            int n = rightLines.Length;

            // Trim common prefix and suffix first to shrink the DP window on large files.
            int prefix = 0;
            while (prefix < m && prefix < n && string.Equals(leftLines[prefix], rightLines[prefix], StringComparison.Ordinal))
            {
                prefix++;
            }

            int suffix = 0;
            while (suffix < m - prefix && suffix < n - prefix &&
                   string.Equals(leftLines[m - 1 - suffix], rightLines[n - 1 - suffix], StringComparison.Ordinal))
            {
                suffix++;
            }

            int midM = m - prefix - suffix;
            int midN = n - prefix - suffix;

            var result = new List<DiffLine>(Math.Max(m, n));
            for (int i = 0; i < prefix; i++)
            {
                result.Add(new DiffLine
                {
                    Type = DiffType.Unchanged,
                    LeftLineNumber = i + 1,
                    LeftText = leftLines[i],
                    RightLineNumber = i + 1,
                    RightText = rightLines[i]
                });
            }

            if ((long)(midM + 1) * (midN + 1) > MaxDpCells)
            {
                // Bounded fallback to avoid multi-hundred-MB OOM allocations on very large diffs.
                for (int i = 0; i < midM; i++)
                {
                    result.Add(new DiffLine
                    {
                        Type = DiffType.Deleted,
                        LeftLineNumber = prefix + i + 1,
                        LeftText = leftLines[prefix + i],
                        RightLineNumber = null,
                        RightText = ""
                    });
                }
                for (int j = 0; j < midN; j++)
                {
                    result.Add(new DiffLine
                    {
                        Type = DiffType.Added,
                        LeftLineNumber = null,
                        LeftText = "",
                        RightLineNumber = prefix + j + 1,
                        RightText = rightLines[prefix + j]
                    });
                }
            }
            else
            {
                int[,] dp = new int[midM + 1, midN + 1];
                for (int i = 1; i <= midM; i++)
                {
                    for (int j = 1; j <= midN; j++)
                    {
                        if (string.Equals(leftLines[prefix + i - 1], rightLines[prefix + j - 1], StringComparison.Ordinal))
                        {
                            dp[i, j] = dp[i - 1, j - 1] + 1;
                        }
                        else
                        {
                            dp[i, j] = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                        }
                    }
                }

                var midResult = new List<DiffLine>(midM + midN);
                int x = midM, y = midN;
                while (x > 0 || y > 0)
                {
                    if (x > 0 && y > 0 && string.Equals(leftLines[prefix + x - 1], rightLines[prefix + y - 1], StringComparison.Ordinal))
                    {
                        midResult.Add(new DiffLine
                        {
                            Type = DiffType.Unchanged,
                            LeftLineNumber = prefix + x,
                            LeftText = leftLines[prefix + x - 1],
                            RightLineNumber = prefix + y,
                            RightText = rightLines[prefix + y - 1]
                        });
                        x--;
                        y--;
                    }
                    else if (y > 0 && (x == 0 || dp[x, y - 1] >= dp[x - 1, y]))
                    {
                        midResult.Add(new DiffLine
                        {
                            Type = DiffType.Added,
                            LeftLineNumber = null,
                            LeftText = "",
                            RightLineNumber = prefix + y,
                            RightText = rightLines[prefix + y - 1]
                        });
                        y--;
                    }
                    else
                    {
                        midResult.Add(new DiffLine
                        {
                            Type = DiffType.Deleted,
                            LeftLineNumber = prefix + x,
                            LeftText = leftLines[prefix + x - 1],
                            RightLineNumber = null,
                            RightText = ""
                        });
                        x--;
                    }
                }

                midResult.Reverse();
                result.AddRange(midResult);
            }

            for (int i = 0; i < suffix; i++)
            {
                int li = m - suffix + i;
                int ri = n - suffix + i;
                result.Add(new DiffLine
                {
                    Type = DiffType.Unchanged,
                    LeftLineNumber = li + 1,
                    LeftText = leftLines[li],
                    RightLineNumber = ri + 1,
                    RightText = rightLines[ri]
                });
            }

            return result;
        }
    }
}
