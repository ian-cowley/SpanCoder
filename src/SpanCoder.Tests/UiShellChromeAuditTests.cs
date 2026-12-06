using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class UiShellChromeAuditTests
    {
        private static readonly string[] BrokenPlaceholders =
        {
            "TODO",
            "TBD",
            "Placeholder",
            "???"
        };

        private static readonly string[] MojibakeMarkers =
        {
            "âš¡",
            "ðŸ”Œ",
            "â†·",
            "â†“",
            "â†‘",
            "â– ",
            "â€¢",
            "Ã—"
        };

        private static ShellWindow CreateInitializedWindow(bool clearWorkspace = true, bool show = true)
        {
            var window = new ShellWindow
            {
                Width = 1280,
                Height = 800
            };
            window.InitializeLayout();

            if (clearWorkspace)
            {
                GetFileTree(window).SetRootPath("");
            }

            if (show)
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
            }

            return window;
        }

        private static void CloseWindowCleanly(ShellWindow window)
        {
            foreach (var dirty in window.GetDeduplicatedDirtyDocuments())
            {
                dirty.IsDirty = false;
            }
            foreach (var owned in window.OwnedWindows.ToList())
            {
                owned.Close();
            }
            window.Close();
            window.DisposeUiResources();
            Dispatcher.UIThread.RunJobs();
        }

        private static Grid GetWorkspaceGrid(ShellWindow window)
        {
            var mainGrid = Assert.IsType<Grid>(window.Content);
            return mainGrid.Children.OfType<Grid>().First(g => g != window._statusBarGrid);
        }

        private static StackPanel GetToolbarPanel(ShellWindow window)
        {
            return Assert.IsType<StackPanel>(window._toolbarBorder.Child);
        }

        private static StackPanel GetActivityBarPanel(ShellWindow window)
        {
            var workspaceGrid = GetWorkspaceGrid(window);
            return workspaceGrid.Children.OfType<StackPanel>().First();
        }

        private static List<(Border Indicator, Button Button)> GetActivityBarEntries(ShellWindow window)
        {
            var panel = GetActivityBarPanel(window);
            var result = new List<(Border, Button)>();
            foreach (var grid in panel.Children.OfType<Grid>())
            {
                var indicator = grid.Children.OfType<Border>().Single();
                var button = grid.Children.OfType<Button>().Single();
                result.Add((indicator, button));
            }
            return result;
        }

        private static SidebarFileTree GetFileTree(ShellWindow window)
        {
            var explorerTab = Assert.IsType<TabItem>(window._sidebarTabControl.Items[0]);
            var explorerGrid = Assert.IsType<Grid>(explorerTab.Content);
            return explorerGrid.Children.OfType<SidebarFileTree>().Single();
        }

        private static (TextBlock BranchText, TextBlock StatusText, StackPanel ExtensionPanel) GetStatusBarParts(ShellWindow window)
        {
            var leftPanel = window._statusBarGrid.Children.OfType<StackPanel>().First();
            var branchText = Assert.IsType<TextBlock>(window.GitBranchStatusBlock.Child);
            var statusText = leftPanel.Children.OfType<TextBlock>().Last();
            var extPanel = window._statusBarGrid.Children.OfType<StackPanel>().Last();
            return (branchText, statusText, extPanel);
        }

        private static List<(string Path, MenuItem Item)> CollectLeafMenuItems(ItemsControl root, string prefix = "")
        {
            var leaves = new List<(string Path, MenuItem Item)>();
            foreach (var item in root.Items.OfType<MenuItem>())
            {
                string header = item.Header as string ?? string.Empty;
                string path = string.IsNullOrEmpty(prefix) ? header : $"{prefix}/{header}";
                if (item.Items.Count == 0)
                {
                    leaves.Add((path, item));
                }
                else
                {
                    leaves.AddRange(CollectLeafMenuItems(item, path));
                }
            }
            return leaves;
        }

        private static List<MenuItem> CollectAllMenuItems(ItemsControl root)
        {
            var all = new List<MenuItem>();
            foreach (var item in root.Items.OfType<MenuItem>())
            {
                all.Add(item);
                if (item.Items.Count > 0)
                {
                    all.AddRange(CollectAllMenuItems(item));
                }
            }
            return all;
        }

        private static CommandDescriptor[] GetShellCommands()
        {
            var registryType = typeof(ShellWindow).Assembly.GetType("SpanCoder.Contracts.GeneratedCommandRegistry", throwOnError: true)!;
            var field = registryType.GetField("Commands", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
            return (CommandDescriptor[])field.GetValue(null)!;
        }

        private static MenuItemDescriptor[] GetShellMenuItems()
        {
            var registryType = typeof(ShellWindow).Assembly.GetType("SpanCoder.Contracts.GeneratedCommandRegistry", throwOnError: true)!;
            var field = registryType.GetField("MenuItems", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
            return (MenuItemDescriptor[])field.GetValue(null)!;
        }

        private static void AssertCleanLabel(string? text, string context)
        {
            Assert.False(string.IsNullOrWhiteSpace(text), $"Expected non-empty text for {context}.");
            foreach (string placeholder in BrokenPlaceholders)
            {
                Assert.DoesNotContain(placeholder, text!, StringComparison.OrdinalIgnoreCase);
            }
            foreach (string marker in MojibakeMarkers)
            {
                Assert.DoesNotContain(marker, text!, StringComparison.Ordinal);
            }
        }

        private static void RaiseLeftPointerPressed(Control target)
        {
            var args = new PointerPressedEventArgs(
                target,
                new Pointer(0, PointerType.Mouse, true),
                target,
                new Point(0, 0),
                0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None);
            target.RaiseEvent(args);
        }

        private sealed class FakeExtensionManager : IExtensionManager
        {
            public int Port => 0;
            public List<(string ExtensionId, string CommandId)> ExecutedCommands { get; } = new();

            public event Action<string, ExtensionManifest> ExtensionRegistered = delegate { };
            public event Action<string, string> PanelContentUpdated = delegate { };
            public event Action<string> ExtensionUnregistered = delegate { };
            public event Action<string, string, string, string, string>? StatusBarItemUpdated;

            public void RaiseExtensionRegistered(string extensionId, ExtensionManifest manifest) =>
                ExtensionRegistered?.Invoke(extensionId, manifest);

            public void RaiseStatusBarItemUpdated(string extensionId, string itemId, string text, string tooltip, string commandId) =>
                StatusBarItemUpdated?.Invoke(extensionId, itemId, text, tooltip, commandId);

            public void RaisePanelContentUpdated(string panelId, string content) =>
                PanelContentUpdated?.Invoke(panelId, content);

            public void RaiseExtensionUnregistered(string extensionId) =>
                ExtensionUnregistered?.Invoke(extensionId);

            public void ExecuteCommand(string extensionId, string commandId) =>
                ExecutedCommands.Add((extensionId, commandId));

            public void ExecuteCommandWithContext(string extensionId, string commandId, string activeFilePath, string activeContent) =>
                ExecutedCommands.Add((extensionId, commandId));

            public void AddPendingToken(string token, string extensionId) { }

            public System.Threading.Tasks.Task<string?> FormatDocumentAsync(string extensionId, int documentId, string filePath, string content) =>
                System.Threading.Tasks.Task.FromResult<string?>(null);

            public void UninstallPlugin(string extensionId) =>
                ExtensionUnregistered?.Invoke(extensionId);

            public void InstallAndLaunchPlugin(string pluginDir) { }
        }

        // -----------------------------------------------------------------
        // 1) Top-level Menus & MenuItems
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void MainMenu_AllTopLevelMenusAndItems_HaveCleanHeadersAndCommandMappings()
        {
            var window = CreateInitializedWindow();
            try
            {
                Assert.True(window._mainMenu.IsVisible);

                var topHeaders = window._mainMenu.Items
                    .OfType<MenuItem>()
                    .Select(m => m.Header as string)
                    .ToList();

                Assert.Contains("File", topHeaders);
                Assert.Contains("Edit", topHeaders);
                Assert.Contains("View", topHeaders);
                Assert.Contains("Debug", topHeaders);
                Assert.Contains("Tools", topHeaders);
                Assert.Contains("Collab", topHeaders);
                Assert.Contains("Build", topHeaders);
                Assert.Contains("Help", topHeaders);
                Assert.Equal("Help", topHeaders[^1]);

                var allMenus = CollectAllMenuItems(window._mainMenu);
                Assert.NotEmpty(allMenus);
                foreach (var menuItem in allMenus)
                {
                    AssertCleanLabel(menuItem.Header as string, "MenuItem.Header");
                }

                var leaves = CollectLeafMenuItems(window._mainMenu);
                var menuDescriptorByPath = GetShellMenuItems()
                    .ToDictionary(m => m.MenuPath, m => m, StringComparer.Ordinal);
                var commandIds = GetShellCommands()
                    .Select(c => c.Id)
                    .ToHashSet(StringComparer.Ordinal);

                Assert.Equal(menuDescriptorByPath.Count, leaves.Count);
                foreach (var (path, leafItem) in leaves)
                {
                    Assert.True(menuDescriptorByPath.TryGetValue(path, out var descriptor),
                        $"Leaf menu '{path}' missing from GeneratedCommandRegistry.MenuItems.");
                    Assert.Contains(descriptor.CommandId, commandIds);
                    Assert.True(leafItem.IsVisible);
                }

                // Edit/Cut, Copy, Paste start disabled when no document is open and enable with a document.
                var editMenu = window._mainMenu.Items.OfType<MenuItem>().Single(m => (m.Header as string) == "Edit");
                var cutItem = editMenu.Items.OfType<MenuItem>().Single(m => (m.Header as string) == "Cut");
                var copyItem = editMenu.Items.OfType<MenuItem>().Single(m => (m.Header as string) == "Copy");
                var pasteItem = editMenu.Items.OfType<MenuItem>().Single(m => (m.Header as string) == "Paste");

                Assert.False(cutItem.IsEnabled);
                Assert.False(copyItem.IsEnabled);
                Assert.False(pasteItem.IsEnabled);

                var doc = new ShellWindow.OpenDocument(1, "Sample.cs", new Document(1, "int x = 1;".AsMemory(), "Sample.cs"));
                window._activePane.OpenDocuments.Add(doc);
                window.SwitchToDocument(doc);
                Dispatcher.UIThread.RunJobs();

                Assert.True(cutItem.IsEnabled);
                Assert.True(copyItem.IsEnabled);
                Assert.True(pasteItem.IsEnabled);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void MainMenu_SafeNonModalCommands_ExecuteWithoutThrowing()
        {
            string originalVim = SettingsManager.Get("editor.vimEnabled");
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                var doc = new ShellWindow.OpenDocument(1, "Sample.cs", new Document(1, "int x = 1;\nint y = 2;".AsMemory(), "Sample.cs"));
                window._activePane.OpenDocuments.Add(doc);
                window.SwitchToDocument(doc);
                Dispatcher.UIThread.RunJobs();

                var leaves = CollectLeafMenuItems(window._mainMenu)
                    .ToDictionary(x => x.Path, x => x.Item, StringComparer.Ordinal);

                // Safe non-modal menu paths (omits OS file pickers, modal ShowDialog windows, and File/Exit).
                string[] safePaths =
                {
                    "Edit/Cut",
                    "Edit/Copy",
                    "Edit/Paste",
                    "Edit/Comments/Toggle Line Comment",
                    "Edit/Comments/Toggle Block Comment",
                    "Edit/Find and Replace/Quick Find",
                    "Edit/Find and Replace/Quick Replace",
                    "Edit/Find and Replace/Find in Files",
                    "Edit/Find and Replace/Replace in Files",
                    "Edit/Format Document",
                    "View/Command Palette",
                    "View/Editor Layout/Split Horizontally",
                    "View/Editor Layout/Remove Split",
                    "View/Editor Layout/Split Vertically",
                    "View/Editor Layout/Remove Split",
                    "View/Appearance/Toggle Menu Bar",
                    "View/Appearance/Toggle Menu Bar",
                    "View/Appearance/Toggle Toolbar",
                    "View/Appearance/Toggle Toolbar",
                    "View/Appearance/Toggle Sidebar",
                    "View/Appearance/Toggle Sidebar",
                    "View/Appearance/Toggle Bottom Panel",
                    "View/Appearance/Toggle Bottom Panel",
                    "View/Appearance/Toggle Status Bar",
                    "View/Appearance/Toggle Status Bar",
                    "View/Appearance/Toggle Zen Mode",
                    "View/Appearance/Toggle Zen Mode",
                    "Debug/Start Debugging",
                    "Debug/Step Over",
                    "Debug/Step Into",
                    "Debug/Step Out",
                    "Debug/Stop Debugging",
                    "Collab/Disconnect Session",
                    "Tools/Toggle Vim Emulation"
                };

                foreach (string path in safePaths)
                {
                    Assert.True(leaves.TryGetValue(path, out var menuItem), $"Expected menu item '{path}' to exist.");
                    menuItem!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                }

                // Verify side effects of selected safe commands
                Assert.True(window.CommandPalette.IsVisible);
                window.CommandPalette.Hide();
                Assert.NotNull(window._activePane.FindReplaceOverlay);
                Assert.True(window.OwnedWindows.Count >= 1); // FindReplaceFilesWindow
                Assert.Equal(1, window.EditorPanesCount);
                Assert.False(window._zenMode);
                Assert.True(window._mainMenu.IsVisible);
                Assert.True(window._toolbarBorder.IsVisible);
                Assert.True(window._statusBarGrid.IsVisible);
            }
            finally
            {
                SettingsManager.Set("editor.vimEnabled", originalVim);
                CloseWindowCleanly(window);
            }
        }

        // -----------------------------------------------------------------
        // 2) Toolbar Buttons
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void Toolbar_AllDefaultButtons_AreVisibleWithTooltipsHandCursorAndClickDispatch()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                Assert.True(window._toolbarBorder.IsVisible);
                var toolbar = GetToolbarPanel(window);
                var buttons = toolbar.Children.OfType<Button>().ToList();
                Assert.Equal(5, buttons.Count);

                var expectedTooltips = new[]
                {
                    "Toggle Line Comment (Ctrl+/)",
                    "Toggle Block Comment (Ctrl+Shift+/)",
                    "Hot Reload Changes (F4)",
                    "Deploy to Microcontroller & Debug (F6)",
                    "Help Center (F1)"
                };

                for (int i = 0; i < buttons.Count; i++)
                {
                    var btn = buttons[i];
                    Assert.True(btn.IsVisible);
                    Assert.False(btn.Focusable);
                    Assert.NotNull(btn.Cursor);
                    Assert.Equal(new Cursor(StandardCursorType.Hand).ToString(), btn.Cursor!.ToString());

                    string? tip = ToolTip.GetTip(btn) as string;
                    Assert.Equal(expectedTooltips[i], tip);
                    AssertCleanLabel(tip, $"Toolbar tooltip[{i}]");

                    // All 5 default toolbar buttons now render clean SVG Path icons.
                    Assert.IsType<Avalonia.Controls.Shapes.Path>(btn.Content);
                }

                Assert.Equal("Toolbar.Help.Open", AutomationProperties.GetAutomationId(buttons[4]));

                // Verify debug toolbar buttons, bottom tabs, and extension details views are 100% mojibake-free
                Assert.Equal(Dock.Top, window._bottomTabControl.TabStripPlacement);
                foreach (var dbgBtn in window._debugToolbar.GetLogicalDescendants().OfType<Button>())
                {
                    AssertCleanLabel(dbgBtn.Content as string, "DebugToolbar.Button");
                }
                foreach (var extId in new[] { "prettier-extension", "languages-extension", "html-preview" })
                {
                    var view = window.CreateExtensionDetailsView(extId);
                    Assert.NotNull(view);
                    var textBlocks = view!.GetLogicalDescendants().OfType<TextBlock>().ToList();
                    Assert.NotEmpty(textBlocks);
                    foreach (var tb in textBlocks)
                    {
                        if (!string.IsNullOrEmpty(tb.Text))
                        {
                            AssertCleanLabel(tb.Text, $"ExtensionDetails[{extId}]");
                        }
                    }
                }

                // Safely dispatch clicks on all 4 buttons (workspace is cleared so HotReload/Deploy do not spawn builds/dialogs)
                var (_, statusText, _) = GetStatusBarParts(window);

                buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                buttons[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Hot Reload failed: No active workspace folder.", statusText.Text);

                buttons[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Deploy failed: No active workspace folder.", statusText.Text);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void Toolbar_ExtensionToolbarItems_AreAddedDispatchedAndRemovedOnUnregister()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            var fakeExt = new FakeExtensionManager();
            window.ConnectExtensions(fakeExt);
            try
            {
                var toolbar = GetToolbarPanel(window);
                Assert.Equal(5, toolbar.Children.OfType<Button>().Count());

                var manifest = new ExtensionManifest(
                    "sample-ext",
                    new List<CommandDescriptor> { new("sample.action", "Sample Action", "Tools", "") },
                    new List<MenuItemDescriptor>(),
                    new List<PanelDescriptor>(),
                    new List<LanguageConfigDescriptor>(),
                    new List<ToolbarItemDescriptor> { new("sample.action", "Run Sample", null, 10) },
                    new List<SettingDescriptor>(),
                    new List<StatusBarItemDescriptor>());

                fakeExt.RaiseExtensionRegistered("sample-ext", manifest);
                Dispatcher.UIThread.RunJobs();

                var buttons = toolbar.Children.OfType<Button>().ToList();
                Assert.Equal(6, buttons.Count);
                var extBtn = buttons[5];
                Assert.True(extBtn.IsVisible);
                Assert.Equal("Run Sample", ToolTip.GetTip(extBtn) as string);
                Assert.NotNull(extBtn.Cursor);

                extBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Single(fakeExt.ExecutedCommands);
                Assert.Equal(("sample-ext", "sample.action"), fakeExt.ExecutedCommands[0]);

                fakeExt.RaiseExtensionUnregistered("sample-ext");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, toolbar.Children.OfType<Button>().Count());
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        // -----------------------------------------------------------------
        // 3) Activity Bar
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void ActivityBar_AllButtons_HaveTooltipsMapToSidebarTabsAndToggleCleanly()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                var entries = GetActivityBarEntries(window);
                Assert.Equal(5, entries.Count);
                Assert.Equal(entries.Count, window._sidebarTabControl.Items.Count);

                string[] expectedTooltips =
                {
                    "Explorer",
                    "Source Control",
                    "Run and Debug",
                    "Extensions",
                    "AI Chat"
                };

                for (int i = 0; i < entries.Count; i++)
                {
                    Assert.True(entries[i].Button.IsVisible);
                    string? tip = ToolTip.GetTip(entries[i].Button) as string;
                    Assert.Equal(expectedTooltips[i], tip);
                    AssertCleanLabel(tip, $"ActivityBar tooltip[{i}]");
                }

                // Initial selection: index 0 active
                Assert.Equal(0, window._sidebarTabControl.SelectedIndex);
                Assert.True(entries[0].Indicator.IsVisible);
                for (int i = 1; i < entries.Count; i++)
                {
                    Assert.False(entries[i].Indicator.IsVisible);
                }

                // Switch through every tab 1..4
                for (int target = 1; target < entries.Count; target++)
                {
                    entries[target].Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal(target, window._sidebarTabControl.SelectedIndex);
                    Assert.True(window._sidebarCol.Width.Value > 50);

                    for (int i = 0; i < entries.Count; i++)
                    {
                        Assert.Equal(i == target, entries[i].Indicator.IsVisible);
                        var iconPath = Assert.IsType<Avalonia.Controls.Shapes.Path>(entries[i].Button.Content);
                        if (i == target)
                        {
                            Assert.Same(entries[i].Indicator.Background, iconPath.Fill);
                        }
                        else
                        {
                            var solid = Assert.IsType<SolidColorBrush>(iconPath.Fill);
                            Assert.Equal(Color.Parse("#858585"), solid.Color);
                        }
                    }
                }

                // Clicking the currently active tab (4: AI Chat) collapses sidebar completely and dims all indicators.
                entries[4].Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, window._sidebarCol.Width.Value);
                Assert.Equal(0, window._sidebarCol.MinWidth);
                Assert.False(window._sidebarSplitter.IsVisible);
                Assert.False(window._sidebarTabControl.IsVisible);
                Assert.All(entries, e => Assert.False(e.Indicator.IsVisible));

                // Clicking it again expands sidebar width back to 220, restores MinWidth/visibility, and lights indicator 4
                entries[4].Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(220, window._sidebarCol.Width.Value);
                Assert.Equal(150, window._sidebarCol.MinWidth);
                Assert.True(window._sidebarSplitter.IsVisible);
                Assert.True(window._sidebarTabControl.IsVisible);
                Assert.True(entries[4].Indicator.IsVisible);
                Assert.Equal(4, window._sidebarTabControl.SelectedIndex);

                // ToggleSidebar() stays in sync with Activity Bar indicators and expanding via Activity Bar
                window.ToggleSidebar();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, window._sidebarCol.Width.Value);
                Assert.Equal(0, window._sidebarCol.MinWidth);
                Assert.False(window._sidebarTabControl.IsVisible);
                Assert.All(entries, e => Assert.False(e.Indicator.IsVisible));

                entries[1].Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, window._sidebarTabControl.SelectedIndex);
                Assert.Equal(220, window._sidebarCol.Width.Value);
                Assert.Equal(150, window._sidebarCol.MinWidth);
                Assert.True(window._sidebarSplitter.IsVisible);
                Assert.True(window._sidebarTabControl.IsVisible);
                Assert.True(entries[1].Indicator.IsVisible);
                Assert.False(entries[4].Indicator.IsVisible);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        // -----------------------------------------------------------------
        // 4) Status Bar & Zen Mode
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void StatusBar_BuiltInBlocks_ReflectDocumentCaretVimAndGitBranch()
        {
            string originalVim = SettingsManager.Get("editor.vimEnabled");
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                Assert.True(window._statusBarGrid.IsVisible);
                var (branchText, statusText, _) = GetStatusBarParts(window);

                Assert.Equal("Git: -", branchText.Text);
                Assert.NotNull(window.GitBranchStatusBlock.Cursor);
                Assert.Equal("No file open", statusText.Text);

                var doc = new ShellWindow.OpenDocument(
                    1,
                    "Program.cs",
                    new Document(1, "line1\nline2\nline3".AsMemory(), "Program.cs"));
                window._activePane.OpenDocuments.Add(doc);
                window.SwitchToDocument(doc);
                window.ActiveCanvas.MoveCaret(1, 3);
                Dispatcher.UIThread.RunJobs();

                Assert.Contains("Program.cs", statusText.Text);
                Assert.Contains("Line: 2, Col: 4", statusText.Text);
                Assert.Contains("Total Lines: 3", statusText.Text);

                SettingsManager.Set("editor.vimEnabled", "true");
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("[NORMAL]", statusText.Text);

                window.ActiveCanvas.SetVimMode(VimMode.Insert);
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("[INSERT]", statusText.Text);
            }
            finally
            {
                SettingsManager.Set("editor.vimEnabled", originalVim);
                Dispatcher.UIThread.RunJobs();
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void StatusBar_ExtensionItems_AddUpdateClickAndRemoveLifecycle()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            var fakeExt = new FakeExtensionManager();
            window.ConnectExtensions(fakeExt);
            try
            {
                var (_, _, extPanel) = GetStatusBarParts(window);
                Assert.Empty(extPanel.Children);

                var manifest = new ExtensionManifest(
                    "status-ext",
                    new List<CommandDescriptor> { new("status.ping", "Ping", "Status", "") },
                    new List<MenuItemDescriptor>(),
                    new List<PanelDescriptor>(),
                    new List<LanguageConfigDescriptor>(),
                    new List<ToolbarItemDescriptor>(),
                    new List<SettingDescriptor>(),
                    new List<StatusBarItemDescriptor>
                    {
                        new("status-item-1", "Ready", "Initial tooltip", "status.ping", 1, 100)
                    });

                fakeExt.RaiseExtensionRegistered("status-ext", manifest);
                Dispatcher.UIThread.RunJobs();

                Assert.Single(extPanel.Children);
                var border = Assert.IsType<Border>(extPanel.Children[0]);
                var textBlock = Assert.IsType<TextBlock>(border.Child);
                Assert.Equal("Ready", textBlock.Text);
                Assert.Equal("Initial tooltip", ToolTip.GetTip(border) as string);
                Assert.NotNull(border.Cursor);

                // Repeated updates must NOT attach duplicate PointerPressed handlers
                fakeExt.RaiseStatusBarItemUpdated("status-ext", "status-item-1", "Busy", "Updated tooltip", "status.ping");
                fakeExt.RaiseStatusBarItemUpdated("status-ext", "status-item-1", "Still Busy", "Updated tooltip 2", "status.ping");
                fakeExt.RaiseStatusBarItemUpdated("status-ext", "status-item-1", "Done", "Updated tooltip 3", "status.ping");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Done", textBlock.Text);
                Assert.Equal("Updated tooltip 3", ToolTip.GetTip(border) as string);

                // Clicking once invokes extension command exactly once
                RaiseLeftPointerPressed(border);
                Dispatcher.UIThread.RunJobs();
                Assert.Single(fakeExt.ExecutedCommands);
                Assert.Equal(("status-ext", "status.ping"), fakeExt.ExecutedCommands[0]);

                // Unregister removes item cleanly
                fakeExt.RaiseExtensionUnregistered("status-ext");
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(extPanel.Children);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void StatusBar_VisibilityToggleAndZenModeRoundTrip_RestoreAllChromeRegions()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                Assert.True(window._statusBarGrid.IsVisible);
                window.ToggleStatusBar();
                Assert.False(window._statusBarGrid.IsVisible);
                window.ToggleStatusBar();
                Assert.True(window._statusBarGrid.IsVisible);

                // Enter Zen Mode
                window.ToggleZenMode();
                Dispatcher.UIThread.RunJobs();
                Assert.True(window._zenMode);
                Assert.False(window._mainMenu.IsVisible);
                Assert.False(window._toolbarBorder.IsVisible);
                Assert.False(window._statusBarGrid.IsVisible);
                Assert.False(window._sidebarSplitter.IsVisible);
                Assert.False(window._sidebarTabControl.IsVisible);
                Assert.Equal(0, window._sidebarCol.Width.Value);
                Assert.False(window._bottomSplitter.IsVisible);
                Assert.False(window._bottomTabControl.IsVisible);
                Assert.Equal(0, window._editorPaneGrid.RowDefinitions[2].Height.Value);
                Assert.False(window.ActiveCanvas.IsGutterVisible);

                // Exit Zen Mode
                window.ToggleZenMode();
                Dispatcher.UIThread.RunJobs();
                Assert.False(window._zenMode);
                Assert.True(window._mainMenu.IsVisible);
                Assert.True(window._toolbarBorder.IsVisible);
                Assert.True(window._statusBarGrid.IsVisible);
                Assert.True(window._sidebarSplitter.IsVisible);
                Assert.True(window._sidebarTabControl.IsVisible);
                Assert.True(window._sidebarCol.Width.Value > 0);
                Assert.True(window._bottomSplitter.IsVisible);
                Assert.True(window._bottomTabControl.IsVisible);
                Assert.True(window._editorPaneGrid.RowDefinitions[2].Height.Value > 0);
                Assert.True(window.ActiveCanvas.IsGutterVisible);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        // -----------------------------------------------------------------
        // 5) Command Palette
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void CommandPalette_OpenFilterQueriesAndModes_WorkAsExpected()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                var palette = window.CommandPalette;
                Assert.False(palette.IsVisible);

                // Open via ShellWindow
                window.ShowCommandPalette();
                Dispatcher.UIThread.RunJobs();
                Assert.True(palette.IsVisible);
                Assert.False(palette.IsCustomMode);
                Assert.NotEmpty(palette.FilteredItems);

                // Empty query shows actions (capped at 50)
                palette.SearchBox.Text = "";
                Dispatcher.UIThread.RunJobs();
                Assert.NotEmpty(palette.FilteredItems);
                Assert.Equal(0, palette.ListBox.SelectedIndex);

                // Case-insensitive partial action match using '>' prefix
                palette.SearchBox.Text = ">zEn";
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(palette.FilteredItems, item => item.DisplayName == "Toggle Zen Mode");
                Assert.All(palette.FilteredItems, item => Assert.Equal("Action", item.Category));

                // No-match query yields empty list cleanly
                palette.SearchBox.Text = ">__no_such_command_xyz__";
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(palette.FilteredItems);

                // Short find query ('?') prompts for 3+ characters
                palette.SearchBox.Text = "?ab";
                Dispatcher.UIThread.RunJobs();
                var hintItem = Assert.Single(palette.FilteredItems);
                Assert.Contains("3 characters", hintItem.DisplayName);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void CommandPalette_KeyboardUpDownBoundsEnterAndEscape_BehaveDeterministically()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                var palette = window.CommandPalette;
                window.ShowCommandPalette();
                palette.SearchBox.Text = ">Toggle";
                Dispatcher.UIThread.RunJobs();

                int count = palette.FilteredItems.Count;
                Assert.True(count >= 3);
                Assert.Equal(0, palette.ListBox.SelectedIndex);

                // Pressing Up at index 0 stays clamped at 0 (does not wrap or throw)
                palette.SearchBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    Route = RoutingStrategies.Bubble
                });
                Assert.Equal(0, palette.ListBox.SelectedIndex);

                // Pressing Down past the end advances step-by-step and clamps at count - 1
                for (int i = 0; i < count + 3; i++)
                {
                    palette.SearchBox.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Down,
                        Route = RoutingStrategies.Bubble
                    });
                }
                Assert.Equal(count - 1, palette.ListBox.SelectedIndex);

                // Pressing Up once moves to count - 2
                palette.SearchBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Up,
                    Route = RoutingStrategies.Bubble
                });
                Assert.Equal(count - 2, palette.ListBox.SelectedIndex);

                // Narrow to Toggle Status Bar and press Enter to execute + close
                palette.SearchBox.Text = ">Toggle Status Bar";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Toggle Status Bar", palette.FilteredItems[0].DisplayName);
                Assert.True(window._statusBarGrid.IsVisible);

                palette.SearchBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();

                Assert.False(palette.IsVisible);
                Assert.False(window._statusBarGrid.IsVisible);

                // Re-open with no-match query, ensure Up/Down/Enter do not crash, then Escape closes
                window.ShowCommandPalette();
                palette.SearchBox.Text = ">__no_match__";
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(palette.FilteredItems);

                palette.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up, Route = RoutingStrategies.Bubble });
                palette.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down, Route = RoutingStrategies.Bubble });
                palette.SearchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Route = RoutingStrategies.Bubble });

                palette.SearchBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Escape,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();
                Assert.False(palette.IsVisible);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void CommandPalette_CustomModeAndRapidOpenCloseCycles_RemainStable()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                var palette = window.CommandPalette;
                SearchItem? picked = null;

                var customItems = new List<SearchItem>
                {
                    new("feature/alpha", "Local branch", "", "Action", "feature/alpha"),
                    new("main", "Local branch", "", "Action", "main"),
                    new("bugfix/beta", "Local branch", "", "Action", "bugfix/beta")
                };

                palette.ShowCustom("Pick branch", customItems, item => picked = item);
                Dispatcher.UIThread.RunJobs();
                Assert.True(palette.IsVisible);
                Assert.True(palette.IsCustomMode);
                Assert.Equal(3, palette.FilteredItems.Count);

                palette.SearchBox.Text = "BUG";
                Dispatcher.UIThread.RunJobs();
                var only = Assert.Single(palette.FilteredItems);
                Assert.Equal("bugfix/beta", only.DisplayName);

                palette.SearchBox.RaiseEvent(new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Route = RoutingStrategies.Bubble
                });
                Dispatcher.UIThread.RunJobs();

                Assert.False(palette.IsVisible);
                Assert.False(palette.IsCustomMode);
                Assert.NotNull(picked);
                Assert.Equal("bugfix/beta", picked!.AssociatedData);

                // Rapid open/close alternating normal & custom modes
                for (int i = 0; i < 10; i++)
                {
                    window.ShowCommandPalette();
                    Assert.True(palette.IsVisible);
                    Assert.False(palette.IsCustomMode);

                    palette.ShowCustom("Rapid", customItems, _ => { });
                    Assert.True(palette.IsVisible);
                    Assert.True(palette.IsCustomMode);

                    palette.Hide();
                    Assert.False(palette.IsVisible);
                    Assert.False(palette.IsCustomMode);
                }
                Dispatcher.UIThread.RunJobs();
                Assert.False(palette.IsVisible);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        // -----------------------------------------------------------------
        // 6) Keybindings & Shortcut Audits
        // -----------------------------------------------------------------

        [Fact]
        public void Keybindings_DefaultCoreCommands_HaveNoShortcutCollisions()
        {
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cmd in GetShellCommands())
            {
                if (string.IsNullOrWhiteSpace(cmd.DefaultShortcut)) continue;
                string normalized = KeybindingsManager.NormalizeShortcut(cmd.DefaultShortcut);
                Assert.False(
                    seen.TryGetValue(normalized, out var existingId),
                    $"Default shortcut collision for '{normalized}': '{existingId}' and '{cmd.Id}'.");
                seen[normalized] = cmd.Id;
            }
            Assert.NotEmpty(seen);
        }

        [Fact]
        public void KeybindingsManager_NormalizeShortcut_HandlesSlashesAndEmptyValues()
        {
            Assert.Equal("", KeybindingsManager.NormalizeShortcut(""));
            Assert.Null(KeybindingsManager.NormalizeShortcut(null!));
            Assert.Equal("Oem2", KeybindingsManager.NormalizeShortcut("/"));
            Assert.Equal("Ctrl+Oem2", KeybindingsManager.NormalizeShortcut("Ctrl+/"));
            Assert.Equal("Ctrl+Shift+Oem2", KeybindingsManager.NormalizeShortcut("Ctrl+Shift+/"));
            Assert.Equal("Ctrl+S", KeybindingsManager.NormalizeShortcut("Ctrl+S"));
        }

        [AvaloniaFact]
        public void Keybindings_CustomRebindingAndReset_UpdatesShellWindowAndRestoresDefaults()
        {
            const string targetCmd = "View.ToggleStatusBar";
            const string customShortcut = "Ctrl+Alt+B";
            var window = CreateInitializedWindow(clearWorkspace: true, show: false);
            try
            {
                KeybindingsManager.ResetShortcut(targetCmd);
                Dispatcher.UIThread.RunJobs();

                string defaultShortcut = GetShellCommands().Single(c => c.Id == targetCmd).DefaultShortcut;
                Assert.Equal("Ctrl+Alt+S", defaultShortcut);
                Assert.Equal(defaultShortcut, KeybindingsManager.GetShortcut(targetCmd, defaultShortcut));

                // Core single-chord shortcuts (including normalized slash shortcuts) are bound on ShellWindow
                Assert.Contains(window.KeyBindings, kb => Equals(kb.Gesture, KeyGesture.Parse("Ctrl+Alt+S")));
                Assert.Contains(window.KeyBindings, kb => Equals(kb.Gesture, KeyGesture.Parse("Ctrl+Oem2")));
                Assert.Contains(window.KeyBindings, kb => Equals(kb.Gesture, KeyGesture.Parse("Ctrl+Shift+Oem2")));

                // Rebind and verify ShellWindow.KeyBindings updates and executes
                KeybindingsManager.SetShortcut(targetCmd, customShortcut);
                Dispatcher.UIThread.RunJobs();

                Assert.True(KeybindingsManager.HasCustomShortcut(targetCmd));
                Assert.Equal(customShortcut, KeybindingsManager.GetShortcut(targetCmd, defaultShortcut));

                var customBinding = window.KeyBindings.FirstOrDefault(kb => Equals(kb.Gesture, KeyGesture.Parse(customShortcut)));
                Assert.NotNull(customBinding);
                Assert.NotNull(customBinding!.Command);
                Assert.DoesNotContain(window.KeyBindings, kb => Equals(kb.Gesture, KeyGesture.Parse("Ctrl+Alt+S")));

                Assert.True(window._statusBarGrid.IsVisible);
                customBinding.Command!.Execute(null);
                Assert.False(window._statusBarGrid.IsVisible);
                customBinding.Command.Execute(null);
                Assert.True(window._statusBarGrid.IsVisible);

                // Reset and verify restoration
                KeybindingsManager.ResetShortcut(targetCmd);
                Dispatcher.UIThread.RunJobs();

                Assert.False(KeybindingsManager.HasCustomShortcut(targetCmd));
                Assert.Equal("Ctrl+Alt+S", KeybindingsManager.GetShortcut(targetCmd, defaultShortcut));
                Assert.Contains(window.KeyBindings, kb => Equals(kb.Gesture, KeyGesture.Parse("Ctrl+Alt+S")));
                Assert.DoesNotContain(window.KeyBindings, kb => Equals(kb.Gesture, KeyGesture.Parse(customShortcut)));
            }
            finally
            {
                KeybindingsManager.ResetShortcut(targetCmd);
                Dispatcher.UIThread.RunJobs();
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void MarketplaceExtensions_AndSourceControlToolbar_HaveNoShortcutCollisionAndExposeRefresh()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                // 1) Verify built-in marketplace html-preview shortcut does not collide with Edit.ReplaceInFiles (Ctrl+Shift+H)
                var coreShortcuts = GetShellCommands()
                    .Where(c => !string.IsNullOrWhiteSpace(c.DefaultShortcut))
                    .ToDictionary(c => KeybindingsManager.NormalizeShortcut(c.DefaultShortcut), c => c.Id, StringComparer.OrdinalIgnoreCase);

                var marketplaceField = typeof(ShellWindow).GetField(
                    "_marketplaceExtensions",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.NotNull(marketplaceField);
                var extensions = Assert.IsType<List<ShellWindow.MarketplaceExtension>>(marketplaceField!.GetValue(window));

                var htmlPreview = extensions.Single(e => e.Id == "html-preview");
                using var doc = System.Text.Json.JsonDocument.Parse(htmlPreview.ManifestJson);
                string htmlShortcut = doc.RootElement.GetProperty("commands")[0].GetProperty("defaultShortcut").GetString() ?? "";
                Assert.Equal("Ctrl+Shift+V", htmlShortcut);
                Assert.False(coreShortcuts.ContainsKey(KeybindingsManager.NormalizeShortcut(htmlShortcut)),
                    $"Extension shortcut '{htmlShortcut}' collides with core command.");

                // 2) Verify Source Control toolbar exposes Refresh button and empty commit shows status feedback
                Assert.NotNull(window.BtnGitRefresh);
                Assert.Equal("Refresh", window.BtnGitRefresh!.Content);
                Assert.NotNull(window.BtnGitRefresh.Cursor);
                Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(window.BtnGitRefresh) as string));

                var (_, statusText, _) = GetStatusBarParts(window);
                window.BtnGitRefresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Git refresh skipped: No active workspace folder.", statusText.Text);

                var gitTab = window._sidebarTabControl.Items.OfType<TabItem>().ElementAt(1);
                var gitGrid = Assert.IsType<Grid>(gitTab.Content);
                var commitBtn = gitGrid.GetLogicalDescendants().OfType<Button>().First(b => Equals(b.Content, "Commit"));
                commitBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("Please enter a commit message before committing.", statusText.Text);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        // -----------------------------------------------------------------
        // 7) Phase 3 P2 Polish Audits
        // -----------------------------------------------------------------

        [AvaloniaFact]
        public void StatusBar_EncodingAndLanguageModeBlocks_UpdateForActiveDocumentExtension()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                Assert.Equal(1280, window.Width);
                Assert.Equal(800, window.Height);
                Assert.Equal("UTF-8", window._encodingStatusText.Text);
                Assert.Equal("Plain Text", window._languageStatusText.Text);

                var cases = new (string FileName, string ExpectedLanguage)[]
                {
                    ("Program.cs", "C#"),
                    ("script.py", "Python"),
                    ("app.js", "JavaScript"),
                    ("index.ts", "TypeScript"),
                    ("settings.json", "JSON"),
                    ("README.md", "Markdown"),
                    ("project.csproj", "XML"),
                    ("index.html", "HTML"),
                    ("styles.css", "CSS"),
                    ("main.rs", "Rust"),
                    ("kernel.cpp", "C++"),
                    ("header.h", "C++"),
                    ("Untitled", "Plain Text")
                };

                int nextId = 10;
                foreach (var (fileName, expectedLang) in cases)
                {
                    var doc = new ShellWindow.OpenDocument(nextId, fileName, new Document(nextId, "line".AsMemory(), fileName));
                    nextId++;
                    window._activePane.OpenDocuments.Add(doc);
                    window.SwitchToDocument(doc);
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal("UTF-8", window._encodingStatusText.Text);
                    Assert.Equal(expectedLang, window._languageStatusText.Text);
                }
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void WorkbenchSettings_StatusBarVisibleAndTheme_UpdateShellWindowLiveAndRevertCleanly()
        {
            string origStatusVisible = SettingsManager.Get("workbench.statusBarVisible");
            string origTheme = SettingsManager.Get("workbench.theme");
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                Assert.True(window._statusBarGrid.IsVisible);

                SettingsManager.Set("workbench.statusBarVisible", "false");
                Dispatcher.UIThread.RunJobs();
                Assert.False(window._statusBarGrid.IsVisible);

                SettingsManager.Set("workbench.statusBarVisible", "true");
                Dispatcher.UIThread.RunJobs();
                Assert.True(window._statusBarGrid.IsVisible);

                SettingsManager.Set("workbench.theme", "Light");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(ThemeVariant.Light, Application.Current?.RequestedThemeVariant);
                Assert.Equal(Color.Parse("#F3F3F3"), Assert.IsType<SolidColorBrush>(window._toolbarBorder.Background).Color);
                Assert.Equal(Color.Parse("#E5E5E5"), Assert.IsType<SolidColorBrush>(window._statusBarGrid.Background).Color);

                SettingsManager.Set("workbench.theme", "Dark");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(ThemeVariant.Dark, Application.Current?.RequestedThemeVariant);
                Assert.Equal(Color.Parse("#252526"), Assert.IsType<SolidColorBrush>(window._toolbarBorder.Background).Color);
                Assert.Equal(Color.Parse("#1A1A1A"), Assert.IsType<SolidColorBrush>(window._statusBarGrid.Background).Color);
            }
            finally
            {
                SettingsManager.Set("workbench.statusBarVisible", origStatusVisible);
                SettingsManager.Set("workbench.theme", origTheme);
                Dispatcher.UIThread.RunJobs();
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void ZenMode_PreservesPreviouslyCollapsedSidebarAndBottomPanel()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                // Collapse both sidebar and bottom panel before entering Zen Mode
                window.ToggleSidebar();
                window.ToggleBottomPanel();
                Dispatcher.UIThread.RunJobs();

                Assert.False(window._sidebarTabControl.IsVisible);
                Assert.False(window._bottomTabControl.IsVisible);

                window.ToggleZenMode();
                Dispatcher.UIThread.RunJobs();
                Assert.True(window._zenMode);
                Assert.False(window._mainMenu.IsVisible);
                Assert.False(window._toolbarBorder.IsVisible);
                Assert.False(window._statusBarGrid.IsVisible);

                window.ToggleZenMode();
                Dispatcher.UIThread.RunJobs();
                Assert.False(window._zenMode);
                Assert.True(window._mainMenu.IsVisible);
                Assert.True(window._toolbarBorder.IsVisible);
                Assert.True(window._statusBarGrid.IsVisible);
                Assert.False(window._sidebarTabControl.IsVisible);
                Assert.Equal(0, window._sidebarCol.Width.Value);
                Assert.False(window._bottomTabControl.IsVisible);
                Assert.Equal(0, window._editorPaneGrid.RowDefinitions[2].Height.Value);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public async Task CommandPalette_FilesTabClearsQuestionPrefix_AndDiscoversNewlyCreatedFiles()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "SpanCoder_PaletteTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string firstFile = Path.Combine(tempDir, "first_existing.cs");
            File.WriteAllText(firstFile, "class First {}");

            var window = CreateInitializedWindow(clearWorkspace: false, show: true);
            try
            {
                GetFileTree(window).SetRootPath(tempDir);
                Dispatcher.UIThread.RunJobs();

                var palette = window.CommandPalette;
                window.ShowCommandPalette();
                Dispatcher.UIThread.RunJobs();

                // 1) Clicking "Files" tab clears '?' prefix just like '>' and '@'
                palette.SearchBox.Text = "?searchterm";
                Dispatcher.UIThread.RunJobs();
                var filesTab = palette.GetLogicalDescendants().OfType<TextBlock>().First(tb => tb.Text == "Files");
                RaiseLeftPointerPressed(filesTab);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("", palette.SearchBox.Text);

                // Wait for initial workspace scan
                for (int i = 0; i < 100 && !palette.FilteredItems.Any(x => x.DisplayName == "first_existing.cs"); i++)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.Contains(palette.FilteredItems, x => x.DisplayName == "first_existing.cs");

                // 2) Close palette, create a new file on disk, and reopen -> newly created file is discovered
                palette.Hide();
                string newFile = Path.Combine(tempDir, "newly_created_module.cs");
                File.WriteAllText(newFile, "class NewlyCreated {}");

                window.ShowCommandPalette();
                palette.SearchBox.Text = "newly_created";
                Dispatcher.UIThread.RunJobs();

                for (int i = 0; i < 100 && !palette.FilteredItems.Any(x => x.DisplayName == "newly_created_module.cs"); i++)
                {
                    await Task.Delay(20);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.Contains(palette.FilteredItems, x => x.DisplayName == "newly_created_module.cs");
            }
            finally
            {
                CloseWindowCleanly(window);
                if (Directory.Exists(tempDir))
                {
                    try
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }

        [AvaloniaFact]
        public void ExtensionPanel_AddsActivityBarButton_AndSharedMenuAvoidsDuplicateClickHandlers()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            var fakeExt = new FakeExtensionManager();
            window.ConnectExtensions(fakeExt);
            try
            {
                Assert.Equal(5, GetActivityBarEntries(window).Count);
                Assert.Equal(5, window._sidebarTabControl.Items.Count);

                var manifest = new ExtensionManifest(
                    "panel-ext",
                    new List<CommandDescriptor> { new("panel.run", "Run Panel Cmd", "Tools", "") },
                    new List<MenuItemDescriptor>
                    {
                        new("panel.run", "Tools/Plugin Shared Action", 10),
                        new("panel.run", "Tools/Plugin Shared Action", 11)
                    },
                    new List<PanelDescriptor> { new("custom-panel", "Plugin Explorer") });

                fakeExt.RaiseExtensionRegistered("panel-ext", manifest);
                Dispatcher.UIThread.RunJobs();

                var entries = GetActivityBarEntries(window);
                Assert.Equal(6, entries.Count);
                Assert.Equal(6, window._sidebarTabControl.Items.Count);
                Assert.Equal("Plugin Explorer", ToolTip.GetTip(entries[5].Button) as string);

                // Clicking the new Activity Bar button activates the plugin tab and indicator
                entries[5].Button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, window._sidebarTabControl.SelectedIndex);
                Assert.True(entries[5].Indicator.IsVisible);
                Assert.False(entries[0].Indicator.IsVisible);

                // Clicking shared plugin menu item triggers command only once
                var leaves = CollectLeafMenuItems(window._mainMenu)
                    .ToDictionary(x => x.Path, x => x.Item, StringComparer.Ordinal);
                Assert.True(leaves.TryGetValue("Tools/Plugin Shared Action", out var sharedMenu));
                sharedMenu!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Single(fakeExt.ExecutedCommands);

                // Unregistering removes plugin panel and its Activity Bar button cleanly
                fakeExt.RaiseExtensionUnregistered("panel-ext");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(5, GetActivityBarEntries(window).Count);
                Assert.Equal(5, window._sidebarTabControl.Items.Count);
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void HelpMenu_CommandsShortcutsAndAboutDialog_AreRegisteredAndOrderedLast()
        {
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                var topHeaders = window._mainMenu.Items
                    .OfType<MenuItem>()
                    .Select(m => m.Header as string)
                    .ToList();
                Assert.Equal("Help", topHeaders[^1]);

                var leaves = CollectLeafMenuItems(window._mainMenu)
                    .ToDictionary(x => x.Path, x => x.Item, StringComparer.Ordinal);
                Assert.True(leaves.ContainsKey("Help/Help Center"));
                Assert.True(leaves.ContainsKey("Help/Workspace Tour"));
                Assert.True(leaves.ContainsKey("Help/Keyboard Shortcuts Reference"));
                Assert.True(leaves.ContainsKey("Help/About SpanCoder"));

                var cmds = GetShellCommands().ToDictionary(c => c.Id, StringComparer.Ordinal);
                Assert.Equal("F1", KeybindingsManager.NormalizeShortcut(cmds["Help.Open"].DefaultShortcut));
                Assert.True(cmds.ContainsKey("Help.WorkspaceTour"));
                Assert.True(cmds.ContainsKey("Help.Shortcuts"));
                Assert.True(cmds.ContainsKey("Help.About"));

                var toolbarHelpBtn = GetToolbarPanel(window).Children
                    .OfType<Button>()
                    .FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "Toolbar.Help.Open");
                Assert.NotNull(toolbarHelpBtn);
                Assert.Equal("Help Center (F1)", ToolTip.GetTip(toolbarHelpBtn!) as string);

                // Invoke Help/About SpanCoder and verify styled About dialog opens cleanly
                leaves["Help/About SpanCoder"].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                var aboutWin = window.OwnedWindows
                    .FirstOrDefault(w => AutomationProperties.GetAutomationId(w) == "About.Window");
                Assert.NotNull(aboutWin);
                Assert.Equal("About SpanCoder", aboutWin!.Title);
                aboutWin.Close();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                CloseWindowCleanly(window);
            }
        }

        [AvaloniaFact]
        public void HelpContextResolver_MapsShellOverlaysSidebarBottomAndEditorModes()
        {
            string originalVim = SettingsManager.Get("editor.vimEnabled");
            var window = CreateInitializedWindow(clearWorkspace: true, show: true);
            try
            {
                // Default Explorer + default Terminal (index 0) must not let Terminal shadow Explorer
                Assert.Equal("welcome-tour", window.ResolveContextualHelpTopicId());

                // Command Palette overlay
                window.CommandPalette.Show(GetShellCommands());
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("command-palette", window.ResolveContextualHelpTopicId());
                window.CommandPalette.Hide();

                // Find/Replace overlay
                window._activePane.ShowFindReplace(false);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("find-replace", window.ResolveContextualHelpTopicId());
                window._activePane.FindReplaceOverlay!.IsVisible = false;

                // Expanded Sidebar tabs
                if (window._sidebarCol.Width.Value <= 0)
                {
                    window.ToggleSidebar();
                }

                window._sidebarTabControl.SelectedIndex = 1; // Source Control
                Assert.Equal("git-source-control", window.ResolveContextualHelpTopicId());
                window._sidebarTabControl.SelectedIndex = 2; // Debug
                Assert.Equal("debugging-dap", window.ResolveContextualHelpTopicId());
                window._sidebarTabControl.SelectedIndex = 3; // Extensions
                Assert.Equal("extensions", window.ResolveContextualHelpTopicId());
                window._sidebarTabControl.SelectedIndex = 4; // AI Chat
                Assert.Equal("ai-agent", window.ResolveContextualHelpTopicId());
                window._sidebarTabControl.SelectedIndex = 0; // Back to Explorer

                // Non-default Bottom tabs (Output=1, Performance=2, Serial REPL=3, Find Results=4)
                if (!window._bottomTabControl.IsVisible)
                {
                    window.ToggleBottomPanel();
                }

                window._bottomTabControl.SelectedIndex = 2;
                Assert.Equal("terminal-output-perf", window.ResolveContextualHelpTopicId());
                window._bottomTabControl.SelectedIndex = 3;
                Assert.Equal("hardware-micropython", window.ResolveContextualHelpTopicId());
                window._bottomTabControl.SelectedIndex = 4;
                Assert.Equal("find-replace", window.ResolveContextualHelpTopicId());
                window._bottomTabControl.SelectedIndex = 0;

                // Vim Mode & Split Panes
                if (!window._activePane.Canvas.VimEnabled)
                {
                    window.ToggleVim();
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.Equal("vim-mode", window.ResolveContextualHelpTopicId());

                if (window._activePane.Canvas.VimEnabled)
                {
                    window.ToggleVim();
                    Dispatcher.UIThread.RunJobs();
                }

                window.SplitActivePane(horizontal: true);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("split-panes", window.ResolveContextualHelpTopicId());
            }
            finally
            {
                SettingsManager.Set("editor.vimEnabled", originalVim);
                CloseWindowCleanly(window);
            }
        }
    }
}
