using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Glacier.Graphics;
using Glacier.Graphics.Raster;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class UiLayoutVisualAndPerfTests
    {
        private static long CiScaledBudgetMs(long localBudgetMs) =>
            string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
                ? localBudgetMs * 3
                : localBudgetMs;

        private const string SampleCSharpCode =
            "namespace Glacier.Polaris.Core;\n\n" +
            "using System;\n" +
            "using System.Runtime.Intrinsics;\n" +
            "using System.Runtime.Intrinsics.X86;\n\n" +
            "/// <summary>\n" +
            "/// High-performance AVX-512 columnar aggregation kernel.\n" +
            "/// </summary>\n" +
            "public static class ColumnarAggregator\n" +
            "{\n" +
            "    public static float SumVectorized(ReadOnlySpan<float> data)\n" +
            "    {\n" +
            "        Vector512<float> acc = Vector512<float>.Zero;\n" +
            "        int i = 0;\n" +
            "        for (; i <= data.Length - 16; i += 16)\n" +
            "        {\n" +
            "            acc += Vector512.LoadUnsafe(ref data[i]);\n" +
            "        }\n" +
            "        float sum = Vector512.Sum(acc);\n" +
            "        for (; i < data.Length; i++) sum += data[i];\n" +
            "        return sum;\n" +
            "    }\n" +
            "}\n";

        private static Rect GetBoundsInWindow(Control control, Window window)
        {
            Point? origin = control.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(origin);
            return new Rect(origin.Value, control.Bounds.Size);
        }

        private static void AssertInsideWindow(Rect rect, Window window, string name, double tolerance = 1.5, double? bottomTolerance = null)
        {
            double maxBottomOverflow = bottomTolerance ?? tolerance;
            Assert.True(rect.Width > 0 && rect.Height > 0, $"{name} must have positive bounds, got {rect}");
            Assert.True(rect.X >= -tolerance, $"{name} X ({rect.X:F1}) clipped left of window");
            Assert.True(rect.Y >= -tolerance, $"{name} Y ({rect.Y:F1}) clipped top of window");
            Assert.True(rect.Right <= window.Bounds.Width + tolerance,
                $"{name} Right ({rect.Right:F1}) exceeds window width ({window.Bounds.Width:F1})");
            Assert.True(rect.Bottom <= window.Bounds.Height + maxBottomOverflow,
                $"{name} Bottom ({rect.Bottom:F1}) exceeds window height ({window.Bounds.Height:F1})");
        }

        private static void AssertStackedVertically(Rect top, Rect bottom, string topName, string bottomName, double tolerance = 1.0)
        {
            Assert.True(top.Bottom <= bottom.Top + tolerance,
                $"{topName} (Bottom={top.Bottom:F1}) overlaps {bottomName} (Top={bottom.Top:F1})");
        }

        private static void AssertStackedHorizontally(Rect left, Rect right, string leftName, string rightName, double tolerance = 1.0)
        {
            Assert.True(left.Right <= right.Left + tolerance,
                $"{leftName} (Right={left.Right:F1}) overlaps {rightName} (Left={right.Left:F1})");
        }

        private static ShellWindow CreateShellWithSampleDoc(double width, double height, out Document doc)
        {
            var window = new ShellWindow
            {
                Width = width,
                Height = height
            };
            window.InitializeLayout();
            doc = new Document(1, SampleCSharpCode.AsMemory(), "ColumnarAggregator.cs");
            var openDoc = new ShellWindow.OpenDocument(1, "ColumnarAggregator.cs", doc);
            window._activePane.OpenDocuments.Add(openDoc);
            window.SwitchToDocument(openDoc);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            return window;
        }

        private static (StackPanel ActivityBar, Grid EditorSplitContainer) LocateWorkspaceRegions(ShellWindow window)
        {
            var workspaceGrid = window._sidebarTabControl.Parent as Grid;
            Assert.NotNull(workspaceGrid);
            var activityBar = workspaceGrid.Children.OfType<StackPanel>().FirstOrDefault(sp => Grid.GetColumn(sp) == 0);
            Assert.NotNull(activityBar);
            var editorSplit = window._editorPaneGrid.Children.OfType<Grid>().FirstOrDefault(g => Grid.GetRow(g) == 0);
            Assert.NotNull(editorSplit);
            return (activityBar, editorSplit);
        }

        // ---------------------------------------------------------------------
        // 1) Layout Geometry & Anti-Clutter Audits
        // ---------------------------------------------------------------------

        [AvaloniaFact]
        public void ShellWindow_LayoutGeometry_MultipleSizes_NonOverlappingAndEditorMajority()
        {
            var sizes = new (double Width, double Height, double MinCanvasWidthShare, double MinEditorHeightShare)[]
            {
                (1280, 800, 0.55, 0.45),
                (1920, 1080, 0.65, 0.55),
                (1024, 700, 0.50, 0.40)
            };

            foreach (var (w, h, minWidthShare, minHeightShare) in sizes)
            {
                ShellWindow? window = null;
                Document? doc = null;
                try
                {
                    window = CreateShellWithSampleDoc(w, h, out doc);
                    var (activityBar, editorSplit) = LocateWorkspaceRegions(window);

                    Rect menuRect = GetBoundsInWindow(window._mainMenu, window);
                    Rect toolbarRect = GetBoundsInWindow(window._toolbarBorder, window);
                    Rect activityRect = GetBoundsInWindow(activityBar, window);
                    Rect sidebarRect = GetBoundsInWindow(window._sidebarTabControl, window);
                    Rect editorPaneRect = GetBoundsInWindow(window._editorPaneGrid, window);
                    Rect editorSplitRect = GetBoundsInWindow(editorSplit, window);
                    Rect canvasRect = GetBoundsInWindow(window.ActiveCanvas, window);
                    Rect bottomRect = GetBoundsInWindow(window._bottomTabControl, window);
                    Rect statusRect = GetBoundsInWindow(window._statusBarGrid, window);

                    AssertInsideWindow(menuRect, window, $"Menu@{w}x{h}");
                    AssertInsideWindow(toolbarRect, window, $"Toolbar@{w}x{h}");
                    AssertInsideWindow(activityRect, window, $"ActivityBar@{w}x{h}");
                    AssertInsideWindow(sidebarRect, window, $"Sidebar@{w}x{h}");
                    AssertInsideWindow(editorPaneRect, window, $"EditorPaneGrid@{w}x{h}");
                    AssertInsideWindow(editorSplitRect, window, $"EditorSplit@{w}x{h}");
                    AssertInsideWindow(canvasRect, window, $"Canvas@{w}x{h}");
                    AssertInsideWindow(bottomRect, window, $"BottomPanel@{w}x{h}");
                    AssertInsideWindow(statusRect, window, $"StatusBar@{w}x{h}");
                    Assert.Equal(Dock.Top, window._bottomTabControl.TabStripPlacement);

                    // Vertical stacking invariants
                    AssertStackedVertically(menuRect, toolbarRect, "Menu", "Toolbar");
                    AssertStackedVertically(toolbarRect, activityRect, "Toolbar", "ActivityBar");
                    AssertStackedVertically(toolbarRect, sidebarRect, "Toolbar", "Sidebar");
                    AssertStackedVertically(toolbarRect, editorPaneRect, "Toolbar", "EditorPaneGrid");
                    AssertStackedVertically(editorSplitRect, bottomRect, "EditorSplit", "BottomPanel");
                    AssertStackedVertically(editorPaneRect, statusRect, "EditorPaneGrid", "StatusBar");
                    AssertStackedVertically(sidebarRect, statusRect, "Sidebar", "StatusBar");

                    // Horizontal stacking invariants
                    AssertStackedHorizontally(activityRect, sidebarRect, "ActivityBar", "Sidebar");
                    AssertStackedHorizontally(sidebarRect, editorPaneRect, "Sidebar", "EditorPaneGrid");

                    // Editor canvas receives generous majority share of workspace area (not squeezed)
                    double workspaceWidth = window.Bounds.Width - activityRect.Width;
                    double workspaceHeight = statusRect.Top - toolbarRect.Bottom;
                    double canvasWidthShare = canvasRect.Width / window.Bounds.Width;
                    double editorHeightShare = editorSplitRect.Height / window.Bounds.Height;
                    double editorAreaShareOfWorkspace = (editorSplitRect.Width * editorSplitRect.Height) / (workspaceWidth * workspaceHeight);

                    Assert.True(canvasWidthShare >= minWidthShare,
                        $"At {w}x{h}, canvas width share {canvasWidthShare:P1} < {minWidthShare:P1}");
                    Assert.True(editorHeightShare >= minHeightShare,
                        $"At {w}x{h}, editor split height share {editorHeightShare:P1} < {minHeightShare:P1}");
                    Assert.True(editorAreaShareOfWorkspace > 0.50,
                        $"At {w}x{h}, editor split must dominate workspace (>50%), got {editorAreaShareOfWorkspace:P1}");
                }
                finally
                {
                    window?.Close();
                    Dispatcher.UIThread.RunJobs();
                    doc?.Dispose();
                }
            }
        }

        [AvaloniaFact]
        public void ShellWindow_DefaultDimensionsAndStatusBarMetadata_CleanAndNonOverlapping()
        {
            ShellWindow? window = null;
            Document? doc = null;
            try
            {
                window = new ShellWindow();
                Assert.Equal(1280, window.Width);
                Assert.Equal(800, window.Height);

                window.InitializeLayout();
                doc = new Document(1, SampleCSharpCode.AsMemory(), "ColumnarAggregator.cs");
                var openDoc = new ShellWindow.OpenDocument(1, "ColumnarAggregator.cs", doc);
                window._activePane.OpenDocuments.Add(openDoc);
                window.SwitchToDocument(openDoc);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal("UTF-8", window._encodingStatusText.Text);
                Assert.Equal("C#", window._languageStatusText.Text);

                Rect statusGridRect = GetBoundsInWindow(window._statusBarGrid, window);
                Rect encodingRect = GetBoundsInWindow(window._encodingStatusText, window);
                Rect langRect = GetBoundsInWindow(window._languageStatusText, window);

                var leftPanel = window._statusBarGrid.Children.OfType<StackPanel>()
                    .FirstOrDefault(sp => Grid.GetColumn(sp) == 0);
                var extPanel = window._statusBarGrid.Children.OfType<StackPanel>()
                    .FirstOrDefault(sp => Grid.GetColumn(sp) == 2);
                Assert.NotNull(leftPanel);
                Assert.NotNull(extPanel);

                var statusText = leftPanel.Children.OfType<TextBlock>().LastOrDefault();
                Assert.NotNull(statusText);

                Rect leftPanelRect = GetBoundsInWindow(leftPanel, window);
                Rect statusTextRect = GetBoundsInWindow(statusText, window);
                Rect extPanelRect = GetBoundsInWindow(extPanel, window);

                Assert.True(encodingRect.Width > 0 && encodingRect.Height > 0, $"Encoding status bounds invalid: {encodingRect}");
                Assert.True(langRect.Width > 0 && langRect.Height > 0, $"Language status bounds invalid: {langRect}");

                Assert.True(encodingRect.X >= statusGridRect.X - 1.0 && encodingRect.Right <= statusGridRect.Right + 1.0);
                Assert.True(encodingRect.Y >= statusGridRect.Y - 1.0 && encodingRect.Bottom <= statusGridRect.Bottom + 1.0);
                Assert.True(langRect.X >= statusGridRect.X - 1.0 && langRect.Right <= statusGridRect.Right + 1.0);
                Assert.True(langRect.Y >= statusGridRect.Y - 1.0 && langRect.Bottom <= statusGridRect.Bottom + 1.0);

                AssertStackedHorizontally(leftPanelRect, encodingRect, "LeftStatusPanel", "EncodingStatus");
                AssertStackedHorizontally(statusTextRect, encodingRect, "StatusBarText", "EncodingStatus");
                AssertStackedHorizontally(encodingRect, langRect, "EncodingStatus", "LanguageStatus");
                AssertStackedHorizontally(langRect, extPanelRect, "LanguageStatus", "StatusBarExtensionPanel");
            }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                doc?.Dispose();
            }
        }

        [AvaloniaFact]
        public async Task ShellWindow_AsyncInitializeAndImmediateClose_FastAndExceptionFree()
        {
            ShellWindow? window = null;
            try
            {
                var sw = Stopwatch.StartNew();
                window = new ShellWindow();
                window.InitializeLayout();
                window.Show();
                window.Close();
                window = null;
                Dispatcher.UIThread.RunJobs();
                sw.Stop();

                long initCloseBudgetMs = CiScaledBudgetMs(3000);
                Assert.True(sw.ElapsedMilliseconds < initCloseBudgetMs,
                    $"Async InitializeLayout + immediate Close exceeded {initCloseBudgetMs}ms budget: {sw.ElapsedMilliseconds}ms");

                // Allow deferred startup tasks (PTY/solution scan) to run and confirm no UI-thread exceptions
                await Task.Delay(60);
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }

        [AvaloniaFact]
        public void ShellWindow_ToolbarAndVisibleControls_CleanAndUncluttered()
        {
            ShellWindow? window = null;
            Document? doc = null;
            try
            {
                window = CreateShellWithSampleDoc(1280, 800, out doc);

                // Toolbar height & button count sanity
                Rect toolbarRect = GetBoundsInWindow(window._toolbarBorder, window);
                Assert.InRange(toolbarRect.Height, 28, 56);

                var toolbarPanel = window._toolbarBorder.Child as StackPanel;
                Assert.NotNull(toolbarPanel);
                var toolbarButtons = toolbarPanel.Children.OfType<Button>().ToList();
                Assert.InRange(toolbarButtons.Count, 3, 10);

                Rect? prevBtnRect = null;
                foreach (var btn in toolbarButtons)
                {
                    Assert.True(btn.IsVisible);
                    Rect r = GetBoundsInWindow(btn, window);
                    Assert.True(r.Width >= 20 && r.Height >= 20, $"Toolbar button too small: {r}");
                    AssertInsideWindow(r, window, "ToolbarButton");
                    if (prevBtnRect.HasValue)
                    {
                        AssertStackedHorizontally(prevBtnRect.Value, r, "PrevToolbarBtn", "NextToolbarBtn");
                    }
                    prevBtnRect = r;
                }

                // No effectively visible interactive control should collapse to 0x0
                var collapsedTabItems = window._sidebarTabControl.Items.OfType<TabItem>().ToHashSet();
                foreach (var ctrl in window.GetVisualDescendants().OfType<Control>())
                {
                    if (!ctrl.IsVisible || !ctrl.IsEffectivelyVisible) continue;
                    if (collapsedTabItems.Contains(ctrl)) continue;
                    if (ctrl is RepeatButton || ctrl.TemplatedParent is ScrollBar) continue;
                    if (ctrl is Button or TextBox or ListBox or ComboBox or TabControl or TextEditorCanvas or Menu)
                    {
                        Assert.True(ctrl.Bounds.Width > 0 && ctrl.Bounds.Height > 0,
                            $"Effectively visible {ctrl.GetType().Name} has zero bounds: {ctrl.Bounds}");
                    }
                }
            }
            finally
            {
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                doc?.Dispose();
            }
        }

        [AvaloniaFact]
        public void KeyDialogs_LayoutGeometry_NonOverlappingAndReasonableBounds()
        {
            ShellWindow? owner = null;
            Document? doc = null;
            var openedDialogs = new List<Window>();

            try
            {
                owner = CreateShellWithSampleDoc(1280, 800, out doc);

                void AuditDialog(Window dialog, double minWidth, double minHeight, string label, double bottomTolerance = 2.0)
                {
                    openedDialogs.Add(dialog);
                    dialog.Show();
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(dialog.Bounds.Width >= minWidth, $"{label} width {dialog.Bounds.Width} < {minWidth}");
                    Assert.True(dialog.Bounds.Height >= minHeight, $"{label} height {dialog.Bounds.Height} < {minHeight}");

                    // Verify visible interactive controls have positive size and sit inside dialog bounds (unless inside a ScrollViewer)
                    foreach (var ctrl in dialog.GetVisualDescendants().OfType<Control>())
                    {
                        if (!ctrl.IsVisible || !ctrl.IsEffectivelyVisible) continue;
                        if (ctrl is RepeatButton || ctrl.TemplatedParent is ScrollBar) continue;
                        if (ctrl is Button or TextBox or CheckBox or ComboBox or ListBox)
                        {
                            bool insideScrollViewer = ctrl.FindAncestorOfType<ScrollViewer>() != null;
                            if (insideScrollViewer)
                            {
                                Assert.True(ctrl.Bounds.Width > 0 && ctrl.Bounds.Height > 0,
                                    $"{label}.{ctrl.GetType().Name} inside ScrollViewer must have positive bounds, got {ctrl.Bounds}");
                            }
                            else
                            {
                                Rect r = GetBoundsInWindow(ctrl, dialog);
                                AssertInsideWindow(r, dialog, $"{label}.{ctrl.GetType().Name}", tolerance: 2.0, bottomTolerance: bottomTolerance);
                            }
                        }
                    }

                    // Verify horizontal button bars do not have overlapping sibling buttons
                    foreach (var sp in dialog.GetVisualDescendants().OfType<StackPanel>())
                    {
                        if (!sp.IsVisible || !sp.IsEffectivelyVisible || sp.Orientation != Orientation.Horizontal) continue;
                        var btns = sp.Children.OfType<Button>().Where(b => b.IsVisible && b.IsEffectivelyVisible).ToList();
                        for (int i = 1; i < btns.Count; i++)
                        {
                            Rect left = GetBoundsInWindow(btns[i - 1], dialog);
                            Rect right = GetBoundsInWindow(btns[i], dialog);
                            AssertStackedHorizontally(left, right, $"{label}.Btn[{i - 1}]", $"{label}.Btn[{i}]");
                        }
                    }

                    dialog.Close();
                    Dispatcher.UIThread.RunJobs();
                    openedDialogs.Remove(dialog);
                }

                AuditDialog(new SettingsWindow(owner), 550, 400, "SettingsWindow");
                AuditDialog(new FindReplaceFilesWindow(owner, showReplace: false), 450, 420, "FindReplaceFilesWindow(Find)");
                AuditDialog(new FindReplaceFilesWindow(owner, showReplace: true), 450, 450, "FindReplaceFilesWindow(Replace)");
                AuditDialog(new RenameDialog("OldSymbolName"), 300, 130, "RenameDialog");
                AuditDialog(new SaveChangesDialog(new List<string> { "Program.cs", "ColumnarAggregator.cs" }), 400, 240, "SaveChangesDialog");
                AuditDialog(new CollabSetupWindow(isHost: true), 360, 260, "CollabSetupWindow(Host)");
                AuditDialog(new CollabSetupWindow(isHost: false), 360, 260, "CollabSetupWindow(Join)");
            }
            finally
            {
                foreach (var dlg in openedDialogs.ToList())
                {
                    try { dlg.Close(); } catch { }
                }
                owner?.Close();
                Dispatcher.UIThread.RunJobs();
                doc?.Dispose();
            }
        }

        // ---------------------------------------------------------------------
        // 2) Visual Rendering, Skia Color Audit & Mojibake/Placeholder Scan
        // ---------------------------------------------------------------------

        [AvaloniaFact]
        public void ShellWindow_VisualRendering_SkiaCapture_DistinctChromeEditorTextAndScreenshotExport()
        {
            ShellWindow? window = null;
            Document? doc = null;
            string? tempPathToDelete = null;

            try
            {
                window = CreateShellWithSampleDoc(1280, 800, out doc);

                using var defaultFrame = window.CaptureRenderedFrame();
                Assert.NotNull(defaultFrame);
                Assert.Equal(1280, defaultFrame.PixelSize.Width);
                Assert.Equal(800, defaultFrame.PixelSize.Height);

                var (distinctColors, hasBrightTextPixels, chromeAvgLuma, editorAvgLuma) = AnalyzeFrameColors(defaultFrame);
                Assert.True(distinctColors >= 12, $"Expected rich multi-color IDE render, found only {distinctColors} distinct colors");
                Assert.True(hasBrightTextPixels, "Expected visible bright text/syntax pixels in rendered IDE");
                Assert.True(Math.Abs(chromeAvgLuma - editorAvgLuma) > 5.0 || distinctColors >= 20,
                    $"Expected visual separation between chrome (luma={chromeAvgLuma:F1}) and editor canvas (luma={editorAvgLuma:F1})");

                // Strict Line 1 unclipped check in the rendered 1280x800 frame + direct Glacier raster check
                Rect canvasRect = GetBoundsInWindow(window.ActiveCanvas, window);
                int line1BrightPixels = CountBrightPixelsInRect(
                    defaultFrame,
                    (int)Math.Ceiling(canvasRect.X + window.ActiveCanvas.GetGutterWidth() + 8),
                    (int)Math.Floor(canvasRect.Y),
                    (int)Math.Floor(canvasRect.Right - 20),
                    (int)Math.Ceiling(canvasRect.Y + window.ActiveCanvas.LineHeight));
                Assert.True(line1BrightPixels >= 15,
                    $"Line 1 of ColumnarAggregator.cs appears clipped at top of editor canvas (bright pixels in top line band: {line1BrightPixels})");

                using (var fb = new LinearFramebuffer(900, 300))
                using (var cpuCanvas = new CpuGraphicsCanvas(fb))
                {
                    window.ActiveCanvas.RenderToGlacierCanvas(cpuCanvas, 900, 300);
                    var pixels = fb.AsRgbaSpan();
                    int textStartX = (int)Math.Ceiling(window.ActiveCanvas.GetGutterWidth() + 8);
                    int bandH = Math.Min(300, (int)Math.Ceiling(window.ActiveCanvas.LineHeight));
                    int rasterLine1Pixels = 0;
                    for (int y = 0; y < bandH; y++)
                    {
                        for (int x = textStartX; x < 900; x++)
                        {
                            var px = pixels[y * 900 + x];
                            if (px.R != 0 || px.G != 0 || px.B != 0) rasterLine1Pixels++;
                        }
                    }
                    Assert.True(rasterLine1Pixels >= 20,
                        $"Direct RenderToGlacierCanvas Line 1 band had only {rasterLine1Pixels} non-black pixels");
                }

                // Activity bar Explorer indicator is active while sidebar is open
                var (activityBar, _) = LocateWorkspaceRegions(window);
                var indicators = activityBar.GetVisualDescendants().OfType<Border>()
                    .Where(b => Math.Abs(b.Width - 3.0) < 0.1)
                    .ToList();
                Assert.Equal(5, indicators.Count);
                Assert.True(indicators[0].IsVisible, "Explorer Activity Bar indicator should be visible when sidebar is expanded");

                string? exportDir = Environment.GetEnvironmentVariable("SPANCODER_AUDIT_SCREENSHOT_DIR");
                if (!string.IsNullOrWhiteSpace(exportDir))
                {
                    Directory.CreateDirectory(exportDir);
                    defaultFrame.Save(Path.Combine(exportDir, "spancoder_audit_default_1280x800.png"));
                }
                else
                {
                    tempPathToDelete = Path.Combine(Path.GetTempPath(), $"spancoder_audit_{Guid.NewGuid():N}.png");
                    defaultFrame.Save(tempPathToDelete);
                    Assert.True(File.Exists(tempPathToDelete));
                    Assert.True(new FileInfo(tempPathToDelete).Length > 1000);
                }

                // Variation: collapsed sidebar + collapsed bottom panel (clean focused editor)
                window.ToggleSidebar();
                window.ToggleBottomPanel();
                Dispatcher.UIThread.RunJobs();

                // Activity bar indicators must all turn off & dim when sidebar is collapsed
                Assert.All(indicators, ind => Assert.False(ind.IsVisible));
                var iconPaths = activityBar.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().ToList();
                Assert.Equal(5, iconPaths.Count);
                Assert.All(iconPaths, p =>
                {
                    var sb = Assert.IsAssignableFrom<ISolidColorBrush>(p.Fill);
                    Assert.Equal(Color.Parse("#858585"), sb.Color);
                });

                using var focusedFrame = window.CaptureRenderedFrame();
                Assert.NotNull(focusedFrame);
                var (focusedDistinct, focusedHasText, _, _) = AnalyzeFrameColors(focusedFrame);
                Assert.True(focusedDistinct >= 8);
                Assert.True(focusedHasText);

                if (!string.IsNullOrWhiteSpace(exportDir))
                {
                    focusedFrame.Save(Path.Combine(exportDir, "spancoder_audit_clean_editor_1280x800.png"));
                }
            }
            finally
            {
                if (tempPathToDelete != null && File.Exists(tempPathToDelete))
                {
                    File.Delete(tempPathToDelete);
                }
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                doc?.Dispose();
            }
        }

        private static (int DistinctColors, bool HasBrightTextPixels, double ChromeAvgLuma, double EditorAvgLuma) AnalyzeFrameColors(
            Avalonia.Media.Imaging.WriteableBitmap frame)
        {
            using var fb = frame.Lock();
            int w = fb.Size.Width;
            int h = fb.Size.Height;
            int stride = fb.RowBytes;
            byte[] buf = new byte[stride * h];
            Marshal.Copy(fb.Address, buf, 0, buf.Length);

            var uniqueColors = new HashSet<int>();
            bool hasBrightText = false;
            double chromeLumaSum = 0;
            int chromeSamples = 0;
            double editorLumaSum = 0;
            int editorSamples = 0;

            for (int y = 0; y < h; y += 2)
            {
                int rowOffset = y * stride;
                for (int x = 0; x < w; x += 2)
                {
                    int idx = rowOffset + x * 4;
                    byte b0 = buf[idx];
                    byte b1 = buf[idx + 1];
                    byte b2 = buf[idx + 2];
                    byte b3 = buf[idx + 3];

                    int packed = (b0 << 24) | (b1 << 16) | (b2 << 8) | b3;
                    uniqueColors.Add(packed);

                    double luma = 0.2126 * b2 + 0.7152 * b1 + 0.0722 * b0;
                    if (b3 > 200 && luma > 130.0)
                    {
                        hasBrightText = true;
                    }

                    // Top chrome strip (menu + toolbar)
                    if (y >= 4 && y <= 55 && x >= 10 && x <= 400)
                    {
                        chromeLumaSum += luma;
                        chromeSamples++;
                    }
                    // Editor canvas region (to the right of sidebar & above bottom panel)
                    else if (y >= 110 && y <= 450 && x >= 310 && x <= 900)
                    {
                        editorLumaSum += luma;
                        editorSamples++;
                    }
                }
            }

            double chromeAvg = chromeSamples > 0 ? chromeLumaSum / chromeSamples : 0;
            double editorAvg = editorSamples > 0 ? editorLumaSum / editorSamples : 0;
            return (uniqueColors.Count, hasBrightText, chromeAvg, editorAvg);
        }

        private static int CountBrightPixelsInRect(
            Avalonia.Media.Imaging.WriteableBitmap frame,
            int x0,
            int y0,
            int x1,
            int y1)
        {
            using var fb = frame.Lock();
            int w = fb.Size.Width;
            int h = fb.Size.Height;
            int stride = fb.RowBytes;
            byte[] buf = new byte[stride * h];
            Marshal.Copy(fb.Address, buf, 0, buf.Length);

            int cx0 = Math.Max(0, x0);
            int cy0 = Math.Max(0, y0);
            int cx1 = Math.Min(w - 1, x1);
            int cy1 = Math.Min(h - 1, y1);
            int count = 0;

            for (int y = cy0; y <= cy1; y++)
            {
                int rowOffset = y * stride;
                for (int x = cx0; x <= cx1; x++)
                {
                    int idx = rowOffset + x * 4;
                    byte b0 = buf[idx];
                    byte b1 = buf[idx + 1];
                    byte b2 = buf[idx + 2];
                    byte b3 = buf[idx + 3];
                    double luma = 0.2126 * b2 + 0.7152 * b1 + 0.0722 * b0;
                    if (b3 > 200 && luma > 80.0)
                    {
                        count++;
                    }
                }
            }
            return count;
        }

        [AvaloniaFact]
        public void UiLabels_MojibakeAndPlaceholderAudit_GuardsAgainstNewArtifacts()
        {
            string[] mojibakeMarkers = { "âš", "ðŸ", "â†", "â–", "â€", "Ã—" };
            string[] debugPlaceholders = { "TODO", "FIXME", "Lorem ipsum", "System.Object", "Avalonia.Controls." };

            ShellWindow? window = null;
            Document? doc = null;
            var dialogs = new List<Window>();

            try
            {
                window = CreateShellWithSampleDoc(1280, 800, out doc);
                window.GetVisualDescendants().OfType<SidebarFileTree>().FirstOrDefault()?.SetRootPath("");
                window._debugToolbar.IsVisible = true;
                Dispatcher.UIThread.RunJobs();

                var allLabels = new List<(string Scope, string Text)>();

                void CollectLabels(Window root, string scope)
                {
                    foreach (var tb in root.GetVisualDescendants().OfType<TextBlock>())
                    {
                        if (tb.IsVisible && !string.IsNullOrEmpty(tb.Text) && tb.FindAncestorOfType<SidebarFileTree>() == null)
                        {
                            allLabels.Add((scope, tb.Text));
                        }
                    }
                    foreach (var btn in root.GetVisualDescendants().OfType<Button>())
                    {
                        if (btn.IsVisible && btn.Content is string s)
                        {
                            Assert.False(string.IsNullOrWhiteSpace(s), $"{scope}: Visible string Button has empty text");
                            allLabels.Add((scope, s));
                        }
                    }
                    foreach (var mi in root.GetLogicalDescendants().OfType<MenuItem>())
                    {
                        if (mi.Header is string h)
                        {
                            Assert.False(string.IsNullOrWhiteSpace(h), $"{scope}: MenuItem has empty Header");
                            allLabels.Add((scope, h));
                        }
                    }
                }

                CollectLabels(window, "ShellWindow");

                var settings = new SettingsWindow(window);
                dialogs.Add(settings);
                settings.Show();
                Dispatcher.UIThread.RunJobs();
                CollectLabels(settings, "SettingsWindow");
                settings.Close();
                dialogs.Remove(settings);

                var find = new FindReplaceFilesWindow(window, true);
                dialogs.Add(find);
                find.Show();
                Dispatcher.UIThread.RunJobs();
                CollectLabels(find, "FindReplaceFilesWindow");
                find.Close();
                dialogs.Remove(find);

                var rename = new RenameDialog("SymbolA");
                dialogs.Add(rename);
                rename.Show();
                Dispatcher.UIThread.RunJobs();
                CollectLabels(rename, "RenameDialog");
                rename.Close();
                dialogs.Remove(rename);

                var saveDlg = new SaveChangesDialog(new List<string> { "File.cs" });
                dialogs.Add(saveDlg);
                saveDlg.Show();
                Dispatcher.UIThread.RunJobs();
                CollectLabels(saveDlg, "SaveChangesDialog");
                saveDlg.Close();
                dialogs.Remove(saveDlg);

                var collab = new CollabSetupWindow(true);
                dialogs.Add(collab);
                collab.Show();
                Dispatcher.UIThread.RunJobs();
                CollectLabels(collab, "CollabSetupWindow");
                collab.Close();
                dialogs.Remove(collab);

                foreach (var (scope, text) in allLabels)
                {
                    foreach (var placeholder in debugPlaceholders)
                    {
                        Assert.DoesNotContain(placeholder, text, StringComparison.OrdinalIgnoreCase);
                    }

                    bool containsMojibake = mojibakeMarkers.Any(m => text.Contains(m, StringComparison.Ordinal));
                    Assert.False(containsMojibake, $"Mojibake label detected in {scope}: '{text}'");
                }
            }
            finally
            {
                foreach (var dlg in dialogs.ToList())
                {
                    try { dlg.Close(); } catch { }
                }
                window?.Close();
                Dispatcher.UIThread.RunJobs();
                doc?.Dispose();
            }
        }

        // ---------------------------------------------------------------------
        // 3) Speed & Responsiveness Budgets
        // ---------------------------------------------------------------------

        [AvaloniaFact]
        public void PerformanceBudgets_StartupTabsTypingScrollingAndCommandPalette()
        {
            ShellWindow? window = null;
            var docs = new List<Document>();

            try
            {
                // Budget 1: ShellWindow init + first layout (< 5000ms)
                var sw = Stopwatch.StartNew();
                window = new ShellWindow { Width = 1280, Height = 800 };
                window.InitializeLayout();
                window.Show();
                Dispatcher.UIThread.RunJobs();
                sw.Stop();
                long startupBudgetMs = CiScaledBudgetMs(5000);
                Assert.True(sw.ElapsedMilliseconds < startupBudgetMs,
                    $"ShellWindow init + first layout exceeded {startupBudgetMs}ms budget: {sw.ElapsedMilliseconds}ms");

                // Budget 2: Open 10 tabs + switch 20 times (< 3000ms)
                var openDocs = new List<ShellWindow.OpenDocument>();
                for (int i = 0; i < 10; i++)
                {
                    var d = new Document(100 + i, $"// Tab {i}\npublic class File{i} {{ }}\n".AsMemory(), $"File{i}.cs");
                    docs.Add(d);
                    openDocs.Add(new ShellWindow.OpenDocument(d.Id, d.FilePath, d));
                }

                sw.Restart();
                foreach (var od in openDocs)
                {
                    window._activePane.OpenDocuments.Add(od);
                    window.SwitchToDocument(od);
                }
                for (int k = 0; k < 20; k++)
                {
                    window.SwitchToDocument(openDocs[k % openDocs.Count]);
                }
                Dispatcher.UIThread.RunJobs();
                sw.Stop();
                Assert.Equal(10, window._activePane.TabsContainer.Children.Count);
                long tabsBudgetMs = CiScaledBudgetMs(3000);
                Assert.True(sw.ElapsedMilliseconds < tabsBudgetMs,
                    $"Opening/switching 10 tabs exceeded {tabsBudgetMs}ms budget: {sw.ElapsedMilliseconds}ms");

                // Budget 3: Rapid typing burst (120 edits through engine IPC + canvas updates, < 3000ms)
                var typingDoc = new Document(999, "public class Burst { }\n".AsMemory(), "Burst.cs");
                docs.Add(typingDoc);
                var engine = new InMemoryBurstEngine(typingDoc);
                window.ConnectEngine(engine);

                var typingOpenDoc = new ShellWindow.OpenDocument(typingDoc.Id, typingDoc.FilePath, typingDoc);
                window._activePane.OpenDocuments.Add(typingOpenDoc);
                window.SwitchToDocument(typingOpenDoc);
                Dispatcher.UIThread.RunJobs();

                int startLen = typingDoc.Length;
                sw.Restart();
                for (int i = 0; i < 120; i++)
                {
                    char ch = (char)('a' + (i % 26));
                    int offset = typingDoc.Length;
                    byte[] msg = new byte[BinaryMessageSerializer.HeaderSize + 4 + 2];
                    BinaryMessageSerializer.WriteInsertText(msg, typingDoc.Id, offset, ch.ToString());
                    engine.Send(msg);
                    if (i % 10 == 0)
                    {
                        Dispatcher.UIThread.RunJobs();
                    }
                }
                Dispatcher.UIThread.RunJobs();
                sw.Stop();
                Assert.Equal(startLen + 120, typingDoc.Length);
                long typingBudgetMs = CiScaledBudgetMs(3000);
                Assert.True(sw.ElapsedMilliseconds < typingBudgetMs,
                    $"Rapid typing burst (120 edits) exceeded {typingBudgetMs}ms budget: {sw.ElapsedMilliseconds}ms");

                // Budget 4: Scrolling a 5,000-line document + Glacier raster rendering (< 3000ms)
                var sb = new StringBuilder(5000 * 48);
                for (int line = 0; line < 5000; line++)
                {
                    sb.Append("public int LineValue_").Append(line).Append(" = ").Append(line).Append(";\n");
                }
                var largeDoc = new Document(1000, sb.ToString().AsMemory(), "Large5000.cs");
                docs.Add(largeDoc);
                var largeOpenDoc = new ShellWindow.OpenDocument(largeDoc.Id, largeDoc.FilePath, largeDoc);
                window._activePane.OpenDocuments.Add(largeOpenDoc);
                window.SwitchToDocument(largeOpenDoc);
                Dispatcher.UIThread.RunJobs();

                using var fb = new LinearFramebuffer(960, 500);
                using var cpuCanvas = new CpuGraphicsCanvas(fb);
                double maxScroll = Math.Max(1000.0, (5000 * window.ActiveCanvas.LineHeight) - 500.0);

                sw.Restart();
                for (int step = 0; step < 50; step++)
                {
                    double targetY = (step % 2 == 0)
                        ? (step / 50.0) * maxScroll
                        : ((50 - step) / 50.0) * maxScroll;
                    window.ActiveCanvas.ScrollY = targetY;
                    window.ActiveCanvas.RenderToGlacierCanvas(cpuCanvas, 960, 500);
                }
                Dispatcher.UIThread.RunJobs();
                sw.Stop();
                long scrollBudgetMs = CiScaledBudgetMs(3000);
                Assert.True(sw.ElapsedMilliseconds < scrollBudgetMs,
                    $"5,000-line scroll + render burst exceeded {scrollBudgetMs}ms budget: {sw.ElapsedMilliseconds}ms");

                // Budget 5: Command Palette filtering across 1,000 items & 20 queries (< 2000ms)
                var paletteItems = Enumerable.Range(0, 1000)
                    .Select(i => new SearchItem($"CommandAction_{i:D4}", $"src/Module{i % 25}/File{i}.cs", "Ctrl+K", "Action", i))
                    .ToList();

                window.CommandPalette.ShowCustom("Perf filter test...", paletteItems, _ => { });
                Dispatcher.UIThread.RunJobs();

                sw.Restart();
                string[] queries = { "Command", "Action_05", "Module12", "File99", "00", "999", "", "Action_0", "Module3", "File42" };
                for (int i = 0; i < 20; i++)
                {
                    window.CommandPalette.SearchBox.Text = queries[i % queries.Length];
                    Dispatcher.UIThread.RunJobs();
                }
                window.CommandPalette.SearchBox.Text = "CommandAction_0555";
                Dispatcher.UIThread.RunJobs();
                sw.Stop();

                Assert.Single(window.CommandPalette.FilteredItems);
                Assert.Equal("CommandAction_0555", window.CommandPalette.FilteredItems[0].DisplayName);
                long paletteBudgetMs = CiScaledBudgetMs(2000);
                Assert.True(sw.ElapsedMilliseconds < paletteBudgetMs,
                    $"Command Palette filtering exceeded {paletteBudgetMs}ms budget: {sw.ElapsedMilliseconds}ms");
            }
            finally
            {
                if (window != null)
                {
                    foreach (var od in window._activePane.OpenDocuments)
                    {
                        od.IsDirty = false;
                    }
                    window.Close();
                }
                Dispatcher.UIThread.RunJobs();
                foreach (var d in docs) d.Dispose();
            }
        }

        // ---------------------------------------------------------------------
        // 4) Non-Blocking UI Process Audit (Static Guard + Runtime Heartbeat)
        // ---------------------------------------------------------------------

        [Fact]
        public void StaticAudit_NoNewUiThreadBlockingCallsInShell()
        {
            string shellDir = FindShellSourceDirectory();
            string binSegment = $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";
            string objSegment = $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}";
            var files = Directory.GetFiles(shellDir, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains(binSegment, StringComparison.OrdinalIgnoreCase) &&
                            !f.Contains(objSegment, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            Assert.NotEmpty(files);

            // Critical startup, input, and async-remediated files must have ZERO blocking calls
            var strictZeroBlockingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "ShellWindow.cs",
                "ShellWindow.Layout.cs",
                "ShellWindow.DocumentsAndEditing.cs",
                "ShellLayoutManager.cs",
                "EditorPane.cs",
                "CommandPalette.cs",
                "CollabClient.cs",
                "CollabServer.cs",
                "TextEditorCanvas.cs",
                "TextEditorCanvas.InputAndNative.cs",
                "TextEditorCanvas.Rendering.cs",
                "TextEditorCanvas.FoldingAndSearch.cs",
                "TextEditorCanvas.VimAndSelection.cs",
                "SettingsWindow.cs",
                "FindReplaceFilesWindow.cs"
            };

            // Only bounded background wait remains in ShellWindow.Features.cs (Task.Run CheckWslOllama WaitForExit(5000))
            var legacyBlockingCaps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["ShellWindow.Features.cs"] = 1
            };

            // Exclude non-blocking SemaphoreSlim.Wait(0) try-enter checks
            var blockingPattern = new Regex(
                @"(\.Wait\s*\((?!\s*0\s*\))|\.GetAwaiter\s*\(\s*\)\.GetResult\s*\(|Thread\.Sleep\s*\(|\.WaitForExit\s*\()",
                RegexOptions.Compiled);

            var taskResultPattern = new Regex(@"(?<!dialog)\.Result\b", RegexOptions.Compiled);

            var stringLiteralPattern = new Regex(@"""(?:\\.|[^""\\])*""", RegexOptions.Compiled);

            foreach (var file in files)
            {
                string fileName = Path.GetFileName(file);
                string[] lines = File.ReadAllLines(file);
                var hits = new List<string>();

                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;

                    string codeWithoutStrings = stringLiteralPattern.Replace(line, "\"\"");
                    if (blockingPattern.IsMatch(codeWithoutStrings) || taskResultPattern.IsMatch(codeWithoutStrings))
                    {
                        hits.Add($"{fileName}:{i + 1}: {trimmed}");
                    }
                }

                if (strictZeroBlockingFiles.Contains(fileName))
                {
                    Assert.True(hits.Count == 0,
                        $"Critical UI/input file {fileName} must have ZERO blocking calls, found:\n{string.Join("\n", hits)}");
                }
                else if (legacyBlockingCaps.TryGetValue(fileName, out int maxAllowed))
                {
                    Assert.True(hits.Count <= maxAllowed,
                        $"{fileName} exceeded legacy blocking call cap ({hits.Count} > {maxAllowed}):\n{string.Join("\n", hits)}");
                }
                else
                {
                    Assert.True(hits.Count == 0,
                        $"Unexpected blocking call introduced in {fileName}:\n{string.Join("\n", hits)}");
                }
            }
        }

        [AvaloniaFact]
        public void RuntimeUiThreadResponsiveness_HeartbeatCallbacksDuringLifecycle()
        {
            ShellWindow? window = null;
            var docs = new List<Document>();

            try
            {
                int heartbeatCount = 0;
                var phaseSw = Stopwatch.StartNew();

                Dispatcher.UIThread.Post(() => heartbeatCount++, DispatcherPriority.Background);
                window = new ShellWindow { Width = 1280, Height = 800 };
                window.InitializeLayout();
                window.Show();
                Dispatcher.UIThread.Post(() => heartbeatCount++, DispatcherPriority.Normal);
                Dispatcher.UIThread.RunJobs();
                phaseSw.Stop();

                Assert.Equal(2, heartbeatCount);
                long layoutHeartbeatBudgetMs = CiScaledBudgetMs(5000);
                Assert.True(phaseSw.ElapsedMilliseconds < layoutHeartbeatBudgetMs,
                    $"UI thread stalled during InitializeLayout: {phaseSw.ElapsedMilliseconds}ms (budget {layoutHeartbeatBudgetMs}ms)");

                // Open 5 docs + toggle panels + switch tabs while pumping heartbeats
                phaseSw.Restart();
                for (int i = 0; i < 5; i++)
                {
                    var d = new Document(200 + i, $"class C{i} {{ }}\n".AsMemory(), $"C{i}.cs");
                    docs.Add(d);
                    var od = new ShellWindow.OpenDocument(d.Id, d.FilePath, d);
                    window._activePane.OpenDocuments.Add(od);
                    window.SwitchToDocument(od);
                    Dispatcher.UIThread.Post(() => heartbeatCount++, DispatcherPriority.Background);
                }

                window.ToggleSidebar();
                Dispatcher.UIThread.Post(() => heartbeatCount++, DispatcherPriority.Background);
                window.ToggleBottomPanel();
                Dispatcher.UIThread.Post(() => heartbeatCount++, DispatcherPriority.Background);
                window.ToggleSidebar();
                window.ToggleBottomPanel();
                Dispatcher.UIThread.RunJobs();
                phaseSw.Stop();

                Assert.Equal(9, heartbeatCount);
                long phaseHeartbeatBudgetMs = CiScaledBudgetMs(2500);
                Assert.True(phaseSw.ElapsedMilliseconds < phaseHeartbeatBudgetMs,
                    $"UI thread stalled during file open / panel toggle phase: {phaseSw.ElapsedMilliseconds}ms (budget {phaseHeartbeatBudgetMs}ms)");

                // Clean close responsiveness
                phaseSw.Restart();
                Dispatcher.UIThread.Post(() => heartbeatCount++, DispatcherPriority.Background);
                window.Close();
                window = null;
                Dispatcher.UIThread.RunJobs();
                phaseSw.Stop();

                Assert.Equal(10, heartbeatCount);
                long closeHeartbeatBudgetMs = CiScaledBudgetMs(2000);
                Assert.True(phaseSw.ElapsedMilliseconds < closeHeartbeatBudgetMs,
                    $"UI thread stalled during window close: {phaseSw.ElapsedMilliseconds}ms (budget {closeHeartbeatBudgetMs}ms)");
            }
            finally
            {
                if (window != null)
                {
                    foreach (var od in window._activePane.OpenDocuments)
                    {
                        od.IsDirty = false;
                    }
                    window.Close();
                }
                Dispatcher.UIThread.RunJobs();
                foreach (var d in docs) d.Dispose();
            }
        }

        private static string FindShellSourceDirectory()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "src", "SpanCoder.Shell");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                dir = Path.GetDirectoryName(dir);
            }
            throw new DirectoryNotFoundException("Could not locate src/SpanCoder.Shell from test base directory.");
        }

        private sealed class InMemoryBurstEngine : IEngineConnection
        {
            private readonly Document _doc;

            public InMemoryBurstEngine(Document doc)
            {
                _doc = doc;
            }

            public event Action<byte[]>? MessageReceived;

            public IDocumentView? GetDocument(int documentId) => documentId == _doc.Id ? _doc : null;

            public void Send(byte[] message)
            {
                if (!BinaryMessageSerializer.TryParseHeader(message, out var header)) return;
                if (header.Type == MessageTypes.InsertText)
                {
                    string text = BinaryMessageSerializer.ParseInsertText(message, out int docId, out int offset).ToString();
                    if (docId == _doc.Id)
                    {
                        _doc.Insert(offset, text);
                        byte[] changed = new byte[BinaryMessageSerializer.HeaderSize + sizeof(int) * 2 + text.Length * sizeof(char)];
                        BinaryMessageSerializer.WriteDocumentChanged(changed, docId, offset, text.Length, 0, text.AsSpan());
                        MessageReceived?.Invoke(changed);
                    }
                }
            }
        }
    }
}
