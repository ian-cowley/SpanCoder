using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class UiTests
    {
        private static void CloseShellCleanly(ShellWindow? window)
        {
            if (window == null) return;
            try
            {
                foreach (var pane in window.GetLogicalDescendants().OfType<EditorPane>())
                {
                    foreach (var doc in pane.OpenDocuments)
                    {
                        doc.IsDirty = false;
                    }
                    pane.Canvas?.DisposeResources();
                }
                window.ActiveCanvas?.DisposeResources();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            catch
            {
                // Best-effort teardown
            }
        }

        [AvaloniaFact]
        public void TestEditorSettingsCanvasBinding()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();

                // Locate editor canvas
                var canvas = window.ActiveCanvas;

                Assert.NotNull(canvas);

                // Set settings font size
                SettingsManager.Set("editor.fontSize", "20");

                // Wait for dispatch loop
                Dispatcher.UIThread.RunJobs();

                // Check that LineHeight updated (LineHeight = fontSize + 6.0)
                Assert.Equal(26.0, canvas.LineHeight);

                // Change font family
                SettingsManager.Set("editor.fontFamily", "Arial");
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                // Revert settings to default
                SettingsManager.Set("editor.fontSize", "14");
                SettingsManager.Set("editor.fontFamily", "Consolas");
                Dispatcher.UIThread.RunJobs();
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public void TestSettingsWindowUIConstruction()
        {
            var settingsWindow = new SettingsWindow();
            try
            {
                // Verify search box and list box are created
                var mainGrid = settingsWindow.Content as Grid;
                Assert.NotNull(mainGrid);

                var contentGrid = mainGrid.Children.OfType<Grid>().First();
                var categoryList = contentGrid.Children.OfType<ListBox>().First();

                // Should contain default categories
                var categories = categoryList.ItemsSource?.Cast<string>().ToList();
                Assert.NotNull(categories);
                Assert.Contains("All", categories);
                Assert.Contains("Text Editor", categories);
                Assert.Contains("Workbench", categories);
                Assert.Contains("Extensions", categories);
            }
            finally
            {
                settingsWindow.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }

        [AvaloniaFact]
        public void TestSidebarFileTreeHorizontalScrollDisabled()
        {
            var fileTree = new SidebarFileTree();
            
            // Assert that horizontal scrollbar is explicitly disabled to prevent jumping
            var horizontalScrollVisible = fileTree.GetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, horizontalScrollVisible);
        }

        [AvaloniaFact]
        public void TestPerformanceGraphsControlInit()
        {
            using var perfControl = new PerformanceGraphsControl();
            try
            {
                // Verify it inherits from Control and does not crash on initialization
                Assert.NotNull(perfControl);
                Assert.True(perfControl.ClipToBounds);
            }
            finally
            {
                perfControl.Dispose();
                Dispatcher.UIThread.RunJobs();
            }
        }

        [AvaloniaFact]
        public void TestShellWindowOnClosingNoLingering()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();

                var ctor = typeof(WindowClosingEventArgs).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    .OrderBy(c => c.GetParameters().Length)
                    .FirstOrDefault();
                Assert.NotNull(ctor);
                var parameters = ctor.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
                var e = (WindowClosingEventArgs)ctor.Invoke(parameters);

                var method = typeof(ShellWindow).GetMethod("OnClosing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.NotNull(method);
                method.Invoke(window, new object[] { e });

                Assert.False(e.Cancel);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public void TestViewAppearanceToggles()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();

                // 1. Menu Bar Toggle
                Assert.True(window._mainMenu.IsVisible);
                window.ToggleMenu();
                Assert.False(window._mainMenu.IsVisible);
                window.ToggleMenu();
                Assert.True(window._mainMenu.IsVisible);

                // 2. Toolbar Toggle
                Assert.True(window._toolbarBorder.IsVisible);
                window.ToggleToolbar();
                Assert.False(window._toolbarBorder.IsVisible);
                window.ToggleToolbar();
                Assert.True(window._toolbarBorder.IsVisible);

                // 3. Sidebar Toggle
                Assert.True(window._sidebarCol.Width.Value > 0);
                Assert.True(window._sidebarSplitter.IsVisible);
                Assert.True(window._sidebarTabControl.IsVisible);
                window.ToggleSidebar();
                Assert.Equal(0, window._sidebarCol.Width.Value);
                Assert.False(window._sidebarSplitter.IsVisible);
                Assert.False(window._sidebarTabControl.IsVisible);
                window.ToggleSidebar();
                Assert.True(window._sidebarCol.Width.Value > 0);
                Assert.True(window._sidebarSplitter.IsVisible);
                Assert.True(window._sidebarTabControl.IsVisible);

                // 4. Bottom Panel Toggle
                Assert.True(window._editorPaneGrid.RowDefinitions[2].Height.Value > 0);
                Assert.True(window._bottomSplitter.IsVisible);
                Assert.True(window._bottomTabControl.IsVisible);
                window.ToggleBottomPanel();
                Assert.Equal(0, window._editorPaneGrid.RowDefinitions[2].Height.Value);
                Assert.False(window._bottomSplitter.IsVisible);
                Assert.False(window._bottomTabControl.IsVisible);
                window.ToggleBottomPanel();
                Assert.True(window._editorPaneGrid.RowDefinitions[2].Height.Value > 0);
                Assert.True(window._bottomSplitter.IsVisible);
                Assert.True(window._bottomTabControl.IsVisible);

                // 5. Status Bar Toggle
                Assert.True(window._statusBarGrid.IsVisible);
                window.ToggleStatusBar();
                Assert.False(window._statusBarGrid.IsVisible);
                window.ToggleStatusBar();
                Assert.True(window._statusBarGrid.IsVisible);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public void TestToggleZenMode()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();

                // Initial state: not in Zen mode
                Assert.False(window._zenMode);
                Assert.True(window._activePane.Canvas.IsGutterVisible);
                Assert.True(window._mainMenu.IsVisible);
                Assert.True(window._toolbarBorder.IsVisible);
                Assert.True(window._statusBarGrid.IsVisible);
                Assert.True(window._sidebarTabControl.IsVisible);
                Assert.True(window._bottomTabControl.IsVisible);

                // Toggle Zen mode ON
                window.ToggleZenMode();
                Assert.True(window._zenMode);
                Assert.False(window._activePane.Canvas.IsGutterVisible);
                Assert.False(window._mainMenu.IsVisible);
                Assert.False(window._toolbarBorder.IsVisible);
                Assert.False(window._statusBarGrid.IsVisible);
                Assert.False(window._sidebarTabControl.IsVisible);
                Assert.False(window._bottomTabControl.IsVisible);

                // Toggle Zen mode OFF
                window.ToggleZenMode();
                Assert.False(window._zenMode);
                Assert.True(window._activePane.Canvas.IsGutterVisible);
                Assert.True(window._mainMenu.IsVisible);
                Assert.True(window._toolbarBorder.IsVisible);
                Assert.True(window._statusBarGrid.IsVisible);
                Assert.True(window._sidebarTabControl.IsVisible);
                Assert.True(window._bottomTabControl.IsVisible);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [Fact]
        public void TestDiffAlgorithm()
        {
            string[] left = new[] { "line1", "line2", "line3" };
            string[] right = new[] { "line1", "line2-mod", "line3", "line4" };

            var diff = DiffAlgorithm.ComputeDiff(left, right);

            // Expect:
            // 1. Unchanged: line1
            // 2. Deleted: line2 (from left)
            // 3. Added: line2-mod (to right)
            // 4. Unchanged: line3
            // 5. Added: line4 (to right)
            Assert.Equal(5, diff.Count);

            Assert.Equal(DiffType.Unchanged, diff[0].Type);
            Assert.Equal(1, diff[0].LeftLineNumber);
            Assert.Equal(1, diff[0].RightLineNumber);

            Assert.Equal(DiffType.Deleted, diff[1].Type);
            Assert.Equal(2, diff[1].LeftLineNumber);
            Assert.Null(diff[1].RightLineNumber);

            Assert.Equal(DiffType.Added, diff[2].Type);
            Assert.Null(diff[2].LeftLineNumber);
            Assert.Equal(2, diff[2].RightLineNumber);

            Assert.Equal(DiffType.Unchanged, diff[3].Type);
            Assert.Equal(3, diff[3].LeftLineNumber);
            Assert.Equal(3, diff[3].RightLineNumber);

            Assert.Equal(DiffType.Added, diff[4].Type);
            Assert.Null(diff[4].LeftLineNumber);
            Assert.Equal(4, diff[4].RightLineNumber);
        }

        [AvaloniaFact]
        public void TestOpenGitDiffPage()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();

                Assert.Empty(window._activePane.OpenDocuments);

                window.OpenGitDiffPage("src/SpanCoder.Shell/ShellWindow.cs");

                Assert.Single(window._activePane.OpenDocuments);
                var doc = window._activePane.OpenDocuments[0];
                Assert.Equal("gitdiff://src/SpanCoder.Shell/ShellWindow.cs", doc.FilePath);
                Assert.Equal(-888, doc.Id);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public void TestCommandPaletteCustomMode()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();

                var palette = window.CommandPalette;
                Assert.NotNull(palette);

                // Test custom mode activation
                bool callbackExecuted = false;
                SearchItem? selectedItem = null;
                var items = new List<SearchItem>
                {
                    new SearchItem("Branch A", "Local branch", "", "Action", "branch-a"),
                    new SearchItem("Branch B", "Local branch", "", "Action", "branch-b")
                };

                palette.ShowCustom("Select branch", items, (selected) =>
                {
                    callbackExecuted = true;
                    selectedItem = selected;
                });

                Assert.True(palette.IsCustomMode);
                Assert.NotNull(palette.ListBox.ItemsSource);

                // Check filtered items
                Assert.Equal(2, palette.FilteredItems.Count);

                // Select first item and commit
                palette.ListBox.SelectedIndex = 0;
                palette.TriggerCommitSelection();

                Assert.True(callbackExecuted);
                Assert.NotNull(selectedItem);
                Assert.Equal("Branch A", selectedItem.DisplayName);
                Assert.Equal("branch-a", selectedItem.AssociatedData);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public async Task TestGitBranchStatusBlockOpensSwitcher()
        {
            var window = new ShellWindow();
            var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(tempDir);
            try
            {
                window.InitializeLayout();
                window.OpenFile(Path.Combine(tempDir, "test.txt"));

                // Manually trigger the branch switcher popup
                await window.OpenBranchSwitcherPaletteAsync();

                // Assert command palette shows custom mode with branches
                Assert.True(window.CommandPalette.IsCustomMode);
                Assert.Contains(window.CommandPalette.FilteredItems, item => item.DisplayName == "Create new branch...");
            }
            finally
            {
                CloseShellCleanly(window);
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, true);
                }
            }
        }

        [AvaloniaFact]
        public void TestGitToolbarButtonsInstantiationAndHandlers()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();

                Assert.NotNull(window.BtnGitPull);
                Assert.NotNull(window.BtnGitStageAll);
                Assert.NotNull(window.BtnGitUnstageAll);

                // Verify they have Hand cursors
                Assert.NotNull(window.BtnGitPull.Cursor);
                Assert.NotNull(window.BtnGitStageAll.Cursor);
                Assert.NotNull(window.BtnGitUnstageAll.Cursor);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public void TestEditorSplitDraggableControl()
        {
            var window = new ShellWindow();
            try
            {
                window.InitializeLayout();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // 1. Get the current active EditorPane
                var pane = window._activePane;
                Assert.NotNull(pane);

                // 2. Verify SplitHandle exists with correct properties
                Assert.NotNull(pane.SplitHandle);
                Assert.Equal(8, pane.SplitHandle.Height);
                Assert.NotNull(pane.SplitHandle.Cursor);

                // 3. Verify horizontal split button is removed from tabs action panel
                var actionPanelButtons = pane.GetLogicalDescendants().OfType<Button>().ToList();
                Assert.DoesNotContain(actionPanelButtons, b => b.Content as string == "—");

                // 4. Verify splitting logic via pointer drag simulation
                var panesBefore = window.GetLogicalDescendants().OfType<EditorPane>().ToList();
                Assert.Single(panesBefore);

                // Simulate pointer pressed
                var pressedArgs = new PointerPressedEventArgs(
                    pane.SplitHandle,
                    new Pointer(0, PointerType.Mouse, true),
                    pane.SplitHandle,
                    new Point(0, 0),
                    0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None
                );
                pane.SplitHandle.RaiseEvent(pressedArgs);

                // Simulate pointer moved down by 40 pixels (threshold is 30)
                var movedArgs = new PointerEventArgs(
                    InputElement.PointerMovedEvent,
                    pane.SplitHandle,
                    new Pointer(0, PointerType.Mouse, true),
                    pane,
                    new Point(0, 40),
                    0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other),
                    KeyModifiers.None
                );
                pane.SplitHandle.RaiseEvent(movedArgs);

                // Simulate pointer released to trigger the split
                var releasedArgs = new PointerReleasedEventArgs(
                    pane.SplitHandle,
                    new Pointer(0, PointerType.Mouse, true),
                    pane,
                    new Point(0, 40),
                    0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None,
                    MouseButton.Left
                );
                pane.SplitHandle.RaiseEvent(releasedArgs);

                // Run UI jobs to process the split layout changes
                Dispatcher.UIThread.RunJobs();

                var panesAfter = window.GetLogicalDescendants().OfType<EditorPane>().ToList();
                Assert.Equal(2, panesAfter.Count);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public void TestTabCloseActiveTab()
        {
            var window = new ShellWindow();
            using var engineDoc1 = new SpanCoder.Engine.Document(1, "content1".AsMemory(), "file1.cs");
            using var engineDoc2 = new SpanCoder.Engine.Document(2, "content2".AsMemory(), "file2.cs");
            try
            {
                window.InitializeLayout();
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var pane = window._activePane;
                var doc1 = new ShellWindow.OpenDocument(1, "file1.cs", engineDoc1);
                var doc2 = new ShellWindow.OpenDocument(2, "file2.cs", engineDoc2);
                pane.OpenDocuments.Add(doc1);
                pane.OpenDocuments.Add(doc2);
                window.SwitchToDocument(doc1);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(2, pane.OpenDocuments.Count);
                Assert.Equal(doc1, window._activeDocument);

                Assert.Equal(2, pane.TabsContainer.Children.Count);

                // Get close button for active tab (doc1)
                var firstTab = pane.TabsContainer.Children[0] as Border;
                Assert.NotNull(firstTab);
                var tabContent = firstTab.Child as StackPanel;
                Assert.NotNull(tabContent);
                var closeButton = tabContent.Children.OfType<Button>().First();
                Assert.NotNull(closeButton);

                // Simulate clicking the close button
                closeButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                // Assertions
                Assert.Single(pane.OpenDocuments);
                Assert.Equal(doc2, pane.ActiveDocument);
                Assert.Single(pane.TabsContainer.Children);
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [AvaloniaFact]
        public void ExportIdeInterfaceScreenshot()
        {
            var window = new ShellWindow();
            string sampleCode = "namespace Glacier.Polaris.Core;\n\nusing System;\nusing System.Runtime.Intrinsics;\nusing System.Runtime.Intrinsics.X86;\n\n/// <summary>\n/// High-performance AVX-512 columnar aggregation kernel.\n/// </summary>\npublic static class ColumnarAggregator\n{\n    public static float SumVectorized(ReadOnlySpan<float> data)\n    {\n        Vector512<float> acc = Vector512<float>.Zero;\n        int i = 0;\n        for (; i <= data.Length - 16; i += 16)\n        {\n            acc += Vector512.LoadUnsafe(ref data[i]);\n        }\n        float sum = Vector512.Sum(acc);\n        for (; i < data.Length; i++) sum += data[i];\n        return sum;\n    }\n}\n";
            using var engineDoc = new SpanCoder.Engine.Document(1, sampleCode.AsMemory(), "ColumnarAggregator.cs");
            try
            {
                window.Width = 1280;
                window.Height = 800;
                window.InitializeLayout();

                var pane = window._activePane;
                var doc = new ShellWindow.OpenDocument(1, "ColumnarAggregator.cs", engineDoc);
                pane.OpenDocuments.Add(doc);
                window.SwitchToDocument(doc);

                window.Show();
                Dispatcher.UIThread.RunJobs();

                using var frame = window.CaptureRenderedFrame();
                if (frame != null)
                {
                    bool updateRepoScreenshot = Environment.GetEnvironmentVariable("SPANCODER_UPDATE_SCREENSHOTS") == "1";
                    string outPath;
                    if (updateRepoScreenshot)
                    {
                        string targetDir = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "images"));
                        System.IO.Directory.CreateDirectory(targetDir);
                        outPath = System.IO.Path.Combine(targetDir, "spancoder_ide_interface.png");
                    }
                    else
                    {
                        outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"spancoder_ide_{Guid.NewGuid():N}.png");
                    }

                    try
                    {
                        frame.Save(outPath);
                        Assert.True(System.IO.File.Exists(outPath));
                    }
                    finally
                    {
                        if (!updateRepoScreenshot && System.IO.File.Exists(outPath))
                        {
                            System.IO.File.Delete(outPath);
                        }
                    }
                }
            }
            finally
            {
                CloseShellCleanly(window);
            }
        }

        [Fact]
        public void TestUf2ValidatorAcceptsValidFirmwareAndRejectsZeroedOrMalformedPayloads()
        {
            byte[] validBlock = new byte[512];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(validBlock.AsSpan(0, 4), InstallMicroPythonWindow.Uf2MagicStart0);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(validBlock.AsSpan(4, 4), InstallMicroPythonWindow.Uf2MagicStart1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(validBlock.AsSpan(16, 4), 256u); // payload size
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(validBlock.AsSpan(20, 4), 0u);   // blockNo
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(validBlock.AsSpan(24, 4), 1u);   // numBlocks
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(validBlock.AsSpan(508, 4), InstallMicroPythonWindow.Uf2MagicEnd);
            validBlock[32] = 0xDE;
            validBlock[33] = 0xAD;
            validBlock[34] = 0xBE;
            validBlock[35] = 0xEF;

            Assert.True(InstallMicroPythonWindow.TryValidateUf2Image(validBlock, out int blocks, out string err));
            Assert.Equal(1, blocks);
            Assert.Equal("", err);

            // Zeroed payload must be rejected to protect microcontroller flash
            Array.Clear(validBlock, 32, 256);
            Assert.False(InstallMicroPythonWindow.TryValidateUf2Image(validBlock, out _, out string zeroErr));
            Assert.Contains("blank data", zeroErr, StringComparison.OrdinalIgnoreCase);

            // Non-512-byte buffer must be rejected
            Assert.False(InstallMicroPythonWindow.TryValidateUf2Image(new byte[300], out _, out string sizeErr));
            Assert.Contains("512", sizeErr, StringComparison.OrdinalIgnoreCase);
        }
    }
}

