using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Glacier.Grep;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class UiPanelsAndToolsTests
    {
        private sealed class TestEngineConnection : IEngineConnection
        {
            public List<byte[]> SentMessages { get; } = new();
            public Dictionary<int, IDocumentView> Documents { get; } = new();
            public event Action<byte[]>? MessageReceived;

            public void Send(byte[] message)
            {
                SentMessages.Add(message);
            }

            public IDocumentView? GetDocument(int documentId)
            {
                return Documents.TryGetValue(documentId, out var doc) ? doc : null;
            }

            public void RaiseMessageReceived(byte[] payload)
            {
                MessageReceived?.Invoke(payload);
            }
        }

        private static string CreateTempDirectory(string prefix)
        {
            string path = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteDirectorySafe(string? path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                return;
            }

            try
            {
                // Clear read-only attributes (e.g. .git pack/index files on Windows)
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(path, true);
            }
            catch
            {
                // Best effort temp cleanup
            }
        }

        private static Window CreateHostWindow(Control content, double width = 900, double height = 600)
        {
            var window = new Window
            {
                Width = width,
                Height = height,
                Content = content
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            return window;
        }

        private static void CloseWindowSafe(Window? window)
        {
            if (window == null) return;
            try
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            catch
            {
                // Ignore cleanup close failures
            }
        }

        private static TabItem FindTabByHeaderText(TabControl tabControl, string headerText)
        {
            foreach (var itemObj in tabControl.Items)
            {
                if (itemObj is TabItem tab)
                {
                    if (tab.Header is string s && string.Equals(s, headerText, StringComparison.OrdinalIgnoreCase))
                    {
                        return tab;
                    }
                    if (tab.Header is Panel p && p.GetLogicalDescendants().OfType<TextBlock>().Any(tb => string.Equals(tb.Text, headerText, StringComparison.OrdinalIgnoreCase)))
                    {
                        return tab;
                    }
                }
            }
            throw new Xunit.Sdk.XunitException($"TabItem '{headerText}' not found.");
        }

        private static string? GetNodeHeaderText(TreeViewItem item)
        {
            if (item.Header is Panel panel)
            {
                return panel.Children.OfType<TextBlock>().FirstOrDefault()?.Text;
            }
            if (item.Header is TextBlock tb)
            {
                return tb.Text;
            }
            return item.Header?.ToString();
        }

        private static void RaiseLeftPointerPressed(Interactive target, Visual root)
        {
            var args = new PointerPressedEventArgs(
                target,
                new Avalonia.Input.Pointer(0, PointerType.Mouse, true),
                root,
                new Point(4, 4),
                0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None);
            target.RaiseEvent(args);
        }

        private static (ShellWindow Window, string TempDir, string? OldWorkspaceEnv) CreateIsolatedShellWindow(double width = 1100, double height = 700)
        {
            string tempDir = CreateTempDirectory("SpanCoder_ShellPanelTest");
            string? oldEnv = Environment.GetEnvironmentVariable("SPANCODER_DEFAULT_WORKSPACE");
            Environment.SetEnvironmentVariable("SPANCODER_DEFAULT_WORKSPACE", tempDir);

            var window = new ShellWindow
            {
                Width = width,
                Height = height
            };
            window.InitializeLayout();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            return (window, tempDir, oldEnv);
        }

        private static void CleanupIsolatedShellWindow(ShellWindow? window, string? tempDir, string? oldWorkspaceEnv)
        {
            CloseWindowSafe(window);
            Environment.SetEnvironmentVariable("SPANCODER_DEFAULT_WORKSPACE", oldWorkspaceEnv);
            DeleteDirectorySafe(tempDir);
        }

        // =====================================================================
        // 1. SidebarFileTree Tests
        // =====================================================================

        [AvaloniaFact]
        public void SidebarFileTree_PopulatesNestedWorkspace_ExpandsCollapsesAndSkipsNoiseFolders()
        {
            string tempDir = CreateTempDirectory("SpanCoder_TreeTest");
            Window? host = null;
            try
            {
                string srcDir = Path.Combine(tempDir, "src");
                string nestedDir = Path.Combine(srcDir, "Nested");
                Directory.CreateDirectory(nestedDir);
                Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
                Directory.CreateDirectory(Path.Combine(tempDir, "bin"));
                Directory.CreateDirectory(Path.Combine(tempDir, "obj"));
                Directory.CreateDirectory(Path.Combine(tempDir, "node_modules"));

                File.WriteAllText(Path.Combine(tempDir, "README.md"), "# Test");
                File.WriteAllText(Path.Combine(tempDir, "settings.json"), "{}");
                File.WriteAllText(Path.Combine(srcDir, "App.cs"), "class App {}");
                File.WriteAllText(Path.Combine(nestedDir, "Deep.txt"), "deep");

                var tree = new SidebarFileTree();
                Assert.Equal(ScrollBarVisibility.Disabled, tree.GetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty));

                tree.SetRootPath(tempDir);
                host = CreateHostWindow(tree);

                Assert.Equal(tempDir, tree.RootPath);
                var roots = tree.ItemsSource!.Cast<TreeViewItem>().ToList();
                Assert.Single(roots);

                var rootNode = roots[0];
                Assert.True(rootNode.IsExpanded);

                var rootChildren = rootNode.ItemsSource!.Cast<TreeViewItem>().ToList();
                var childNames = rootChildren.Select(GetNodeHeaderText).ToList();

                Assert.Contains("src", childNames);
                Assert.Contains("README.md", childNames);
                Assert.Contains("settings.json", childNames);
                Assert.DoesNotContain(".git", childNames);
                Assert.DoesNotContain("bin", childNames);
                Assert.DoesNotContain("obj", childNames);
                Assert.DoesNotContain("node_modules", childNames);

                var srcNode = rootChildren.First(n => GetNodeHeaderText(n) == "src");
                Assert.False(srcNode.IsExpanded);
                // Before expanding, folder contains dummy "Loading..." placeholder
                var dummyChildren = srcNode.ItemsSource!.Cast<TreeViewItem>().ToList();
                Assert.Single(dummyChildren);
                Assert.Equal("Loading...", GetNodeHeaderText(dummyChildren[0]));

                // Expand src node -> loads real children
                srcNode.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();

                var srcChildren = srcNode.ItemsSource!.Cast<TreeViewItem>().ToList();
                var srcNames = srcChildren.Select(GetNodeHeaderText).ToList();
                Assert.Contains("Nested", srcNames);
                Assert.Contains("App.cs", srcNames);
                Assert.DoesNotContain("Loading...", srcNames);

                // Collapse src node
                srcNode.IsExpanded = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(srcNode.IsExpanded);

                // Expand nested folder
                var nestedNode = srcChildren.First(n => GetNodeHeaderText(n) == "Nested");
                nestedNode.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                var nestedNames = nestedNode.ItemsSource!.Cast<TreeViewItem>().Select(GetNodeHeaderText).ToList();
                Assert.Single(nestedNames);
                Assert.Equal("Deep.txt", nestedNames[0]);
            }
            finally
            {
                CloseWindowSafe(host);
                DeleteDirectorySafe(tempDir);
            }
        }

        [AvaloniaFact]
        public void SidebarFileTree_SelectingFileFiresFileSelected_AndClickingFolderTogglesExpand()
        {
            string tempDir = CreateTempDirectory("SpanCoder_TreeSelect");
            Window? host = null;
            try
            {
                string subDir = Path.Combine(tempDir, "FolderA");
                Directory.CreateDirectory(subDir);
                string filePath = Path.Combine(tempDir, "Program.cs");
                File.WriteAllText(filePath, "Console.WriteLine();");

                var tree = new SidebarFileTree();
                var selectedPaths = new List<string>();
                tree.FileSelected += path => selectedPaths.Add(path);

                tree.SetRootPath(tempDir);
                host = CreateHostWindow(tree, 320, 500);

                var rootNode = tree.ItemsSource!.Cast<TreeViewItem>().First();
                var children = rootNode.ItemsSource!.Cast<TreeViewItem>().ToList();
                var fileNode = children.First(n => GetNodeHeaderText(n) == "Program.cs");
                var folderNode = children.First(n => GetNodeHeaderText(n) == "FolderA");

                var fileHeader = Assert.IsAssignableFrom<DockPanel>(fileNode.Header);
                var fileLabel = fileHeader.Children.OfType<TextBlock>().First();
                RaiseLeftPointerPressed(fileLabel, tree);
                Dispatcher.UIThread.RunJobs();

                Assert.Single(selectedPaths);
                Assert.Equal(filePath, selectedPaths[0]);

                // Clicking folder header toggles IsExpanded without firing FileSelected
                Assert.False(folderNode.IsExpanded);
                var folderHeader = Assert.IsAssignableFrom<DockPanel>(folderNode.Header);
                var folderLabel = folderHeader.Children.OfType<TextBlock>().First();
                RaiseLeftPointerPressed(folderLabel, tree);
                Dispatcher.UIThread.RunJobs();

                Assert.True(folderNode.IsExpanded);
                Assert.Single(selectedPaths);

                RaiseLeftPointerPressed(folderLabel, tree);
                Dispatcher.UIThread.RunJobs();
                Assert.False(folderNode.IsExpanded);
            }
            finally
            {
                CloseWindowSafe(host);
                DeleteDirectorySafe(tempDir);
            }
        }

        [AvaloniaFact]
        public void SidebarFileTree_HandlesEmptyMissingDeepDirectories_AndRefreshWithoutDuplication()
        {
            string tempDir = CreateTempDirectory("SpanCoder_TreeEdge");
            Window? host = null;
            try
            {
                string emptyDir = Path.Combine(tempDir, "EmptyDir");
                Directory.CreateDirectory(emptyDir);

                string deepDir = tempDir;
                for (int i = 1; i <= 6; i++)
                {
                    deepDir = Path.Combine(deepDir, $"Level{i}");
                    Directory.CreateDirectory(deepDir);
                }
                string leafFile = Path.Combine(deepDir, "Leaf.txt");
                File.WriteAllText(leafFile, "leaf");

                var tree = new SidebarFileTree();
                host = CreateHostWindow(tree);

                // Missing directory should not throw and should yield 0 root items
                string missingPath = Path.Combine(tempDir, "DoesNotExist_XYZ");
                tree.SetRootPath(missingPath);
                Assert.Empty(tree.ItemsSource!.Cast<TreeViewItem>());

                // Empty path clears safely
                tree.SetRootPath("");
                Assert.Empty(tree.ItemsSource!.Cast<TreeViewItem>());

                // Populate valid workspace and verify empty folder + deep traversal
                tree.SetRootPath(tempDir);
                Dispatcher.UIThread.RunJobs();

                var root = tree.ItemsSource!.Cast<TreeViewItem>().Single();
                var emptyNode = root.ItemsSource!.Cast<TreeViewItem>().First(n => GetNodeHeaderText(n) == "EmptyDir");
                emptyNode.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(emptyNode.ItemsSource!.Cast<TreeViewItem>());

                // Traverse all 6 nested levels
                var current = root.ItemsSource!.Cast<TreeViewItem>().First(n => GetNodeHeaderText(n) == "Level1");
                for (int i = 2; i <= 6; i++)
                {
                    current.IsExpanded = true;
                    Dispatcher.UIThread.RunJobs();
                    current = current.ItemsSource!.Cast<TreeViewItem>().First(n => GetNodeHeaderText(n) == $"Level{i}");
                }
                current.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                var leafNode = current.ItemsSource!.Cast<TreeViewItem>().Single();
                Assert.Equal("Leaf.txt", GetNodeHeaderText(leafNode));
                Assert.Equal(leafFile, leafNode.Tag);

                // Refreshing same workspace multiple times must not duplicate root or child nodes
                tree.SetRootPath(tempDir);
                tree.SetRootPath(tempDir);
                Dispatcher.UIThread.RunJobs();

                var refreshedRoots = tree.ItemsSource!.Cast<TreeViewItem>().ToList();
                Assert.Single(refreshedRoots);
                var refreshedChildNames = refreshedRoots[0].ItemsSource!.Cast<TreeViewItem>().Select(GetNodeHeaderText).ToList();
                Assert.Equal(2, refreshedChildNames.Count);
                Assert.Equal(2, refreshedChildNames.Distinct().Count());
            }
            finally
            {
                CloseWindowSafe(host);
                DeleteDirectorySafe(tempDir);
            }
        }

        // =====================================================================
        // 2. Source Control (Git) Sidebar Panel Tests
        // =====================================================================

        [AvaloniaFact]
        public async Task SourceControlSidebar_ControlsEmptyCommitAndNonGitWorkspaceResilience()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            try
            {
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();

                var gitTab = FindTabByHeaderText(window._sidebarTabControl, "Source Control");
                window._sidebarTabControl.SelectedItem = gitTab;
                Dispatcher.UIThread.RunJobs();

                var gitGrid = Assert.IsType<Grid>(gitTab.Content);
                var changesList = gitGrid.Children.OfType<ListBox>().Single();
                var commitInput = gitGrid.GetLogicalDescendants().OfType<TextBox>()
                    .First(tb => tb.Watermark == "Commit message...");
                var buttons = gitGrid.GetLogicalDescendants().OfType<Button>().ToList();

                var btnPull = buttons.First(b => Equals(b.Content, "Pull"));
                var btnStageAll = buttons.First(b => Equals(b.Content, "Stage All"));
                var btnUnstageAll = buttons.First(b => Equals(b.Content, "Unstage All"));
                Assert.Same(window.BtnGitPull, btnPull);
                Assert.Same(window.BtnGitStageAll, btnStageAll);
                Assert.Same(window.BtnGitUnstageAll, btnUnstageAll);
                var btnCommit = buttons.First(b => Equals(b.Content, "Commit"));
                var btnPush = buttons.First(b => Equals(b.Content, "Push"));

                // Empty and whitespace commit message should be ignored cleanly
                commitInput.Text = "";
                btnCommit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                commitInput.Text = "   \t  ";
                btnCommit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("   \t  ", commitInput.Text);

                // Non-git workspace actions must not throw or crash
                btnStageAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                btnUnstageAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                btnPull.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                commitInput.Text = "Non-git commit test";
                btnCommit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                btnPush.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                await Task.Delay(100);
                Dispatcher.UIThread.RunJobs();

                var itemsCount = changesList.ItemsSource == null
                    ? 0
                    : changesList.ItemsSource.Cast<object>().Count();
                Assert.Equal(0, itemsCount);
            }
            finally
            {
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        [AvaloniaFact]
        public async Task SourceControlSidebar_RendersGitChangesAndHandlesRealGitRepo()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            try
            {
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();

                var gitTab = FindTabByHeaderText(window._sidebarTabControl, "Source Control");
                window._sidebarTabControl.SelectedItem = gitTab;
                var gitGrid = Assert.IsType<Grid>(gitTab.Content);
                var changesList = gitGrid.Children.OfType<ListBox>().Single();

                // Verify GitFileStatus item template renders cleanly for staged and unstaged entries
                var sampleChanges = new List<GitFileStatus>
                {
                    new GitFileStatus { FilePath = "src/NewFile.cs", Status = "A", Staged = true },
                    new GitFileStatus { FilePath = "src/Edited.cs", Status = "M", Staged = false },
                    new GitFileStatus { FilePath = "src/Removed.cs", Status = "D", Staged = false },
                    new GitFileStatus { FilePath = "notes.txt", Status = "U", Staged = false }
                };
                changesList.ItemsSource = sampleChanges;
                Dispatcher.UIThread.RunJobs();

                var renderedTexts = changesList.GetVisualDescendants().OfType<TextBlock>().Select(tb => tb.Text).ToList();
                Assert.Contains("src/NewFile.cs", renderedTexts);
                Assert.Contains("notes.txt", renderedTexts);

                // Also verify GitVersionProvider directly against a real temp git repo if git is installed
                bool gitAvailable = false;
                try
                {
                    using var initProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "git",
                        Arguments = "init",
                        WorkingDirectory = tempDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    });
                    if (initProc != null)
                    {
                        await initProc.WaitForExitAsync();
                        gitAvailable = initProc.ExitCode == 0;
                    }
                }
                catch
                {
                    gitAvailable = false;
                }

                if (gitAvailable)
                {
                    async Task<int> RunGitAsync(string args)
                    {
                        using var proc = Process.Start(new ProcessStartInfo
                        {
                            FileName = "git",
                            Arguments = args,
                            WorkingDirectory = tempDir,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        });
                        if (proc == null) return -1;
                        await proc.WaitForExitAsync();
                        return proc.ExitCode;
                    }

                    // Create initial commit because GitVersionProvider.UnstageAllAsync uses `git restore --staged .` (requires HEAD)
                    File.WriteAllText(Path.Combine(tempDir, "init.txt"), "init\n");
                    await RunGitAsync("config user.email \"test@spancoder.local\"");
                    await RunGitAsync("config user.name \"SpanCoder Test\"");
                    await RunGitAsync("add init.txt");
                    int commitExit = await RunGitAsync("commit -m \"initial\"");
                    if (commitExit == 0)
                    {
                        string tracked = Path.Combine(tempDir, "tracked.txt");
                        File.WriteAllText(tracked, "hello\n");

                        var provider = new GitVersionProvider();
                        provider.SetWorkingDirectory(tempDir);
                        List<GitFileStatus>? observed = null;
                        provider.StatusChanged += list => observed = list;

                        await provider.RefreshAsync(tracked);
                        Assert.NotNull(observed);
                        Assert.Contains(observed!, c => c.FilePath == "tracked.txt" && c.Status == "U");

                        await provider.StageAllAsync();
                        await provider.RefreshAsync(tracked);
                        Assert.Contains(observed!, c => c.FilePath == "tracked.txt" && c.Status == "A" && c.Staged);

                        await provider.UnstageAllAsync();
                        await provider.RefreshAsync(tracked);
                        Assert.Contains(observed!, c => c.FilePath == "tracked.txt" && !c.Staged);
                    }
                }
            }
            finally
            {
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        // =====================================================================
        // 3. Debug Sidebar & Toolbar Tests
        // =====================================================================

        [AvaloniaFact]
        public void DebugSidebarAndToolbar_WhenNotDebugging_ButtonsAndCommandsDoNotThrow()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            try
            {
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();

                var debugTab = FindTabByHeaderText(window._sidebarTabControl, "Debug");
                window._sidebarTabControl.SelectedItem = debugTab;
                Dispatcher.UIThread.RunJobs();

                var debugGrid = Assert.IsType<Grid>(debugTab.Content);
                var headers = debugGrid.Children.OfType<TextBlock>().Select(tb => tb.Text).ToList();
                Assert.Contains("VARIABLES", headers);
                Assert.Contains("CALL STACK", headers);
                Assert.Contains("BREAKPOINTS", headers);

                var lists = debugGrid.Children.OfType<ListBox>().ToList();
                Assert.Equal(3, lists.Count);

                // Debug toolbar is initially hidden
                Assert.NotNull(window._debugToolbar);
                Assert.False(window._debugToolbar.IsVisible);

                var toolbarButtons = window._debugToolbar.GetLogicalDescendants().OfType<Button>().ToList();
                Assert.Equal(5, toolbarButtons.Count);

                // Calling start/stop/step methods & commands when not debugging and without engine must not throw
                window.StartDebugging();
                window.StopDebugging();
                window.StepOver();
                window.StepInto();
                window.StepOut();

                ShellWindow.DebugStartCommand(window);
                ShellWindow.DebugStopCommand(window);
                ShellWindow.DebugStepOverCommand(window);
                ShellWindow.DebugStepIntoCommand(window);
                ShellWindow.DebugStepOutCommand(window);

                foreach (var btn in toolbarButtons)
                {
                    btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }

                // Also test with mock engine connected but no active document
                var mockEngine = new TestEngineConnection();
                window.ConnectEngine(mockEngine);
                window.StartDebugging();
                window.StopDebugging();
                window.StepOver();
                window.StepInto();
                window.StepOut();

                Dispatcher.UIThread.RunJobs();
                Assert.False(window._debugToolbar.IsVisible);
            }
            finally
            {
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        [AvaloniaFact]
        public void DebugSidebarAndToolbar_UpdatesBreakpointsVariablesCallStack_AndCleansUpOnStop()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            try
            {
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();
                var mockEngine = new TestEngineConnection();
                window.ConnectEngine(mockEngine);

                string csPath = Path.Combine(tempDir, "DebugTarget.cs");
                File.WriteAllText(csPath, "class DebugTarget {\n  void Run() {\n    int x = 42;\n  }\n}\n");
                var doc = new Document(10, File.ReadAllText(csPath).AsMemory(), csPath);
                mockEngine.Documents[10] = doc;
                var openDoc = new ShellWindow.OpenDocument(10, csPath, doc);
                window._activePane.OpenDocuments.Add(openDoc);
                window.SwitchToDocument(openDoc);
                Dispatcher.UIThread.RunJobs();

                var debugTab = FindTabByHeaderText(window._sidebarTabControl, "Debug");
                var debugGrid = Assert.IsType<Grid>(debugTab.Content);
                var lists = debugGrid.Children.OfType<ListBox>().ToList();
                var variablesList = lists[0];
                var callStackList = lists[1];
                var breakpointsList = lists[2];

                // Toggle breakpoints on editor canvas -> updates BREAKPOINTS ListBox
                window.ActiveCanvas.ToggleBreakpoint(3);
                window.ActiveCanvas.ToggleBreakpoint(5);
                Dispatcher.UIThread.RunJobs();

                var bpItems = breakpointsList.ItemsSource!.Cast<string>().ToList();
                Assert.Contains("Line 3", bpItems);
                Assert.Contains("Line 5", bpItems);

                // Start debugging -> shows debug toolbar, sends start + breakpoints
                window.StartDebugging();
                Dispatcher.UIThread.RunJobs();
                Assert.True(window._debugToolbar.IsVisible);
                Assert.Same(debugTab, window._sidebarTabControl.SelectedItem);
                Assert.True(mockEngine.SentMessages.Count >= 2);

                // Simulate DebugStoppedEvent and DebugStateReport from engine
                byte[] stoppedBuf = new byte[BinaryMessageSerializer.HeaderSize + 128];
                int stoppedLen = BinaryMessageSerializer.WriteDebugStoppedEvent(stoppedBuf, 10, 3, 5, "breakpoint");
                mockEngine.RaiseMessageReceived(stoppedBuf.AsSpan(0, stoppedLen).ToArray());

                var frames = new List<string> { $"Run() ({csPath}:3)" };
                var vars = new List<string> { "x = 42 (int)" };
                byte[] stateBuf = new byte[BinaryMessageSerializer.HeaderSize + 512];
                int stateLen = BinaryMessageSerializer.WriteDebugStateReport(stateBuf, 10, frames, vars);
                mockEngine.RaiseMessageReceived(stateBuf.AsSpan(0, stateLen).ToArray());

                Dispatcher.UIThread.RunJobs();

                Assert.Equal(frames, callStackList.ItemsSource!.Cast<string>().ToList());
                Assert.Equal(vars, variablesList.ItemsSource!.Cast<string>().ToList());
                Assert.Equal(3, window.ActiveCanvas.DebugActiveLine);

                // Stop debugging -> hides toolbar and clears Variables and Call Stack
                window.StopDebugging();
                Dispatcher.UIThread.RunJobs();

                Assert.False(window._debugToolbar.IsVisible);
                Assert.Null(variablesList.ItemsSource);
                Assert.Null(callStackList.ItemsSource);
                Assert.Null(window.ActiveCanvas.DebugActiveLine);
            }
            finally
            {
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        // =====================================================================
        // 4. AiChatPanel Tests
        // =====================================================================

        [AvaloniaFact]
        public void AiChatPanel_Construction_EmptyPrompt_AndNoEngineOrApiKeyRobustness()
        {
            string prevProvider = SettingsManager.Get("ai.provider");
            string prevOpenAiModel = SettingsManager.Get("ai.openai.model");
            string prevOpenAiKey = SettingsManager.Get("ai.openai.apikey");
            Window? host = null;
            try
            {
                SettingsManager.Set("ai.provider", "OpenAI");
                SettingsManager.Set("ai.openai.model", "gpt-4o");
                SettingsManager.Set("ai.openai.apikey", "");

                var panel = new AiChatPanel();
                host = CreateHostWindow(panel, 360, 600);

                // Verify settings & model controls
                Assert.NotNull(panel._providerComboBox);
                Assert.Equal(new[] { "OpenAI", "Gemini", "Ollama" }, panel._providerComboBox.ItemsSource!.Cast<string>().ToArray());
                Assert.Equal('*', panel._apiKeyTextBox.PasswordChar);
                Assert.False(panel._settingsExpander.IsExpanded);
                Assert.False(panel._yoloCheckBox.IsChecked ?? false);

                var inputBox = panel.GetLogicalDescendants().OfType<TextBox>()
                    .First(tb => tb.Watermark == "Ask AI to write code or run commands...");
                var sendBtn = panel.GetLogicalDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Send Request"));
                var stopBtn = panel.GetLogicalDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Stop Agent"));
                var statusLabel = panel.GetLogicalDescendants().OfType<TextBlock>()
                    .First(tb => tb.Text == "Idle");
                var itemsControl = panel.GetLogicalDescendants().OfType<ItemsControl>()
                    .First(ic => ic is not ComboBox);

                Assert.True(sendBtn.IsEnabled);
                Assert.False(stopBtn.IsEnabled);

                // Submitting empty / whitespace prompt via click and Enter key must be ignored
                inputBox.Text = "";
                sendBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                inputBox.Text = "   \r\n  ";
                inputBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    KeyModifiers = KeyModifiers.None
                });
                Dispatcher.UIThread.RunJobs();

                var items = itemsControl.ItemsSource!.Cast<object>().ToList();
                Assert.Empty(items);
                Assert.Equal("Idle", statusLabel.Text);

                // Submitting valid prompt with no engine connected & no API key must not crash or freeze
                inputBox.Text = "Explain this function";
                sendBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                items = itemsControl.ItemsSource!.Cast<object>().ToList();
                Assert.Single(items);
                var errMsg = Assert.IsType<ChatMessageItem>(items[0]);
                Assert.Contains("Engine is not connected", errMsg.Content);
                Assert.Equal("Idle", statusLabel.Text);
                Assert.True(sendBtn.IsEnabled);

                // Stop and ApproveTool without engine must not throw
                stopBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                panel.ApproveTool("call-0", false);
            }
            finally
            {
                CloseWindowSafe(host);
                SettingsManager.Set("ai.provider", prevProvider);
                SettingsManager.Set("ai.openai.model", prevOpenAiModel);
                SettingsManager.Set("ai.openai.apikey", prevOpenAiKey);
            }
        }

        [AvaloniaFact]
        public void AiChatPanel_SendStreamMarkdownToolApprovalAndStop_WithMockEngine()
        {
            string prevProvider = SettingsManager.Get("ai.provider");
            string prevModel = SettingsManager.Get("ai.ollama.model");
            string prevKey = SettingsManager.Get("ai.ollama.apikey");
            Window? host = null;
            try
            {
                SettingsManager.Set("ai.provider", "Ollama");
                SettingsManager.Set("ai.ollama.model", "qwen2.5-coder:7b");
                SettingsManager.Set("ai.ollama.apikey", "");

                var panel = new AiChatPanel();
                var mockEngine = new TestEngineConnection();
                panel.SetEngineConnection(mockEngine);
                host = CreateHostWindow(panel, 360, 600);

                var inputBox = panel.GetLogicalDescendants().OfType<TextBox>()
                    .First(tb => tb.Watermark == "Ask AI to write code or run commands...");
                var sendBtn = panel.GetLogicalDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Send Request"));
                var stopBtn = panel.GetLogicalDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Stop Agent"));
                var statusLabel = panel.GetLogicalDescendants().OfType<TextBlock>()
                    .First(tb => tb.Text == "Idle");
                var itemsControl = panel.GetLogicalDescendants().OfType<ItemsControl>()
                    .First(ic => ic is not ComboBox);
                var scrollViewer = panel.Children.OfType<ScrollViewer>().First();
                Assert.Equal(ScrollBarVisibility.Disabled, scrollViewer.HorizontalScrollBarVisibility);
                Assert.Equal(ScrollBarVisibility.Auto, scrollViewer.VerticalScrollBarVisibility);

                // Send prompt
                inputBox.Text = "Write a hello helper";
                sendBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("", inputBox.Text);
                Assert.Equal("Running...", statusLabel.Text);
                Assert.False(sendBtn.IsEnabled);
                Assert.True(stopBtn.IsEnabled);
                Assert.Single(mockEngine.SentMessages);

                Assert.True(BinaryMessageSerializer.TryParseHeader(mockEngine.SentMessages[0], out var reqHeader));
                Assert.Equal(MessageTypes.AiChatRequest, reqHeader.Type);
                string reqJson = BinaryMessageSerializer.ParseStringPayload(mockEngine.SentMessages[0]);
                var req = JsonSerializer.Deserialize(reqJson, LocalContractsJsonContext.Default.AiChatRequest);
                Assert.NotNull(req);
                Assert.Equal("Write a hello helper", req.Prompt);
                Assert.Equal("Ollama", req.Provider);

                // Stream safe markdown chunks (well-formed bold, italic, inline code, list, code fence)
                var chunk1 = JsonSerializer.Serialize(new AiChatResponse
                {
                    TextToken = "# Summary\n**Done** with *clean* `Span`\n- Step one\n",
                    IsDone = false
                }, LocalContractsJsonContext.Default.AiChatResponse);
                panel.HandleChatResponse(chunk1);

                var chunk2 = JsonSerializer.Serialize(new AiChatResponse
                {
                    TextToken = "```csharp\nint x = 1;\n```",
                    IsDone = true
                }, LocalContractsJsonContext.Default.AiChatResponse);
                panel.HandleChatResponse(chunk2);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("Idle", statusLabel.Text);
                Assert.True(sendBtn.IsEnabled);
                Assert.False(stopBtn.IsEnabled);

                var items = itemsControl.ItemsSource!.Cast<object>().ToList();
                Assert.Equal(2, items.Count);
                Assert.Equal("user", ((ChatMessageItem)items[0]).Role);
                var assistantMsg = Assert.IsType<ChatMessageItem>(items[1]);
                Assert.Contains("# Summary", assistantMsg.Content);
                Assert.Contains("int x = 1;", assistantMsg.Content);

                // Tool execution event pending_approval -> approve button sends AiToolApproval
                var toolPending = JsonSerializer.Serialize(new AiToolExecutionEvent
                {
                    ToolName = "execute_terminal_command",
                    Arguments = "tool-call-123",
                    Status = "pending_approval",
                    Output = "dotnet --version"
                }, LocalContractsJsonContext.Default.AiToolExecutionEvent);
                panel.HandleToolExecutionEvent(toolPending);
                Dispatcher.UIThread.RunJobs();

                var toolItem = itemsControl.ItemsSource!.Cast<object>().OfType<ToolExecutionItem>().Single();
                Assert.Equal("pending_approval", toolItem.Status);

                var approveBtn = panel.GetVisualDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Approve"));
                approveBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("running", toolItem.Status);
                Assert.Equal(2, mockEngine.SentMessages.Count);
                Assert.True(BinaryMessageSerializer.TryParseHeader(mockEngine.SentMessages[1], out var approvalHeader));
                Assert.Equal(MessageTypes.AiToolApproval, approvalHeader.Type);

                // Complete tool -> collapses output
                var toolDone = JsonSerializer.Serialize(new AiToolExecutionEvent
                {
                    ToolName = "execute_terminal_command",
                    Arguments = "tool-call-123",
                    Status = "completed",
                    Output = "10.0.100"
                }, LocalContractsJsonContext.Default.AiToolExecutionEvent);
                panel.HandleToolExecutionEvent(toolDone);
                Dispatcher.UIThread.RunJobs();
                Assert.False(toolItem.IsExpanded);

                // Start second prompt and cancel via Stop Agent
                inputBox.Text = "Second prompt";
                sendBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(stopBtn.IsEnabled);

                stopBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Idle", statusLabel.Text);
                Assert.False(stopBtn.IsEnabled);
                Assert.Contains(mockEngine.SentMessages, m =>
                    BinaryMessageSerializer.TryParseHeader(m, out var h) && h.Type == MessageTypes.AiStopCommand);
            }
            finally
            {
                CloseWindowSafe(host);
                SettingsManager.Set("ai.provider", prevProvider);
                SettingsManager.Set("ai.ollama.model", prevModel);
                SettingsManager.Set("ai.ollama.apikey", prevKey);
            }
        }

        [AvaloniaFact]
        public void ShellWindow_HasAiChatSidebarTab()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            try
            {
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();
                var aiTab = FindTabByHeaderText(window._sidebarTabControl, "AI Chat");
                Assert.IsType<AiChatPanel>(aiTab.Content);
            }
            finally
            {
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        // =====================================================================
        // 5. Bottom Panel Controls Tests
        // =====================================================================

        [AvaloniaFact]
        public void ShellWindow_BottomPanelContainsAllToolTabs()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            try
            {
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();
                Assert.IsType<TerminalControl>(FindTabByHeaderText(window._bottomTabControl, "Terminal").Content);
                Assert.IsType<OutputControl>(FindTabByHeaderText(window._bottomTabControl, "Output").Content);
                Assert.IsType<PerformanceGraphsControl>(FindTabByHeaderText(window._bottomTabControl, "Performance").Content);
                Assert.IsType<SerialReplControl>(FindTabByHeaderText(window._bottomTabControl, "Serial REPL").Content);
                Assert.IsType<FindResultsPanel>(FindTabByHeaderText(window._bottomTabControl, "Find Results").Content);
            }
            finally
            {
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        [AvaloniaFact]
        public void OutputControl_AppendSwitchDynamicChannelWordWrapAndClear()
        {
            Window? host = null;
            try
            {
                var output = new OutputControl();
                host = CreateHostWindow(output, 700, 250);

                var combo = output.GetLogicalDescendants().OfType<ComboBox>().Single();
                var clearBtn = output.GetLogicalDescendants().OfType<Button>().First(b => Equals(b.Content, "Clear Output"));
                var wrapCheck = output.GetLogicalDescendants().OfType<CheckBox>().First(c => Equals(c.Content, "Word Wrap"));
                var textBox = output.Children.OfType<TextBox>().Single();

                Assert.True(textBox.IsReadOnly);
                Assert.Equal(TextWrapping.NoWrap, textBox.TextWrapping);
                Assert.Equal(new[] { "Build", "Deploy", "General", "Tests" }, combo.ItemsSource!.Cast<string>().ToArray());

                // Append to active Build channel
                output.AppendText("Build", "Build line 1\n");
                output.AppendText("Deploy", "Deploy line 1\n");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Build line 1\n", textBox.Text);

                // Switch channel to Deploy
                output.SelectChannel("Deploy");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Deploy line 1\n", textBox.Text);

                // Append to a dynamic new channel
                output.AppendText("Diagnostics", "Diag entry\n");
                Dispatcher.UIThread.RunJobs();
                var channels = combo.ItemsSource!.Cast<string>().ToList();
                Assert.Contains("Diagnostics", channels);
                output.SelectChannel("Diagnostics");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Diag entry\n", textBox.Text);

                // Clear active channel only, leaving Build intact
                clearBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("", textBox.Text);

                output.SelectChannel("Build");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Build line 1\n", textBox.Text);

                // Toggle Word Wrap
                wrapCheck.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(TextWrapping.Wrap, textBox.TextWrapping);

                wrapCheck.IsChecked = false;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(TextWrapping.NoWrap, textBox.TextWrapping);
            }
            finally
            {
                CloseWindowSafe(host);
            }
        }

        [AvaloniaFact]
        public void FindResultsPanel_DisplayResultsClickNavigationAndClear()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            try
            {
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();
                var mockEngine = new TestEngineConnection();
                window.ConnectEngine(mockEngine);

                var findTab = FindTabByHeaderText(window._bottomTabControl, "Find Results");
                window._bottomTabControl.SelectedItem = findTab;
                var panel = Assert.IsType<FindResultsPanel>(findTab.Content);
                Dispatcher.UIThread.RunJobs();

                var summaryLabel = panel.GetLogicalDescendants().OfType<TextBlock>().First();
                var resultsStack = panel.GetLogicalDescendants().OfType<ScrollViewer>().First().Content as StackPanel;
                Assert.NotNull(resultsStack);
                Assert.Equal("No search results to display.", summaryLabel.Text);

                // Empty results
                panel.DisplayResults("MissingToken", new List<SearchResult>(), tempDir);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("0 occurrence(s) found in 0 file(s)", summaryLabel.Text);
                Assert.Single(resultsStack.Children);

                // Multiple matches across 2 files
                string fileA = Path.Combine(tempDir, "Alpha.cs");
                string fileB = Path.Combine(tempDir, "Beta.cs");
                File.WriteAllText(fileA, "line1\n// TargetMatch here\nline3\n");
                File.WriteAllText(fileB, "// TargetMatch in beta\n");

                var results = new List<SearchResult>
                {
                    new SearchResult { FilePath = "Alpha.cs", LineNumber = 2, MatchContent = "   // TargetMatch here   " },
                    new SearchResult { FilePath = "Alpha.cs", LineNumber = 3, MatchContent = "line3" },
                    new SearchResult { FilePath = "Beta.cs", LineNumber = 1, MatchContent = "// TargetMatch in beta" }
                };

                panel.DisplayResults("TargetMatch", results, tempDir);
                Dispatcher.UIThread.RunJobs();

                Assert.Contains("3 occurrence(s) found in 2 file(s)", summaryLabel.Text);
                var fileHeaders = resultsStack.Children.OfType<Border>().ToList();
                var matchRows = resultsStack.Children.OfType<Grid>().ToList();
                Assert.Equal(2, fileHeaders.Count);
                Assert.Equal(3, matchRows.Count);

                // Clicking file header triggers LoadFile
                RaiseLeftPointerPressed(fileHeaders[0], panel);
                Dispatcher.UIThread.RunJobs();
                Assert.Single(mockEngine.SentMessages);
                Assert.Equal(fileA, BinaryMessageSerializer.ParseLoadFile(mockEngine.SentMessages[0]).ToString());

                // Clicking match row triggers LoadFile for second file
                RaiseLeftPointerPressed(matchRows[2], panel);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, mockEngine.SentMessages.Count);
                Assert.Equal(fileB, BinaryMessageSerializer.ParseLoadFile(mockEngine.SentMessages[1]).ToString());

                // ClearResults resets summary and clears child list
                panel.ClearResults();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("No search results to display.", summaryLabel.Text);
                Assert.Empty(resultsStack.Children);
            }
            finally
            {
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        [AvaloniaFact]
        public async Task GitDiffControl_RendersEmptyIdenticalMixedAndLargeDiffs_AndStageUnstageSafe()
        {
            Window? host = null;
            try
            {
                var provider = new GitVersionProvider();
                int statusChangedCount = 0;
                var diffCtrl = new GitDiffControl("src/Sample.cs", provider, () => statusChangedCount++);
                host = CreateHostWindow(diffCtrl, 800, 400);

                var diffList = diffCtrl.Children.OfType<ListBox>().Single();
                var buttons = diffCtrl.GetLogicalDescendants().OfType<Button>().ToList();
                var stageBtn = buttons.First(b => Equals(b.Content, "Stage"));
                var unstageBtn = buttons.First(b => Equals(b.Content, "Unstage"));

                // 1. Empty diff
                diffCtrl.SetDiff("", "");
                Dispatcher.UIThread.RunJobs();
                var emptyLines = diffList.ItemsSource!.Cast<DiffLine>().ToList();
                Assert.Single(emptyLines);
                Assert.Equal(DiffType.Unchanged, emptyLines[0].Type);

                // 2. Identical content
                diffCtrl.SetDiff("line1\nline2\nline3", "line1\nline2\nline3");
                Dispatcher.UIThread.RunJobs();
                var identicalLines = diffList.ItemsSource!.Cast<DiffLine>().ToList();
                Assert.Equal(3, identicalLines.Count);
                Assert.All(identicalLines, l => Assert.Equal(DiffType.Unchanged, l.Type));

                // 3. Mixed diff (LF vs CRLF normalization check)
                diffCtrl.SetDiff("a\r\nb\r\nc", "a\nb-edit\nc\nd");
                Dispatcher.UIThread.RunJobs();
                var mixedLines = diffList.ItemsSource!.Cast<DiffLine>().ToList();
                Assert.Contains(mixedLines, l => l.Type == DiffType.Deleted && l.LeftText == "b");
                Assert.Contains(mixedLines, l => l.Type == DiffType.Added && l.RightText == "b-edit");
                Assert.Contains(mixedLines, l => l.Type == DiffType.Added && l.RightText == "d");

                // 4. Large diff (300 lines with periodic edits)
                var leftLarge = Enumerable.Range(1, 300).Select(i => $"row {i}").ToArray();
                var rightLarge = Enumerable.Range(1, 300).Select(i => i % 25 == 0 ? $"row {i} modified" : $"row {i}").ToArray();
                diffCtrl.SetDiff(string.Join("\n", leftLarge), string.Join("\n", rightLarge));
                Dispatcher.UIThread.RunJobs();
                var largeResult = diffList.ItemsSource!.Cast<DiffLine>().ToList();
                Assert.Equal(12, largeResult.Count(l => l.Type == DiffType.Deleted));
                Assert.Equal(12, largeResult.Count(l => l.Type == DiffType.Added));

                // Stage / Unstage buttons do not throw when git provider has no working dir
                stageBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                unstageBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(30);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, statusChangedCount);
            }
            finally
            {
                CloseWindowSafe(host);
            }
        }

        [AvaloniaFact]
        public void PerformanceGraphsControl_SmallBoundsGuard_DoesNotThrow()
        {
            Window? smallHost = null;
            PerformanceGraphsControl? perfSmall = null;
            try
            {
                perfSmall = new PerformanceGraphsControl();
                Assert.True(perfSmall.ClipToBounds);
                smallHost = CreateHostWindow(perfSmall, 60, 30);
                using var smallFrame = smallHost.CaptureRenderedFrame();
                Assert.NotNull(smallFrame);
            }
            finally
            {
                if (perfSmall != null)
                {
                    var timerField = typeof(PerformanceGraphsControl).GetField("_timer", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (timerField?.GetValue(perfSmall) is DispatcherTimer timer)
                    {
                        timer.Stop();
                    }
                }
                CloseWindowSafe(smallHost);
            }
        }

        [AvaloniaFact]
        public void PerformanceGraphsControl_UpdatesMetricsAndRendersSafely()
        {
            Window? host = null;
            PerformanceGraphsControl? perf = null;
            try
            {
                perf = new PerformanceGraphsControl();
                Assert.True(perf.ClipToBounds);
                host = CreateHostWindow(perf, 640, 220);

                var tickMethod = typeof(PerformanceGraphsControl).GetMethod("Timer_Tick", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(tickMethod);
                tickMethod.Invoke(perf, new object?[] { null, EventArgs.Empty });
                tickMethod.Invoke(perf, new object?[] { null, EventArgs.Empty });
                Dispatcher.UIThread.RunJobs();

                using var fullFrame = host.CaptureRenderedFrame();
                Assert.NotNull(fullFrame);
                Assert.True(fullFrame.PixelSize.Width >= 600);
                Assert.True(fullFrame.PixelSize.Height >= 200);
            }
            finally
            {
                if (perf != null)
                {
                    var timerField = typeof(PerformanceGraphsControl).GetField("_timer", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (timerField?.GetValue(perf) is DispatcherTimer timer)
                    {
                        timer.Stop();
                    }
                }
                CloseWindowSafe(host);
            }
        }

        [AvaloniaFact]
        public async Task SerialReplControl_InitializesWithoutBlockingAndHandlesDisconnectedState()
        {
            Window? host = null;
            try
            {
                var repl = new SerialReplControl();
                host = CreateHostWindow(repl, 800, 300);

                var combos = repl.GetLogicalDescendants().OfType<ComboBox>().ToList();
                Assert.Equal(2, combos.Count);
                var portCombo = combos[0];
                var baudCombo = combos[1];

                var ports = portCombo.ItemsSource!.Cast<string>().ToList();
                Assert.NotEmpty(ports);
                Assert.Equal("< Try to detect port automatically >", ports[0]);
                Assert.Equal(new[] { "115200", "9600", "57600", "38400" }, baudCombo.ItemsSource!.Cast<string>().ToArray());
                Assert.Equal("115200", baudCombo.SelectedItem);

                var connectBtn = repl.GetLogicalDescendants().OfType<Button>().First(b => Equals(b.Content, "Connect"));
                var stopBtn = repl.GetLogicalDescendants().OfType<Button>().First(b => Equals(b.Content, "Stop (Ctrl+C)"));
                var rebootBtn = repl.GetLogicalDescendants().OfType<Button>().First(b => Equals(b.Content, "Reboot (Ctrl+D)"));
                var consoleBox = repl.Children.OfType<TextBox>().Single();

                Assert.True(connectBtn.IsEnabled);
                Assert.False(stopBtn.IsEnabled);
                Assert.False(rebootBtn.IsEnabled);
                Assert.True(consoleBox.IsReadOnly);
                Assert.Contains("Serial & REPL Console", consoleBox.Text);

                // RefreshPortNames preserves items safely without blocking
                repl.RefreshPortNames();
                Assert.Equal("< Try to detect port automatically >", portCombo.SelectedItem);

                // Typing / pressing keys while disconnected must not throw
                consoleBox.RaiseEvent(new TextInputEventArgs
                {
                    RoutedEvent = InputElement.TextInputEvent,
                    Text = "print(1)"
                });
                consoleBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter
                });

                // Attempting to open an invalid non-existent COM port fails cleanly without hanging
                portCombo.ItemsSource = new List<string> { "COM_NONEXISTENT_TEST_999" };
                portCombo.SelectedIndex = 0;
                connectBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();

                Assert.True(connectBtn.IsEnabled);
                Assert.False(stopBtn.IsEnabled);
                Assert.Contains("Failed to open port COM_NONEXISTENT_TEST_999", consoleBox.Text);
            }
            finally
            {
                CloseWindowSafe(host);
            }
        }

        [AvaloniaFact]
        public void TerminalControl_ProcessesAnsiAndControlChars_AndDisposesPtySafely()
        {
            Window? host = null;
            PtyHost? pty = null;
            try
            {
                var term = new TerminalControl();
                host = CreateHostWindow(term, 700, 250);

                Assert.True(term.Focusable);
                Assert.Single(term.Lines);

                // Plain text + newline + carriage return + backspace
                term.ProcessOutputText("hello\n");
                Assert.Equal(2, term.Lines.Count);
                Assert.Equal("hello", string.Concat(term.Lines[0].Runs.Select(r => r.Text)));

                term.ProcessOutputText("abc\b\rXYZ");
                Assert.Equal("XYZ", string.Concat(term.Lines[1].Runs.Select(r => r.Text)));

                // ANSI color codes & reset
                term.ProcessOutputText("\n\x1B[31mERR\x1B[32mOK\x1B[0mEND");
                var ansiLine = term.Lines.Last();
                Assert.Equal(3, ansiLine.Runs.Count);
                Assert.Equal("ERR", ansiLine.Runs[0].Text);
                Assert.Equal("OK", ansiLine.Runs[1].Text);
                Assert.Equal("END", ansiLine.Runs[2].Text);
                Assert.Equal(Brushes.LightGray, ansiLine.Runs[2].Brush);

                // ANSI clear screen (\x1B[2J)
                term.ProcessOutputText("\x1B[2Jfresh");
                Assert.Single(term.Lines);
                Assert.Equal("fresh", string.Concat(term.Lines[0].Runs.Select(r => r.Text)));

                // Scrollback cap at 1000 lines
                for (int i = 0; i < 1050; i++)
                {
                    term.ProcessOutputText("\n");
                }
                Assert.Equal(1000, term.Lines.Count);

                // Input events with no PTY bound must not throw
                term.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "ls" });
                term.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });

                // Binding an unstarted PtyHost + invoking Exited + disposing must not spawn a shell or throw
                pty = new PtyHost();
                term.BindPty(pty);
                var exitedMethod = typeof(TerminalControl).GetMethod("Pty_Exited", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(exitedMethod);
                exitedMethod.Invoke(term, Array.Empty<object>());
                Dispatcher.UIThread.RunJobs();

                Assert.Contains("[Process Exited]", string.Concat(term.Lines.SelectMany(l => l.Runs).Select(r => r.Text)));
            }
            finally
            {
                pty?.Dispose();
                CloseWindowSafe(host);
            }
        }

        // =====================================================================
        // 6. Phase 2 Regression Tests
        // =====================================================================

        [AvaloniaFact]
        public void AiChatPanel_ParseInlineMarkdown_HandlesSnakeCaseAndUnclosedMarkersWithoutHanging()
        {
            string prevProvider = SettingsManager.Get("ai.provider");
            string prevModel = SettingsManager.Get("ai.openai.model");
            string prevKey = SettingsManager.Get("ai.openai.apikey");
            Window? host = null;
            try
            {
                SettingsManager.Set("ai.provider", "OpenAI");
                SettingsManager.Set("ai.openai.model", "gpt-4o");
                SettingsManager.Set("ai.openai.apikey", "");

                var panel = new AiChatPanel();
                var mockEngine = new TestEngineConnection();
                panel.SetEngineConnection(mockEngine);
                host = CreateHostWindow(panel, 360, 600);

                var inputBox = panel.GetLogicalDescendants().OfType<TextBox>()
                    .First(tb => tb.Watermark == "Ask AI to write code or run commands...");
                var sendBtn = panel.GetLogicalDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Send Request"));
                var itemsControl = panel.GetLogicalDescendants().OfType<ItemsControl>()
                    .First(ic => ic is not ComboBox);

                var sw = Stopwatch.StartNew();
                inputBox.Text = "Check my_var_name and 2 * 3";
                sendBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var trickyMarkdown = "Use `unclosed_backtick and my_var and 2 * 3 plus **unclosed_bold and ***triple*** and __";
                var responseJson = JsonSerializer.Serialize(new AiChatResponse
                {
                    TextToken = trickyMarkdown,
                    IsDone = true
                }, LocalContractsJsonContext.Default.AiChatResponse);
                panel.HandleChatResponse(responseJson);
                Dispatcher.UIThread.RunJobs();
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 3000, $"Markdown rendering took too long: {sw.ElapsedMilliseconds}ms");
                var messages = itemsControl.ItemsSource!.Cast<object>().OfType<ChatMessageItem>().ToList();
                Assert.Equal(2, messages.Count);
                Assert.Equal(trickyMarkdown, messages[1].Content);
            }
            finally
            {
                CloseWindowSafe(host);
                SettingsManager.Set("ai.provider", prevProvider);
                SettingsManager.Set("ai.openai.model", prevModel);
                SettingsManager.Set("ai.openai.apikey", prevKey);
            }
        }

        [AvaloniaFact]
        public void AiChatPanel_ClearButton_AndErrorRemovesEmptyPlaceholder()
        {
            string prevProvider = SettingsManager.Get("ai.provider");
            string prevModel = SettingsManager.Get("ai.openai.model");
            string prevKey = SettingsManager.Get("ai.openai.apikey");
            Window? host = null;
            try
            {
                SettingsManager.Set("ai.provider", "OpenAI");
                SettingsManager.Set("ai.openai.model", "gpt-4o");
                SettingsManager.Set("ai.openai.apikey", "");

                var panel = new AiChatPanel();
                var mockEngine = new TestEngineConnection();
                panel.SetEngineConnection(mockEngine);
                host = CreateHostWindow(panel, 360, 600);

                var inputBox = panel.GetLogicalDescendants().OfType<TextBox>()
                    .First(tb => tb.Watermark == "Ask AI to write code or run commands...");
                var sendBtn = panel.GetLogicalDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Send Request"));
                var clearBtn = panel.GetLogicalDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "Clear"));
                var statusLabel = panel.GetLogicalDescendants().OfType<TextBlock>()
                    .First(tb => tb.Text == "Idle");
                var itemsControl = panel.GetLogicalDescendants().OfType<ItemsControl>()
                    .First(ic => ic is not ComboBox);

                // Send prompt -> adds user message + empty assistant placeholder
                inputBox.Text = "Trigger error";
                sendBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, itemsControl.ItemsSource!.Cast<object>().Count());

                // Error response should remove empty assistant placeholder and add error message cleanly
                var errJson = JsonSerializer.Serialize(new AiChatResponse
                {
                    Error = "Missing API Key",
                    IsDone = true
                }, LocalContractsJsonContext.Default.AiChatResponse);
                panel.HandleChatResponse(errJson);
                Dispatcher.UIThread.RunJobs();

                var messages = itemsControl.ItemsSource!.Cast<object>().OfType<ChatMessageItem>().ToList();
                Assert.Equal(2, messages.Count);
                Assert.Equal("user", messages[0].Role);
                Assert.Equal("Missing API Key", messages[1].Content);
                Assert.Equal("Idle", statusLabel.Text);
                Assert.True(clearBtn.IsEnabled);

                // Clicking Clear button clears all messages
                clearBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(itemsControl.ItemsSource!.Cast<object>());
            }
            finally
            {
                CloseWindowSafe(host);
                SettingsManager.Set("ai.provider", prevProvider);
                SettingsManager.Set("ai.openai.model", prevModel);
                SettingsManager.Set("ai.openai.apikey", prevKey);
            }
        }

        [Fact]
        public async Task GitVersionProvider_UnbornRepoUnstage_AndLastCommandStatus()
        {
            string nonGitDir = CreateTempDirectory("SpanCoder_NonGitStatus");
            string gitDir = CreateTempDirectory("SpanCoder_UnbornGit");
            try
            {
                // Non-git directory sets LastCommandSucceeded = false and LastError
                var nonGitProvider = new GitVersionProvider();
                nonGitProvider.SetWorkingDirectory(nonGitDir);
                await nonGitProvider.StageAllAsync();
                Assert.False(nonGitProvider.LastCommandSucceeded);
                Assert.False(string.IsNullOrWhiteSpace(nonGitProvider.LastError));

                // Unborn git repository (0 commits)
                bool gitAvailable = false;
                try
                {
                    using var initProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "git",
                        Arguments = "init",
                        WorkingDirectory = gitDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    });
                    if (initProc != null)
                    {
                        await initProc.WaitForExitAsync();
                        gitAvailable = initProc.ExitCode == 0;
                    }
                }
                catch
                {
                    gitAvailable = false;
                }

                if (gitAvailable)
                {
                    string file = Path.Combine(gitDir, "unborn.txt");
                    File.WriteAllText(file, "first\n");

                    var provider = new GitVersionProvider();
                    provider.SetWorkingDirectory(gitDir);
                    List<GitFileStatus>? latest = null;
                    provider.StatusChanged += list => latest = list;

                    await provider.StageAllAsync();
                    Assert.True(provider.LastCommandSucceeded);
                    await provider.RefreshAsync(file);
                    Assert.NotNull(latest);
                    Assert.Contains(latest!, s => s.FilePath == "unborn.txt" && s.Status == "A" && s.Staged);

                    // UnstageAllAsync on unborn HEAD must succeed via fallback without deleting working file
                    await provider.UnstageAllAsync();
                    Assert.True(provider.LastCommandSucceeded);
                    Assert.True(File.Exists(file));
                    await provider.RefreshAsync(file);
                    Assert.Contains(latest!, s => s.FilePath == "unborn.txt" && s.Status == "U" && !s.Staged);

                    // UnstageFileAsync on unborn HEAD also works cleanly
                    await provider.StageFileAsync("unborn.txt");
                    await provider.UnstageFileAsync("unborn.txt");
                    Assert.True(provider.LastCommandSucceeded);
                    await provider.RefreshAsync(file);
                    Assert.Contains(latest!, s => s.FilePath == "unborn.txt" && s.Status == "U" && !s.Staged);
                }
            }
            finally
            {
                DeleteDirectorySafe(nonGitDir);
                DeleteDirectorySafe(gitDir);
            }
        }

        [AvaloniaFact]
        public void PerformanceGraphsControl_StopsTimerOnDetach_AndDisposesCleanly()
        {
            Window? host = null;
            PerformanceGraphsControl? perf = null;
            try
            {
                perf = new PerformanceGraphsControl();
                var timerField = typeof(PerformanceGraphsControl).GetField("_timer", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert.NotNull(timerField);
                var timer = Assert.IsType<DispatcherTimer>(timerField.GetValue(perf));

                host = CreateHostWindow(perf, 400, 200);
                Assert.True(timer.IsEnabled);

                // Detaching from visual tree stops the timer automatically
                host.Content = null;
                Dispatcher.UIThread.RunJobs();
                Assert.False(timer.IsEnabled);

                // Re-attaching restarts it, and Dispose permanently stops it
                host.Content = perf;
                Dispatcher.UIThread.RunJobs();
                Assert.True(timer.IsEnabled);

                perf.Dispose();
                Assert.False(timer.IsEnabled);
            }
            finally
            {
                perf?.Dispose();
                CloseWindowSafe(host);
            }
        }

        [AvaloniaFact]
        public void OutputControl_TrimsTextBoxAlongsideBufferOver150kChars()
        {
            Window? host = null;
            try
            {
                var output = new OutputControl();
                host = CreateHostWindow(output, 700, 250);
                var textBox = output.Children.OfType<TextBox>().Single();

                string chunk = new string('X', 1024);
                for (int i = 0; i < 160; i++)
                {
                    output.AppendText("Build", chunk);
                }
                output.AppendText("Build", "_TAIL_MARKER");
                Dispatcher.UIThread.RunJobs();

                Assert.NotNull(textBox.Text);
                Assert.True(textBox.Text.Length <= 150000, $"Expected trimmed TextBox length <= 150000, got {textBox.Text.Length}");
                Assert.EndsWith("_TAIL_MARKER", textBox.Text);
            }
            finally
            {
                CloseWindowSafe(host);
            }
        }

        [AvaloniaFact]
        public void TerminalControl_EvictsScrollbackHandlers_AndFindResultsAsyncNavigation()
        {
            ShellWindow? window = null;
            string? tempDir = null;
            string? oldEnv = null;
            Window? termHost = null;
            try
            {
                // 1. TerminalControl handler eviction on scrollback overflow & clear screen
                var term = new TerminalControl();
                termHost = CreateHostWindow(term, 700, 250);
                var firstLine = term.Lines[0];
                Assert.True(firstLine.ActiveSubscriptionCount >= 1);

                for (int i = 0; i < 1005; i++)
                {
                    term.ProcessOutputText($"line {i}\n");
                }
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1000, term.Lines.Count);
                Assert.Equal(0, firstLine.ActiveSubscriptionCount);

                var currentTop = term.Lines[0];
                term.ProcessOutputText("\x1B[2Jcleared");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, currentTop.ActiveSubscriptionCount);

                // 2. FindResultsPanel deferred async navigation + null/<=0 LineNumber guards
                (window, tempDir, oldEnv) = CreateIsolatedShellWindow();
                var mockEngine = new TestEngineConnection();
                window.ConnectEngine(mockEngine);

                var findTab = FindTabByHeaderText(window._bottomTabControl, "Find Results");
                window._bottomTabControl.SelectedItem = findTab;
                Dispatcher.UIThread.RunJobs();
                var panel = Assert.IsType<FindResultsPanel>(findTab.Content);

                // Null results and non-positive line number must not throw
                panel.DisplayResults("q", null!, tempDir);
                Dispatcher.UIThread.RunJobs();

                string targetPath = Path.Combine(tempDir, "AsyncTarget.cs");
                string content = "line1\nline2\nline3\nline4\nline5_match\n";
                File.WriteAllText(targetPath, content);

                panel.DisplayResults("line5_match", new List<SearchResult>
                {
                    new SearchResult { FilePath = "AsyncTarget.cs", LineNumber = 5, MatchContent = "line5_match" },
                    new SearchResult { FilePath = "AsyncTarget.cs", LineNumber = 0, MatchContent = "zero_line" }
                }, tempDir);
                Dispatcher.UIThread.RunJobs();

                var resultsStack = panel.GetLogicalDescendants().OfType<ScrollViewer>().First().Content as StackPanel;
                Assert.NotNull(resultsStack);
                var matchRows = resultsStack.Children.OfType<Grid>().ToList();

                // Click row 0 (Line 5) while file is NOT yet open -> triggers LoadFile IPC
                RaiseLeftPointerPressed(matchRows[0], panel);
                Dispatcher.UIThread.RunJobs();
                Assert.Single(mockEngine.SentMessages);

                // Simulate engine asynchronously finishing DocumentChanged
                var doc = new Document(42, content.AsMemory(), targetPath);
                mockEngine.Documents[42] = doc;
                byte[] docChangedBuf = new byte[BinaryMessageSerializer.HeaderSize + 16 + content.Length * sizeof(char)];
                int docChangedLen = BinaryMessageSerializer.WriteDocumentChanged(docChangedBuf, 42, 0, content.Length, 0, content.AsSpan());
                mockEngine.RaiseMessageReceived(docChangedBuf.AsSpan(0, docChangedLen).ToArray());
                Dispatcher.UIThread.RunJobs();

                // Deferred MoveCaretToLine(5 - 1 = 4) must have run after async load completed
                Assert.Equal(4, window.ActiveCanvas.CaretLine);
            }
            finally
            {
                CloseWindowSafe(termHost);
                CleanupIsolatedShellWindow(window, tempDir, oldEnv);
            }
        }

        // =====================================================================
        // 7. Phase 3 Polish Regression Tests
        // =====================================================================

        [AvaloniaFact]
        public void TerminalControl_BuffersSplitAnsiEscapeSequencesAcrossChunks_AndResetsOnClear()
        {
            Window? host = null;
            try
            {
                var term = new TerminalControl();
                host = CreateHostWindow(term, 700, 250);

                // 2-chunk split: "pre\x1B[" + "31mRED\x1B[0m"
                term.AppendOutput("pre\x1B[");
                term.AppendOutput("31mRED\x1B[0m");
                Dispatcher.UIThread.RunJobs();

                var line0 = term.Lines[0];
                Assert.Equal(2, line0.Runs.Count);
                Assert.Equal("pre", line0.Runs[0].Text);
                Assert.Equal(Brushes.LightGray, line0.Runs[0].Brush);
                Assert.Equal("RED", line0.Runs[1].Text);
                Assert.Equal(Color.Parse("#E51400"), ((ISolidColorBrush)line0.Runs[1].Brush).Color);

                // 3-chunk split: "\x1B" + "[3" + "2mGREEN\x1B[0m"
                term.AppendOutput("\n");
                term.AppendOutput("\x1B");
                term.AppendOutput("[3");
                term.AppendOutput("2mGREEN\x1B[0m");
                Dispatcher.UIThread.RunJobs();

                var line1 = term.Lines[1];
                Assert.Single(line1.Runs);
                Assert.Equal("GREEN", line1.Runs[0].Text);
                Assert.Equal(Color.Parse("#23D160"), ((ISolidColorBrush)line1.Runs[0].Brush).Color);

                // Clear() resets buffered incomplete escape sequence
                term.AppendOutput("stale\x1B[");
                term.Clear();
                term.AppendOutput("31mPLAIN");
                Dispatcher.UIThread.RunJobs();

                Assert.Single(term.Lines);
                Assert.Single(term.Lines[0].Runs);
                Assert.Equal("31mPLAIN", term.Lines[0].Runs[0].Text);
                Assert.Equal(Brushes.LightGray, term.Lines[0].Runs[0].Brush);
            }
            finally
            {
                CloseWindowSafe(host);
            }
        }

        [AvaloniaFact]
        public void SidebarFileTree_DriveRootLabelFallback_AndRefreshPreservesExpandedWithoutDuplicates()
        {
            string tempDir = CreateTempDirectory("SpanCoder_TreeRefresh");
            Window? host = null;
            try
            {
                // 1. Drive-root / trailing-slash display name fallback
                Assert.Equal("C:\\", SidebarFileTree.GetDisplayNameForPath("C:\\"));
                Assert.Equal("/", SidebarFileTree.GetDisplayNameForPath("/"));
                Assert.Equal("work", SidebarFileTree.GetDisplayNameForPath("C:\\work\\"));

                // 2. Refresh preserves expanded folders and reflects disk changes without duplicating nodes
                string folderA = Path.Combine(tempDir, "FolderA");
                string folderB = Path.Combine(tempDir, "FolderB");
                Directory.CreateDirectory(folderA);
                Directory.CreateDirectory(folderB);
                string rootTxt = Path.Combine(tempDir, "root.txt");
                File.WriteAllText(rootTxt, "root");
                File.WriteAllText(Path.Combine(folderA, "a1.txt"), "a1");
                File.WriteAllText(Path.Combine(folderB, "b1.txt"), "b1");

                var tree = new SidebarFileTree();
                host = CreateHostWindow(tree, 320, 500);
                tree.SetRootPath(tempDir);
                Dispatcher.UIThread.RunJobs();

                var rootNode = tree.ItemsSource!.Cast<TreeViewItem>().Single();
                Assert.False(string.IsNullOrWhiteSpace(GetNodeHeaderText(rootNode)));

                var folderANode = rootNode.ItemsSource!.Cast<TreeViewItem>().First(n => GetNodeHeaderText(n) == "FolderA");
                folderANode.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();

                // Mutate workspace on disk
                File.WriteAllText(Path.Combine(folderA, "a2.txt"), "a2");
                File.Delete(rootTxt);

                // Refresh twice -> must preserve expanded FolderA, collapsed FolderB, show a2.txt, hide root.txt, zero duplicates
                tree.Refresh();
                tree.Refresh();
                Dispatcher.UIThread.RunJobs();

                var refreshedRoots = tree.ItemsSource!.Cast<TreeViewItem>().ToList();
                Assert.Single(refreshedRoots);
                var refreshedChildren = refreshedRoots[0].ItemsSource!.Cast<TreeViewItem>().ToList();
                var childNames = refreshedChildren.Select(GetNodeHeaderText).ToList();
                Assert.Equal(2, childNames.Count);
                Assert.Contains("FolderA", childNames);
                Assert.Contains("FolderB", childNames);
                Assert.DoesNotContain("root.txt", childNames);

                var refreshedA = refreshedChildren.First(n => GetNodeHeaderText(n) == "FolderA");
                var refreshedB = refreshedChildren.First(n => GetNodeHeaderText(n) == "FolderB");
                Assert.True(refreshedA.IsExpanded);
                Assert.False(refreshedB.IsExpanded);

                var aChildren = refreshedA.ItemsSource!.Cast<TreeViewItem>().Select(GetNodeHeaderText).ToList();
                Assert.Equal(2, aChildren.Count);
                Assert.Contains("a1.txt", aChildren);
                Assert.Contains("a2.txt", aChildren);
            }
            finally
            {
                CloseWindowSafe(host);
                DeleteDirectorySafe(tempDir);
            }
        }
    }
}
