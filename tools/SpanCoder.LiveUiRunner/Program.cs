using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows.Automation;

namespace SpanCoder.LiveUiRunner
{
    internal static class Program
    {
        private sealed record RunReport(
            int Total,
            int Passed,
            int Failed,
            string AppPath,
            string WorkspacePath,
            IReadOnlyList<TestScenarioResult> Scenarios);

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                LiveUiContext.SetProcessDpiAwarenessContext(LiveUiContext.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            }
            catch
            {
                // Older OS fallback
            }

            string? appPath = null;
            string? outDir = null;
            string? workspaceArg = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--app" && i + 1 < args.Length)
                {
                    appPath = args[++i];
                }
                else if (args[i] == "--out" && i + 1 < args.Length)
                {
                    outDir = args[++i];
                }
                else if (args[i] == "--workspace" && i + 1 < args.Length)
                {
                    workspaceArg = args[++i];
                }
            }

            if (string.IsNullOrWhiteSpace(appPath) || string.IsNullOrWhiteSpace(outDir))
            {
                Console.Error.WriteLine("Usage: SpanCoder.LiveUiRunner --app <path-to-SpanCoder.App.exe> --out <output-dir> [--workspace <dir>]");
                return 2;
            }

            appPath = Path.GetFullPath(appPath);
            outDir = Path.GetFullPath(outDir);
            Directory.CreateDirectory(outDir);

            if (!File.Exists(appPath))
            {
                Console.Error.WriteLine($"App executable not found: {appPath}");
                return 2;
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), $"spancoder_live_ui_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);

            bool createdTempWorkspace = string.IsNullOrWhiteSpace(workspaceArg);
            string workspaceDir = createdTempWorkspace
                ? Path.Combine(tempRoot, "workspace")
                : Path.GetFullPath(workspaceArg!);

            if (createdTempWorkspace)
            {
                Directory.CreateDirectory(workspaceDir);
                File.WriteAllText(Path.Combine(workspaceDir, "Program.cs"),
                    "using System;\n\nnamespace LiveTestApp\n{\n    public static class Program\n    {\n        public static void Main(string[] args)\n        {\n            Console.WriteLine(\"Hello SpanCoder Live UI\");\n            Console.WriteLine(\"Second line\");\n        }\n    }\n}\n");
                File.WriteAllText(Path.Combine(workspaceDir, "utils.py"),
                    "def greet(name):\n    return f\"Hello, {name}\"\n");
                File.WriteAllText(Path.Combine(workspaceDir, "notes.md"),
                    "# Sample Workspace\n\nLive UI verification notes.\n");

                string subDir = Path.Combine(workspaceDir, "sub");
                Directory.CreateDirectory(subDir);
                File.WriteAllText(Path.Combine(subDir, "helper.cs"),
                    "namespace LiveTestApp.Sub\n{\n    public static class Helper\n    {\n        public static int Add(int a, int b) => a + b;\n    }\n}\n");
            }

            string settingsPath = Path.Combine(tempRoot, "settings.json");
            string keybindingsPath = Path.Combine(tempRoot, "keybindings.json");

            var preExistingEnginePids = Process.GetProcessesByName("SpanCoder.Engine")
                .Select(p => p.Id)
                .ToHashSet();

            Process? appProc = null;
            LiveUiContext? ctx = null;
            var fallbackResults = new List<TestScenarioResult>();

            try
            {
                int currentSession = Process.GetCurrentProcess().SessionId;
                bool isDesktopLocked = Process.GetProcessesByName("LogonUI").Any(p =>
                {
                    try { return p.SessionId == currentSession; }
                    catch { return false; }
                });
                if (isDesktopLocked)
                {
                    throw new InvalidOperationException(
                        "Desktop is locked (LogonUI.exe active in current session); unlock beast before running SendInput desktop tests.");
                }

                var psi = new ProcessStartInfo
                {
                    FileName = appPath,
                    WorkingDirectory = Path.GetDirectoryName(appPath) ?? workspaceDir,
                    UseShellExecute = false
                };
                psi.Environment["SPANCODER_DEFAULT_WORKSPACE"] = workspaceDir;
                psi.Environment["SPANCODER_SETTINGS_PATH"] = settingsPath;
                psi.Environment["SPANCODER_KEYBINDINGS_PATH"] = keybindingsPath;

                appProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start SpanCoder.App.exe");

                var mainWindow = WaitForMainWindow(appProc.Id, 20000);
                IntPtr mainHwnd = new IntPtr(mainWindow.Current.NativeWindowHandle);
                if (mainHwnd == IntPtr.Zero)
                {
                    throw new InvalidOperationException("MainWindowHandle is zero.");
                }

                ctx = new LiveUiContext(appProc, mainWindow, mainHwnd, outDir, workspaceDir, appPath, preExistingEnginePids);
                ctx.FocusMainWindow();
                ctx.Sleep(600);

                ShellChromeLiveTests.RunAll(ctx);
                EditorAndTabsLiveTests.RunAll(ctx);
                PanelsAndToolsLiveTests.RunAll(ctx);
                DialogsAndFormsLiveTests.RunAll(ctx);
            }
            catch (Exception ex)
            {
                fallbackResults.Add(new TestScenarioResult("RunnerFatal", false, 0, -1, null, ex.Message));
                Console.Error.WriteLine($"[FATAL] {ex}");
            }
            finally
            {
                try
                {
                    if (appProc != null && !appProc.HasExited)
                    {
                        appProc.Kill(entireProcessTree: true);
                        appProc.WaitForExit(2000);
                    }
                }
                catch
                {
                }

                try
                {
                    foreach (var p in Process.GetProcessesByName("SpanCoder.Engine"))
                    {
                        if (!preExistingEnginePids.Contains(p.Id) && !p.HasExited)
                        {
                            p.Kill();
                        }
                    }
                }
                catch
                {
                }

                try
                {
                    if (Directory.Exists(tempRoot))
                    {
                        Directory.Delete(tempRoot, recursive: true);
                    }
                }
                catch
                {
                }

                var finalResults = ctx != null ? ctx.Results.Concat(fallbackResults).ToList() : fallbackResults;
                int passed = finalResults.Count(r => r.Passed);
                int failed = finalResults.Count(r => !r.Passed);
                var report = new RunReport(finalResults.Count, passed, failed, appPath, workspaceDir, finalResults);
                string reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(Path.Combine(outDir, "win_live_ui_report.json"), reportJson);
                File.WriteAllText(Path.Combine(outDir, "DONE.marker"), $"{passed}/{finalResults.Count} passed\n");
            }

            if (ctx == null || fallbackResults.Count > 0) return 1;
            return ctx.Results.Count >= 56 && ctx.Results.All(r => r.Passed) ? 0 : 1;
        }

        internal static AutomationElement WaitForMainWindow(int pid, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var windows = AutomationElement.RootElement.FindAll(
                        TreeScope.Children,
                        new PropertyCondition(AutomationElement.ProcessIdProperty, pid));

                    foreach (AutomationElement w in windows)
                    {
                        if (w.Current.NativeWindowHandle != 0 &&
                            w.Current.BoundingRectangle.Width >= 400 &&
                            w.Current.BoundingRectangle.Height >= 300)
                        {
                            return w;
                        }
                    }
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(150);
            }
            throw new TimeoutException($"Timed out waiting for SpanCoder main window (pid={pid}).");
        }
    }
}
