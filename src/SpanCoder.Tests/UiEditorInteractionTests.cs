using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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
using Glacier.Graphics;
using Glacier.Graphics.Raster;
using SpanCoder.Contracts;
using SpanCoder.Engine;
using SpanCoder.Shell;
using Xunit;

namespace SpanCoder.Tests
{
    public class UiEditorInteractionTests
    {
        private sealed class TestCanvas : TextEditorCanvas
        {
            public void TriggerKeyDown(KeyEventArgs e) => OnKeyDown(e);
            public void TriggerTextInput(TextInputEventArgs e) => OnTextInput(e);
            public void TriggerPointerPressed(PointerPressedEventArgs e) => OnPointerPressed(e);
            public void TriggerPointerWheelChanged(PointerWheelEventArgs e) => OnPointerWheelChanged(e);
        }

        private static ShellWindow CreateShellWithEngine(out EngineHost engine, out string tempDir)
        {
            tempDir = Path.Combine(Path.GetTempPath(), "spancoder_ed_ux_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            engine = new EngineHost();
            engine.Start();

            var window = new ShellWindow();
            window.InitializeLayout();
            window.ConnectEngine(engine);
            window.Width = 1024;
            window.Height = 720;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            return window;
        }

        private static void CloseShellCleanly(ShellWindow? window, EngineHost? engine, string? tempDir)
        {
            if (window != null)
            {
                try
                {
                    foreach (var pane in window.GetLogicalDescendants().OfType<EditorPane>())
                    {
                        foreach (var doc in pane.OpenDocuments)
                        {
                            doc.IsDirty = false;
                        }
                    }
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
                catch
                {
                    // Ensure teardown continues to stop engine and delete temp files
                }
            }

            try
            {
                engine?.Stop();
            }
            catch
            {
                // Best effort cleanup
            }

            if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }

        private static bool WaitForCondition(Func<bool> condition, int timeoutMs = 3000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                if (condition())
                {
                    return true;
                }
                Thread.Sleep(5);
            }
            Dispatcher.UIThread.RunJobs();
            return condition();
        }

        private static bool WaitForUiSync(
            ShellWindow window,
            long previousSyncVersion,
            Func<bool>? extraCondition = null,
            int timeoutMs = 3000) =>
            WaitForCondition(
                () => window.DocumentUiSyncVersion > previousSyncVersion &&
                      (extraCondition == null || extraCondition()),
                timeoutMs);

        private static string CreateTempFile(string dir, string fileName, string content)
        {
            string path = Path.Combine(dir, fileName);
            File.WriteAllText(path, content);
            return path;
        }

        private static string GetStatusBarText(ShellWindow window)
        {
            var leftPanel = window._statusBarGrid.Children.OfType<StackPanel>().FirstOrDefault();
            return leftPanel?.Children.OfType<TextBlock>().LastOrDefault()?.Text ?? "";
        }

        private static KeyEventArgs MakeKeyDown(Key key, KeyModifiers modifiers = KeyModifiers.None) =>
            new()
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key,
                KeyModifiers = modifiers,
                Route = RoutingStrategies.Bubble
            };

        private static TextInputEventArgs MakeTextInput(string text) =>
            new()
            {
                RoutedEvent = InputElement.TextInputEvent,
                Text = text,
                Route = RoutingStrategies.Bubble
            };

        private static PointerPressedEventArgs MakePointerPressed(
            Control target,
            Point pos,
            bool rightButton = false,
            int clickCount = 1,
            KeyModifiers modifiers = KeyModifiers.None)
        {
            var props = rightButton
                ? new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed)
                : new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);

            return new PointerPressedEventArgs(
                target,
                new Pointer(0, PointerType.Mouse, true),
                target,
                pos,
                0,
                props,
                modifiers,
                clickCount);
        }

        private static (Button ToggleReplace, TextBox FindInput, ToggleButton MatchCaseBtn, ToggleButton WholeWordBtn, ToggleButton RegexBtn, TextBlock StatusLabel, Button PrevBtn, Button NextBtn, Button CloseBtn, Grid ReplaceRow, TextBox ReplaceInput, Button ReplaceBtn, Button ReplaceAllBtn)
            GetFindReplaceParts(FindReplaceOverlay overlay)
        {
            var mainLayout = Assert.IsType<Grid>(overlay.Child);
            var findGrid = Assert.IsType<Grid>(mainLayout.Children[0]);
            var replaceRow = Assert.IsType<Grid>(mainLayout.Children[1]);

            var findButtons = findGrid.Children.OfType<Button>().Where(b => b is not ToggleButton).ToList();
            var toggleButtons = findGrid.Children.OfType<ToggleButton>().ToList();
            var findInput = findGrid.Children.OfType<TextBox>().Single();
            var statusLabel = findGrid.Children.OfType<TextBlock>().Single();

            var replaceInput = replaceRow.Children.OfType<TextBox>().Single();
            var replaceButtons = replaceRow.Children.OfType<Button>().ToList();

            return (
                ToggleReplace: findButtons[0],
                FindInput: findInput,
                MatchCaseBtn: toggleButtons[0],
                WholeWordBtn: toggleButtons[1],
                RegexBtn: toggleButtons[2],
                StatusLabel: statusLabel,
                PrevBtn: findButtons[1],
                NextBtn: findButtons[2],
                CloseBtn: findButtons[3],
                ReplaceRow: replaceRow,
                ReplaceInput: replaceInput,
                ReplaceBtn: replaceButtons[0],
                ReplaceAllBtn: replaceButtons[1]);
        }

        private static Button GetTabCloseButton(EditorPane pane, int tabIndex)
        {
            var tabBorder = Assert.IsAssignableFrom<Border>(pane.TabsContainer.Children[tabIndex]);
            var stack = Assert.IsType<StackPanel>(tabBorder.Child);
            return stack.Children.OfType<Button>().Single();
        }

        private static string GetTabLabelText(EditorPane pane, int tabIndex)
        {
            var tabBorder = Assert.IsAssignableFrom<Border>(pane.TabsContainer.Children[tabIndex]);
            var stack = Assert.IsType<StackPanel>(tabBorder.Child);
            return stack.Children.OfType<TextBlock>().Single().Text ?? "";
        }

        // =====================================================================
        // 1) Text area input, editing, clipboard, navigation, undo/redo, dirty
        // =====================================================================

        [AvaloniaFact]
        public async Task TextInput_AsciiUnicodeTabsAndEnterAutoIndent_RoundTripsAndTracksDirtyState()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string filePath = CreateTempFile(tempDir, "edit.cs", "    start");

                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var doc = window._activeDocument;
                Assert.NotNull(doc);
                Assert.False(doc.IsDirty);
                Assert.Equal("edit.cs", GetTabLabelText(window._activePane, 0));

                var canvas = window.ActiveCanvas;
                canvas.MoveCaret(0, 9); // End of "    start"

                // Type ASCII + Unicode + Tab via TextInput
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeTextInput(" abc 日本語 🚀\t"));
                Assert.True(WaitForUiSync(window, syncBefore, () => doc.IsDirty && window.GetDocumentText(canvas.Document!).Contains("日本語 🚀\t", StringComparison.Ordinal)));

                Assert.True(doc.IsDirty);
                Assert.Equal("edit.cs*", GetTabLabelText(window._activePane, 0));

                // Press Enter -> auto-indents with 4 leading spaces from line 0
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Enter));
                Assert.True(WaitForUiSync(window, syncBefore, () => canvas.Document!.GetLineCount() == 2));

                string fullText = window.GetDocumentText(canvas.Document!);
                Assert.Equal("    start abc 日本語 🚀\t\n    ", fullText);
                Assert.Equal(1, canvas.CaretLine);
                Assert.Equal(4, canvas.CaretCol);
                Assert.Contains("Line: 2, Col: 5", GetStatusBarText(window), StringComparison.Ordinal);

                // Save clears dirty flag and writes updated content to disk
                await window.SaveFileAsync();
                Dispatcher.UIThread.RunJobs();

                Assert.False(doc.IsDirty);
                Assert.Equal("edit.cs", GetTabLabelText(window._activePane, 0));
                Assert.Equal("    start abc 日本語 🚀\t\n    ", File.ReadAllText(filePath));
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void BackspaceAndDelete_LineStartLineEndAndEmptyDoc_BehaveSafely()
        {
            // Empty document resilience: Backspace and Delete must not fire deletes or throw
            var emptyCanvas = new TestCanvas();
            using var emptyDoc = new Document(1, ReadOnlyMemory<char>.Empty, "empty.txt");
            emptyCanvas.Document = emptyDoc;
            emptyCanvas.MoveCaret(0, 0);

            int deleteCalls = 0;
            emptyCanvas.TextDeleteReceived += (_, _) => deleteCalls++;

            emptyCanvas.TriggerKeyDown(MakeKeyDown(Key.Back));
            emptyCanvas.TriggerKeyDown(MakeKeyDown(Key.Delete));
            Assert.Equal(0, deleteCalls);
            Assert.Equal(0, emptyCanvas.CaretAbsoluteOffset);

            // Multi-line document: Backspace at line start, Delete at line end and doc end
            var canvas = new TestCanvas();
            using var doc = new Document(2, "abc\ndef".AsMemory(), "lines.txt");
            canvas.Document = doc;

            var deletes = new List<(int Offset, int Len)>();
            canvas.TextDeleteReceived += (offset, len) => deletes.Add((offset, len));

            // Backspace at line 1, col 0 -> deletes newline at offset 3
            canvas.MoveCaret(1, 0);
            Assert.Equal(4, canvas.CaretAbsoluteOffset);
            canvas.TriggerKeyDown(MakeKeyDown(Key.Back));
            Assert.Single(deletes);
            Assert.Equal((3, 1), deletes[0]);

            // Delete at end of line 0 (col 3) -> deletes newline at offset 3
            deletes.Clear();
            canvas.MoveCaret(0, 3);
            canvas.TriggerKeyDown(MakeKeyDown(Key.Delete));
            Assert.Single(deletes);
            Assert.Equal((3, 1), deletes[0]);

            // Delete at very end of document -> no delete emitted
            deletes.Clear();
            canvas.MoveCaret(1, 3);
            Assert.Equal(doc.Length, canvas.CaretAbsoluteOffset);
            canvas.TriggerKeyDown(MakeKeyDown(Key.Delete));
            Assert.Empty(deletes);
        }

        [AvaloniaFact]
        public async Task CutCopyPaste_AndSelectionReplaceOnPaste_UpdatesDocumentViaEngine()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string filePath = CreateTempFile(tempDir, "clip.txt", "alpha beta gamma");
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var canvas = window.ActiveCanvas;
                Assert.NotNull(window.Clipboard);

                // Copy "beta" (offset 6, len 4)
                canvas.SetSelection(6, 10);
                await window.ExecuteCopyAsync();
                Assert.Equal("beta", await window.Clipboard.GetTextAsync());
                Assert.Equal("alpha beta gamma", window.GetDocumentText(canvas.Document!));

                // Cut "beta"
                syncBefore = window.DocumentUiSyncVersion;
                await window.ExecuteCutAsync();
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "alpha  gamma"));
                Assert.True(window._activeDocument!.IsDirty);

                // Selection-replace on Paste: select "gamma" (offset 7..12) and paste "OMEGA"
                await window.Clipboard.SetTextAsync("OMEGA");
                canvas.SetSelection(7, 12);
                syncBefore = window.DocumentUiSyncVersion;
                await window.ExecutePasteAsync();
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "alpha  OMEGA"));

                // Paste at caret without selection (caret at index 6 between the two spaces -> "alpha mid  OMEGA")
                canvas.ClearSelection();
                canvas.MoveCaret(0, 6);
                await window.Clipboard.SetTextAsync("mid ");
                syncBefore = window.DocumentUiSyncVersion;
                await window.ExecutePasteAsync();
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "alpha mid  OMEGA"));
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void CaretNavigation_HomeEndPageUpDownCtrlAAndTab_WorkAndReplaceSelection()
        {
            var canvas = new TestCanvas();
            using var doc = new Document(1, "short\nlonger line here\nend".AsMemory(), "nav.txt");
            canvas.Document = doc;

            // Clamping out-of-bounds MoveCaret
            canvas.MoveCaret(999, 999);
            Assert.Equal(2, canvas.CaretLine);
            Assert.Equal(3, canvas.CaretCol);

            canvas.MoveCaret(-5, -10);
            Assert.Equal(0, canvas.CaretLine);
            Assert.Equal(0, canvas.CaretCol);

            // Left at line start wraps to end of previous line; Right at line end wraps to next line start
            canvas.MoveCaret(1, 0);
            canvas.TriggerKeyDown(MakeKeyDown(Key.Left));
            Assert.Equal(0, canvas.CaretLine);
            Assert.Equal(5, canvas.CaretCol);

            canvas.TriggerKeyDown(MakeKeyDown(Key.Right));
            Assert.Equal(1, canvas.CaretLine);
            Assert.Equal(0, canvas.CaretCol);

            // End & Home on line 1
            canvas.TriggerKeyDown(MakeKeyDown(Key.End));
            Assert.Equal(1, canvas.CaretLine);
            Assert.Equal(16, canvas.CaretCol);

            canvas.TriggerKeyDown(MakeKeyDown(Key.Home));
            Assert.Equal(1, canvas.CaretLine);
            Assert.Equal(0, canvas.CaretCol);

            // Ctrl+End & Ctrl+Home
            canvas.TriggerKeyDown(MakeKeyDown(Key.End, KeyModifiers.Control));
            Assert.Equal(2, canvas.CaretLine);
            Assert.Equal(3, canvas.CaretCol);

            canvas.TriggerKeyDown(MakeKeyDown(Key.Home, KeyModifiers.Control));
            Assert.Equal(0, canvas.CaretLine);
            Assert.Equal(0, canvas.CaretCol);

            // PageDown & PageUp
            canvas.TriggerKeyDown(MakeKeyDown(Key.PageDown));
            Assert.Equal(2, canvas.CaretLine);
            canvas.TriggerKeyDown(MakeKeyDown(Key.PageUp));
            Assert.Equal(0, canvas.CaretLine);

            // Moving Down from col 10 on line 1 clamps to col 3 on line 2 ("end")
            canvas.MoveCaret(1, 10);
            canvas.TriggerKeyDown(MakeKeyDown(Key.Down));
            Assert.Equal(2, canvas.CaretLine);
            Assert.Equal(3, canvas.CaretCol);

            // Shift+Left creates selection backwards
            canvas.TriggerKeyDown(MakeKeyDown(Key.Left, KeyModifiers.Shift));
            canvas.TriggerKeyDown(MakeKeyDown(Key.Left, KeyModifiers.Shift));
            Assert.True(canvas.HasSelection(out int selStart, out int selLen));
            Assert.Equal(2, selLen);
            Assert.Equal("nd", canvas.GetSelectedText(out _, out _));
            Assert.True(selStart > 0);

            // Plain arrow clears selection
            canvas.TriggerKeyDown(MakeKeyDown(Key.Left));
            Assert.False(canvas.HasSelection(out _, out _));

            // Ctrl+A selects entire document
            canvas.TriggerKeyDown(MakeKeyDown(Key.A, KeyModifiers.Control));
            Assert.True(canvas.HasSelection(out int allStart, out int allLen));
            Assert.Equal(0, allStart);
            Assert.Equal(doc.Length, allLen);

            // Backspace with active selection deletes entire selection range
            (int Offset, int Len)? deleted = null;
            canvas.TextDeleteReceived += (o, l) => deleted = (o, l);
            canvas.TriggerKeyDown(MakeKeyDown(Key.Back));
            Assert.Equal((0, doc.Length), deleted);
            Assert.False(canvas.HasSelection(out _, out _));

            // Typing over active selection emits replacement edit for selection range
            canvas.SetSelection(0, 5);
            TextEdit[]? batchEdits = null;
            canvas.BatchEditReceived += edits => batchEdits = edits;
            canvas.TriggerTextInput(MakeTextInput("Z"));
            Assert.NotNull(batchEdits);
            Assert.Single(batchEdits);
            Assert.Equal(0, batchEdits[0].Offset);
            Assert.Equal(5, batchEdits[0].DeleteLength);
            Assert.Equal("Z", batchEdits[0].Text);

            // Tab in Insert mode inserts spaces per editor.tabSize and marks Handled=true
            string? tabInserted = null;
            canvas.TextInputReceived += (_, txt) => tabInserted = txt;
            var tabArgs = MakeKeyDown(Key.Tab);
            canvas.TriggerKeyDown(tabArgs);
            Assert.True(tabArgs.Handled);
            int expectedTabSize = Math.Clamp(SettingsManager.Get<int>("editor.tabSize", 4), 1, 16);
            Assert.Equal(new string(' ', expectedTabSize), tabInserted);
        }

        [AvaloniaFact]
        public void UndoRedoEvents_VimNormalModeFiresBoundariesWithoutException()
        {
            string prevVim = SettingsManager.Get("editor.vimEnabled");
            try
            {
                SettingsManager.Set("editor.vimEnabled", "false");
                var canvas = new TestCanvas();
                using var doc = new Document(1, "abc".AsMemory(), "undo.txt");
                canvas.Document = doc;

                // Unsubscribed invocation must be null-safe
                SettingsManager.Set("editor.vimEnabled", "true");
                Dispatcher.UIThread.RunJobs();
                Assert.True(canvas.VimEnabled);
                Assert.Equal(VimMode.Normal, canvas.VimMode);

                canvas.TriggerKeyDown(MakeKeyDown(Key.U));
                canvas.TriggerKeyDown(MakeKeyDown(Key.R, KeyModifiers.Control));

                // Subscribed event counts
                int undoCount = 0;
                int redoCount = 0;
                canvas.UndoRequested += () => undoCount++;
                canvas.RedoRequested += () => redoCount++;

                canvas.TriggerKeyDown(MakeKeyDown(Key.U));
                canvas.TriggerKeyDown(MakeKeyDown(Key.U, KeyModifiers.Control));
                canvas.TriggerKeyDown(MakeKeyDown(Key.R, KeyModifiers.Control));

                Assert.Equal(1, undoCount);
                Assert.Equal(2, redoCount);
            }
            finally
            {
                SettingsManager.Set("editor.vimEnabled", string.IsNullOrEmpty(prevVim) ? "false" : prevVim);
                Dispatcher.UIThread.RunJobs();
            }
        }

        // =====================================================================
        // 2) Find & Replace Overlay (FindReplaceOverlay)
        // =====================================================================

        [AvaloniaFact]
        public void FindReplaceOverlay_OpenToggleSelectionPrefillAndClose_WorkCorrectly()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string filePath = CreateTempFile(tempDir, "find_ui.txt", "first target line\nsecond line");
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                // Open via Edit.Find on unselected last line -> must NOT prefill entire last line
                window.ActiveCanvas.ClearSelection();
                window.ActiveCanvas.MoveCaret(1, 2);
                window.ExecuteCommand("Edit.Find");
                Dispatcher.UIThread.RunJobs();

                var overlay = window._activePane.FindReplaceOverlay;
                Assert.NotNull(overlay);
                Assert.True(overlay.IsVisible);

                var parts = GetFindReplaceParts(overlay);
                Assert.Equal("", parts.FindInput.Text ?? "");
                Assert.False(parts.ReplaceRow.IsVisible);
                Assert.Equal("▸", parts.ToggleReplace.Content as string);

                // Toggle replace row on via button click
                parts.ToggleReplace.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(parts.ReplaceRow.IsVisible);
                Assert.Equal("▾", parts.ToggleReplace.Content as string);

                // Close via Escape key on find input -> clears search matches & hides overlay
                parts.FindInput.Text = "target";
                Dispatcher.UIThread.RunJobs();
                Assert.Single(window.ActiveCanvas.SearchMatches);

                parts.FindInput.RaiseEvent(MakeKeyDown(Key.Escape));
                Dispatcher.UIThread.RunJobs();
                Assert.False(overlay.IsVisible);
                Assert.Empty(window.ActiveCanvas.SearchMatches);

                // Open via Edit.Replace with an active single-line selection -> prefills Find input
                window.ActiveCanvas.SetSelection(6, 12); // "target"
                window.ExecuteCommand("Edit.Replace");
                Dispatcher.UIThread.RunJobs();

                Assert.True(overlay.IsVisible);
                Assert.True(parts.ReplaceRow.IsVisible);
                Assert.Equal("target", parts.FindInput.Text);
                Assert.Equal("1 of 1", parts.StatusLabel.Text);

                // Close via Close ("✕") button
                parts.CloseBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.False(overlay.IsVisible);
                Assert.Empty(window.ActiveCanvas.SearchMatches);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void FindReplaceOverlay_NavigationReplaceAndReplaceAll_UpdateMatchesAndDocument()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string filePath = CreateTempFile(tempDir, "replace.txt", "foo one foo two FOO");
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var canvas = window.ActiveCanvas;
                canvas.MoveCaret(0, 0);

                window.ExecuteCommand("Edit.Replace");
                Dispatcher.UIThread.RunJobs();

                var overlay = window._activePane.FindReplaceOverlay!;
                var parts = GetFindReplaceParts(overlay);

                // Case-insensitive find matches all 3 occurrences
                parts.FindInput.Text = "foo";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, canvas.SearchMatches.Count);
                Assert.Equal(0, canvas.ActiveSearchMatchIndex);
                Assert.Equal("1 of 3", parts.StatusLabel.Text);

                // Enter -> Next match (2 of 3)
                parts.FindInput.RaiseEvent(MakeKeyDown(Key.Enter));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, canvas.ActiveSearchMatchIndex);
                Assert.Equal("2 of 3", parts.StatusLabel.Text);
                Assert.Equal(8, canvas.CaretAbsoluteOffset);

                // Shift+Enter -> Prev match (back to 1 of 3)
                parts.FindInput.RaiseEvent(MakeKeyDown(Key.Enter, KeyModifiers.Shift));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, canvas.ActiveSearchMatchIndex);
                Assert.Equal("1 of 3", parts.StatusLabel.Text);

                // Click Prev ("↑") wraps around to last match (3 of 3); Click Next ("↓") wraps to 1 of 3
                parts.PrevBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, canvas.ActiveSearchMatchIndex);
                Assert.Equal("3 of 3", parts.StatusLabel.Text);

                parts.NextBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, canvas.ActiveSearchMatchIndex);
                Assert.Equal("1 of 3", parts.StatusLabel.Text);

                // Replace current active match (index 0) with "qux" -> search matches & status auto-refresh
                parts.ReplaceInput.Text = "qux";
                syncBefore = window.DocumentUiSyncVersion;
                parts.ReplaceBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(WaitForUiSync(window, syncBefore, () =>
                    window.GetDocumentText(canvas.Document!) == "qux one foo two FOO" &&
                    canvas.SearchMatches.Count == 2 &&
                    parts.StatusLabel.Text == "1 of 2"));

                syncBefore = window.DocumentUiSyncVersion;
                parts.ReplaceAllBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(WaitForUiSync(window, syncBefore, () =>
                    window.GetDocumentText(canvas.Document!) == "qux one qux two qux" &&
                    canvas.SearchMatches.Count == 0 &&
                    parts.StatusLabel.Text == "No results"));
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void FindReplaceOverlay_NoMatchInvalidRegexAndEmptyDoc_AreResilient()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string emptyPath = CreateTempFile(tempDir, "empty.txt", "");
                string codePath = CreateTempFile(tempDir, "code.txt", "hello world");

                // 1. Search with no open document
                window.ExecuteCommand("Edit.Replace");
                Dispatcher.UIThread.RunJobs();
                var overlay = window._activePane.FindReplaceOverlay!;
                var parts = GetFindReplaceParts(overlay);
                parts.FindInput.Text = "abc";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("No results", parts.StatusLabel.Text);
                parts.NextBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                parts.PrevBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                parts.ReplaceBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                parts.ReplaceAllBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                // 2. Empty document
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(emptyPath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));
                parts.FindInput.Text = "anything";
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(window.ActiveCanvas.SearchMatches);
                Assert.Equal("No results", parts.StatusLabel.Text);

                // 3. Invalid regex metacharacter queries must not throw
                syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(codePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document?.Length == 11));
                string[] malformedQueries = { "[unclosed", "(abc", "*+?\\", "(?P<bad" };
                foreach (var query in malformedQueries)
                {
                    parts.FindInput.Text = query;
                    parts.ReplaceInput.Text = "safe";
                    parts.FindInput.RaiseEvent(MakeKeyDown(Key.Enter));
                    parts.ReplaceBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    parts.ReplaceAllBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();

                    Assert.Empty(window.ActiveCanvas.SearchMatches);
                    Assert.Equal("No results", parts.StatusLabel.Text);
                    Assert.Equal("hello world", window.GetDocumentText(window.ActiveCanvas.Document!));
                }
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        // =====================================================================
        // 3) Document Tabs & EditorPane
        // =====================================================================

        [AvaloniaFact]
        public void DocumentTabs_OpenSwitchDuplicateAndClose_MaintainCleanState()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string fileA = CreateTempFile(tempDir, "a.cs", "line0\nline1_a");
                string fileB = CreateTempFile(tempDir, "b.cs", "content_b");
                string fileC = CreateTempFile(tempDir, "c.cs", "content_c");

                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(fileA);
                Assert.True(WaitForUiSync(window, syncBefore, () => window._activePane.OpenDocuments.Count == 1));
                syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(fileB);
                Assert.True(WaitForUiSync(window, syncBefore, () => window._activePane.OpenDocuments.Count == 2));
                syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(fileC);
                Assert.True(WaitForUiSync(window, syncBefore, () => window._activePane.OpenDocuments.Count == 3));

                var pane = window._activePane;
                Assert.Equal(3, pane.TabsContainer.Children.Count);
                Assert.Equal("\u00D7", GetTabCloseButton(pane, 0).Content as string);
                Assert.Equal(fileC, window._activeDocument!.FilePath);
                Assert.Contains("c.cs", GetStatusBarText(window), StringComparison.Ordinal);

                // Opening duplicate file focuses existing tab without creating a 4th tab
                window.OpenFile(fileA);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, pane.OpenDocuments.Count);
                Assert.Equal(3, pane.TabsContainer.Children.Count);
                Assert.Equal(fileA, window._activeDocument.FilePath);
                Assert.Contains("a.cs", GetStatusBarText(window), StringComparison.Ordinal);

                // Move caret and set selection in a.cs, switch via tab click to b.cs -> selection cleared; back to a.cs -> restores caret
                window.ActiveCanvas.MoveCaret(1, 3);
                window.ActiveCanvas.SetSelection(0, 4);
                var tabB = Assert.IsAssignableFrom<Border>(pane.TabsContainer.Children[1]);
                tabB.RaiseEvent(MakePointerPressed(tabB, new Point(5, 5)));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(fileB, window._activeDocument.FilePath);
                Assert.False(window.ActiveCanvas.HasSelection(out _, out _));
                Assert.Contains("b.cs", GetStatusBarText(window), StringComparison.Ordinal);

                var tabA = Assert.IsAssignableFrom<Border>(pane.TabsContainer.Children[0]);
                tabA.RaiseEvent(MakePointerPressed(tabA, new Point(5, 5)));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(fileA, window._activeDocument.FilePath);
                Assert.Equal(1, window.ActiveCanvas.CaretLine);
                Assert.Equal(3, window.ActiveCanvas.CaretCol);

                // Close inactive tab c.cs (index 2) -> active tab a.cs stays active
                GetTabCloseButton(pane, 2).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(WaitForCondition(() => pane.OpenDocuments.Count == 2));
                Assert.Equal(fileA, window._activeDocument.FilePath);
                Assert.Equal(2, pane.TabsContainer.Children.Count);

                // Close active tab a.cs (index 0) -> selects neighbor b.cs
                GetTabCloseButton(pane, 0).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(WaitForCondition(() => pane.OpenDocuments.Count == 1));
                Assert.Equal(fileB, window._activeDocument.FilePath);
                Assert.Single(pane.TabsContainer.Children);

                // Close last tab b.cs -> clean empty state without crash
                GetTabCloseButton(pane, 0).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(WaitForCondition(() => pane.OpenDocuments.Count == 0));
                Assert.Empty(pane.TabsContainer.Children);
                Assert.Null(window._activeDocument);
                Assert.Null(window.ActiveCanvas.Document);
                Assert.Equal("No file open", GetStatusBarText(window));

                var editMenu = window._mainMenu.Items.OfType<MenuItem>().First(m => (m.Header as string) == "Edit");
                var cutMenuItem = editMenu.Items.OfType<MenuItem>().First(m => (m.Header as string) == "Cut");
                Assert.False(cutMenuItem.IsEnabled);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void EditorPane_CustomGitDiffTabAndNormalDocSwitch_TogglesCanvasVisibility()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string filePath = CreateTempFile(tempDir, "normal.cs", "class A {}");
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var pane = window._activePane;
                var normalDoc = window._activeDocument!;
                Assert.True(pane.Canvas.IsVisible);

                // Open custom GitDiff tab -> hides Canvas and scrollbars
                window.OpenGitDiffPage("normal.cs");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, pane.OpenDocuments.Count);
                Assert.False(pane.Canvas.IsVisible);
                Assert.False(pane.VScrollContainer.IsVisible);
                Assert.False(pane.HScrollContainer.IsVisible);
                Assert.Contains(pane.EditorGrid.Children, c => c is GitDiffControl);

                // Switch back to normal doc -> restores Canvas & removes GitDiffControl
                window.SwitchToDocument(normalDoc);
                Dispatcher.UIThread.RunJobs();
                Assert.True(pane.Canvas.IsVisible);
                Assert.True(pane.VScrollContainer.IsVisible);
                Assert.True(pane.HScrollContainer.IsVisible);
                Assert.DoesNotContain(pane.EditorGrid.Children, c => c is GitDiffControl);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        // =====================================================================
        // 4) Split Panes
        // =====================================================================

        [AvaloniaFact]
        public void SplitPanes_HorizontalVerticalIndependentDocsFocusAndClose_WorkCleanly()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string file1 = CreateTempFile(tempDir, "one.cs", "class One {}");
                string file2 = CreateTempFile(tempDir, "two.cs", "class Two {}");

                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(file1);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var pane1 = window._activePane;
                Assert.True(pane1.SplitHandle.IsVisible);
                Assert.True(pane1.VSplitHandle.IsVisible);

                // Horizontal split -> 2 panes, split handles hidden
                window.SplitActivePane(horizontal: true);
                Dispatcher.UIThread.RunJobs();

                var panes = window.GetLogicalDescendants().OfType<EditorPane>().ToList();
                Assert.Equal(2, panes.Count);
                Assert.Equal(2, window.EditorPanesCount);
                var pane2 = panes[1];
                Assert.Same(pane2, window._activePane);
                Assert.False(pane1.SplitHandle.IsVisible);
                Assert.False(pane2.SplitHandle.IsVisible);

                // 3rd split rejected cleanly with status bar message
                window.SplitActivePane(horizontal: false);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, window.EditorPanesCount);
                Assert.Equal("Maximum 2 editor panes supported.", GetStatusBarText(window));

                // Open file2 in pane2 -> pane1 stays on file1 independently
                syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(file2);
                Assert.True(WaitForUiSync(window, syncBefore, () => pane2.OpenDocuments.Count == 2));
                Assert.Equal(file2, pane2.ActiveDocument!.FilePath);
                Assert.Single(pane1.OpenDocuments);
                Assert.Equal(file1, pane1.ActiveDocument!.FilePath);

                // Clicking directly on inactive pane1.Canvas switches _activePane and updates status bar file path
                pane1.Canvas.RaiseEvent(MakePointerPressed(pane1.Canvas, new Point(40, 10)));
                Dispatcher.UIThread.RunJobs();
                Assert.Same(pane1, window._activePane);
                Assert.Same(pane1.Canvas, window.ActiveCanvas);
                Assert.Contains("one.cs", GetStatusBarText(window), StringComparison.Ordinal);
                Assert.Equal(Brushes.Transparent, pane2.Border.BorderBrush);
                Assert.Contains(window._autocompleteBorder, pane1.EditorGrid.Children);
                Assert.DoesNotContain(window._autocompleteBorder, pane2.EditorGrid.Children);

                // Close pane2 via its pane close button ("✕")
                var pane2CloseBtn = pane2.GetLogicalDescendants()
                    .OfType<Button>()
                    .First(b => (b.Content as string) == "✕");
                pane2CloseBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, window.EditorPanesCount);
                Assert.Same(pane1, window._activePane);
                Assert.True(pane1.SplitHandle.IsVisible);
                Assert.True(pane1.VSplitHandle.IsVisible);

                // Vertical split then closing last tab in secondary pane auto-unsplits
                window.SplitActivePane(horizontal: false);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(2, window.EditorPanesCount);
                var secondaryPane = window._activePane;
                Assert.NotSame(pane1, secondaryPane);

                GetTabCloseButton(secondaryPane, 0).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(WaitForCondition(() => window.EditorPanesCount == 1));
                Assert.Same(pane1, window._activePane);

                // Unsplit when only 1 pane is safe no-op
                window.UnsplitActivePane();
                Assert.Equal(1, window.EditorPanesCount);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        // =====================================================================
        // 5) Scrollbars, gutter, folding, breakpoints, context menu, font, stress
        // =====================================================================

        [AvaloniaFact]
        public void Scrollbars_VerticalAndHorizontal_UpdateAndClampWithWheelAndScrollEvents()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                var pane = window._activePane;

                // Null document disables both scrollbars
                pane.UpdateScrollbars();
                Assert.False(pane.VScroll.IsEnabled);
                Assert.False(pane.HScroll.IsEnabled);
                Assert.Equal(0, pane.VScroll.Maximum);
                Assert.Equal(0, pane.HScroll.Maximum);

                // Tall and wide document enables both scrollbars
                string wideLine = new string('x', 500);
                string tallWideContent = string.Join("\n", Enumerable.Range(0, 250).Select(i => i == 0 ? wideLine : $"line {i}"));
                string filePath = CreateTempFile(tempDir, "scroll.txt", tallWideContent);
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => pane.Canvas.Document != null && pane.Canvas.Bounds.Height > 0));
                Dispatcher.UIThread.RunJobs();

                Assert.True(pane.VScroll.IsEnabled);
                Assert.True(pane.VScroll.Maximum > 0);
                Assert.True(pane.HScroll.IsEnabled);
                Assert.True(pane.HScroll.Maximum > 0);

                // Scroll down & right via PointerWheelChanged
                var wheelDown = new PointerWheelEventArgs(
                    pane.Canvas,
                    new Pointer(0, PointerType.Mouse, true),
                    pane.Canvas,
                    new Point(100, 100),
                    0,
                    new PointerPointProperties(),
                    KeyModifiers.None,
                    new Vector(-2, -3));
                pane.Canvas.RaiseEvent(wheelDown);
                Dispatcher.UIThread.RunJobs();

                Assert.True(pane.Canvas.ScrollY > 0);
                Assert.Equal(pane.Canvas.ScrollY, pane.VScroll.Value);
                Assert.True(pane.Canvas.ScrollX > 0);
                Assert.Equal(pane.Canvas.ScrollX, pane.HScroll.Value);

                // Wheel up & left clamps cleanly back to 0
                var wheelUp = new PointerWheelEventArgs(
                    pane.Canvas,
                    new Pointer(0, PointerType.Mouse, true),
                    pane.Canvas,
                    new Point(100, 100),
                    0,
                    new PointerPointProperties(),
                    KeyModifiers.None,
                    new Vector(10, 20));
                pane.Canvas.RaiseEvent(wheelUp);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(0.0, pane.Canvas.ScrollY);
                Assert.Equal(0.0, pane.VScroll.Value);
                Assert.Equal(0.0, pane.Canvas.ScrollX);
                Assert.Equal(0.0, pane.HScroll.Value);

                // EnsureCaretVisible scrolls to bottom/right and updates scrollbar values
                pane.Canvas.MoveCaret(249, 0);
                pane.Canvas.EnsureCaretVisible();
                Assert.True(pane.Canvas.ScrollY > 0);
                Assert.Equal(pane.Canvas.ScrollY, pane.VScroll.Value);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void Gutter_BreakpointsFoldingAndVisibility_UpdateCanvasAndDebugSidebar()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string code = "class Demo\n{\n    int x = 1;\n    int y = 2;\n}\n";
                string filePath = CreateTempFile(tempDir, "gutter.cs", code);
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null && window.ActiveCanvas.Bounds.Height > 0));

                var canvas = window.ActiveCanvas;
                double gutterWidth = canvas.GetGutterWidth();
                Assert.True(gutterWidth > 20);
                Assert.Single(canvas.FoldingRanges); // brace block on lines 1..4

                // 1. Click breakpoint area in gutter (x = 5, line 1 -> y inside line 0)
                canvas.RaiseEvent(MakePointerPressed(canvas, new Point(5, canvas.LineHeight * 0.5)));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(1, canvas.GetBreakpoints());
                var debugTab = window._sidebarTabControl.Items.OfType<TabItem>().ElementAt(2);
                var debugGrid = Assert.IsType<Grid>(debugTab.Content);
                var breakpointsList = debugGrid.Children.OfType<ListBox>().Last();
                var bpItems = breakpointsList.ItemsSource as IEnumerable<string>;
                Assert.NotNull(bpItems);
                Assert.Contains("Line 1", bpItems);

                // Click again removes breakpoint
                canvas.RaiseEvent(MakePointerPressed(canvas, new Point(5, canvas.LineHeight * 0.5)));
                Dispatcher.UIThread.RunJobs();
                Assert.DoesNotContain(1, canvas.GetBreakpoints());

                // F9 toggles breakpoint on caret line
                canvas.MoveCaret(2, 0);
                canvas.RaiseEvent(MakeKeyDown(Key.F9));
                Assert.Contains(3, canvas.GetBreakpoints());

                // 2. Click folding toggle area in gutter (pos.X >= gutterWidth - 15) on line 1 (StartLine=1)
                int initialVisible = canvas.GetVisibleLineCount();
                double foldX = gutterWidth - 8;
                double foldY = canvas.LineHeight * 1.5;
                canvas.RaiseEvent(MakePointerPressed(canvas, new Point(foldX, foldY)));
                Dispatcher.UIThread.RunJobs();

                Assert.True(canvas.FoldingRanges[0].IsFolded);
                Assert.True(canvas.GetVisibleLineCount() < initialVisible);

                // Click again unfolds
                canvas.RaiseEvent(MakePointerPressed(canvas, new Point(foldX, foldY)));
                Dispatcher.UIThread.RunJobs();
                Assert.False(canvas.FoldingRanges[0].IsFolded);
                Assert.Equal(initialVisible, canvas.GetVisibleLineCount());

                // 3. Hiding gutter sets width to 0 and disables gutter click breakpoint toggling
                canvas.IsGutterVisible = false;
                Assert.Equal(0, canvas.GetGutterWidth());
                int bpCountBefore = canvas.GetBreakpoints().Count;
                canvas.RaiseEvent(MakePointerPressed(canvas, new Point(2, canvas.LineHeight * 0.5)));
                Assert.Equal(bpCountBefore, canvas.GetBreakpoints().Count);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void ContextMenu_RightClickMovesCaretAndOpensMenuWithoutException()
        {
            Window? hostWindow = null;
            try
            {
                var canvas = new TestCanvas();
                using var doc = new Document(1, "int alpha = 123;\nreturn alpha;".AsMemory(), "ctx.cs");
                canvas.Document = doc;
                canvas.ExtensionContextMenuItems.Add(new TextEditorCanvas.ContextMenuItem
                {
                    Header = "Custom Lint",
                    CommandId = "ext.lint",
                    ExtensionId = "lint-ext"
                });

                hostWindow = new Window
                {
                    Width = 600,
                    Height = 400,
                    Content = canvas
                };
                hostWindow.Show();
                Dispatcher.UIThread.RunJobs();

                // Right-click over line 1 inside "return" -> moves caret to line 1 and opens ContextMenu cleanly
                double xOnWord = canvas.GetGutterWidth() + 10 + (2 * canvas.CharWidth);
                double yLine1 = canvas.LineHeight * 1.5;
                canvas.TriggerPointerPressed(MakePointerPressed(canvas, new Point(xOnWord, yLine1), rightButton: true));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, canvas.CaretLine);
                Assert.True(canvas.CaretCol >= 1);

                // Right-click over whitespace on line 0 (col 3 between "int" and "alpha")
                double xOnSpace = canvas.GetGutterWidth() + 10 + (3 * canvas.CharWidth);
                canvas.TriggerPointerPressed(MakePointerPressed(canvas, new Point(xOnSpace, canvas.LineHeight * 0.5), rightButton: true));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, canvas.CaretLine);
            }
            finally
            {
                hostWindow?.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }

        [AvaloniaFact]
        public void FontSizeChanges_UpdateLineHeightCharWidthAndGlacierFont()
        {
            string prevFontSize = SettingsManager.Get("editor.fontSize");
            string prevFontFamily = SettingsManager.Get("editor.fontFamily");
            try
            {
                SettingsManager.Set("editor.fontSize", "14");
                var canvas = new TestCanvas();
                using var doc = new Document(1, "var x = 1;".AsMemory(), "font.cs");
                canvas.Document = doc;
                canvas.EnsureGlacierFont();

                double baseLineHeight = canvas.LineHeight;
                double baseCharWidth = canvas.CharWidth;
                Assert.Equal(20.0, baseLineHeight);
                Assert.True(baseCharWidth > 0);

                // Increase font size
                SettingsManager.Set("editor.fontSize", "24");
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(30.0, canvas.LineHeight);
                Assert.True(canvas.CharWidth > baseCharWidth);
                Assert.NotNull(canvas.GlacierFont);
                Assert.Equal(24f, canvas.GlacierFont.Size);

                // Decrease font size
                SettingsManager.Set("editor.fontSize", "10");
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(16.0, canvas.LineHeight);
                Assert.True(canvas.CharWidth < baseCharWidth);
                Assert.Equal(10f, canvas.GlacierFont!.Size);

                // Font size clamping [8, 72]
                SettingsManager.Set("editor.fontSize", "2");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(14.0, canvas.LineHeight); // clamped to 8 + 6
                Assert.Equal(8f, canvas.GlacierFont!.Size);

                SettingsManager.Set("editor.fontSize", "200");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(78.0, canvas.LineHeight); // clamped to 72 + 6
                Assert.Equal(72f, canvas.GlacierFont!.Size);

                // Ctrl+0 resets zoom to 14, Ctrl++ zooms in, Ctrl+- zooms out
                canvas.TriggerKeyDown(MakeKeyDown(Key.D0, KeyModifiers.Control));
                Assert.Equal(20.0, canvas.LineHeight);

                canvas.TriggerKeyDown(MakeKeyDown(Key.OemPlus, KeyModifiers.Control));
                Assert.Equal(22.0, canvas.LineHeight);

                canvas.TriggerKeyDown(MakeKeyDown(Key.OemMinus, KeyModifiers.Control));
                Assert.Equal(20.0, canvas.LineHeight);
            }
            finally
            {
                SettingsManager.Set("editor.fontSize", string.IsNullOrEmpty(prevFontSize) ? "14" : prevFontSize);
                SettingsManager.Set("editor.fontFamily", string.IsNullOrEmpty(prevFontFamily) ? "Consolas" : prevFontFamily);
                Dispatcher.UIThread.RunJobs();
            }
        }

        [AvaloniaFact]
        public void BoundaryStress_EmptyDoc20kCharLineAnd5000Lines_NavigateScrollSearchAndRenderSafely()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                var pane = window._activePane;
                var canvas = pane.Canvas;

                // 1. Empty document stress
                string emptyPath = CreateTempFile(tempDir, "stress_empty.cs", "");
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(emptyPath);
                Assert.True(WaitForUiSync(window, syncBefore, () => canvas.Document != null && canvas.Bounds.Height > 0, timeoutMs: 10000));
                canvas.MoveCaret(0, 0);
                canvas.EnsureCaretVisible();
                canvas.UpdateSearchQuery("anything");
                using (var fbEmpty = new LinearFramebuffer(640, 360))
                using (var gEmpty = new CpuGraphicsCanvas(fbEmpty))
                {
                    canvas.RenderToGlacierCanvas(gEmpty, 640, 360);
                }

                // 2. Single 20,000-character line stress
                string longLine = new string('a', 20_000) + "NEEDLE";
                string longPath = CreateTempFile(tempDir, "stress_20k.txt", longLine);
                syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(longPath);
                Assert.True(WaitForUiSync(window, syncBefore, () => canvas.Document?.Length == 20_006, timeoutMs: 10000));
                Dispatcher.UIThread.RunJobs();

                Assert.True(pane.HScroll.IsEnabled);
                Assert.True(pane.HScroll.Maximum > 0);
                canvas.MoveCaret(0, 20_006);
                canvas.EnsureCaretVisible();
                Assert.True(canvas.ScrollX > 0);

                canvas.UpdateSearchQuery("NEEDLE");
                Assert.Single(canvas.SearchMatches);
                canvas.FindNextMatch();
                Assert.Equal(20_000, canvas.CaretAbsoluteOffset);

                using (var fbLong = new LinearFramebuffer(640, 360))
                using (var gLong = new CpuGraphicsCanvas(fbLong))
                {
                    canvas.RenderToGlacierCanvas(gLong, 640, 360);
                }

                // 3. 5,000-line file navigation, scroll, search, folding, and both render paths
                var lines = new List<string>(5000);
                for (int i = 0; i < 5000; i++)
                {
                    if (i % 10 == 0)
                        lines.Add($"void Func_{i}() {{");
                    else if (i % 10 == 9)
                        lines.Add("}");
                    else
                        lines.Add($"    int var_{i} = {i};");
                }
                string bigPath = CreateTempFile(tempDir, "stress_5000.cs", string.Join("\n", lines));
                syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(bigPath);
                Assert.True(WaitForUiSync(window, syncBefore, () => canvas.Document?.GetLineCount() == 5000, timeoutMs: 10000));
                Dispatcher.UIThread.RunJobs();

                Assert.True(pane.VScroll.IsEnabled);
                Assert.True(pane.VScroll.Maximum > 0);
                Assert.Equal(500, canvas.FoldingRanges.Count);

                canvas.MoveCaret(4995, 4);
                canvas.EnsureCaretVisible();
                Assert.True(canvas.ScrollY > 0);

                canvas.UpdateSearchQuery("var_4995");
                Assert.Single(canvas.SearchMatches);
                canvas.FindNextMatch();
                Assert.Equal(4995, canvas.CaretLine);

                // Render with Glacier software canvas AND Avalonia DrawingContext fallback
                using (var fbBig = new LinearFramebuffer(800, 600))
                using (var gBig = new CpuGraphicsCanvas(fbBig))
                {
                    canvas.RenderToGlacierCanvas(gBig, 800, 600);
                }

                canvas.UseGlacierRendering = false;
                canvas.InvalidateVisual();
                Dispatcher.UIThread.RunJobs();
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void RenderToGlacierCanvas_Line1TextAndGutterNumbers_AreNotTopClipped()
        {
            var canvas = new TestCanvas();
            using var doc = new Document(1, "MMMM\nsecond\n".AsMemory(), "clip_check.cs");
            canvas.Document = doc;
            canvas.ScrollY = 0;

            const int width = 400;
            const int height = 100;
            using var fb = new LinearFramebuffer(width, height);
            using var graphicsCanvas = new CpuGraphicsCanvas(fb);

            canvas.RenderToGlacierCanvas(graphicsCanvas, width, height);

            var pixels = fb.AsRgbaSpan();
            int gutterWidth = (int)Math.Ceiling(canvas.GetGutterWidth());
            int textStartX = gutterWidth + 10;
            int line1Height = (int)Math.Ceiling(canvas.LineHeight);

            int textPixelsInLine1 = 0;
            for (int y = 1; y < line1Height; y++)
            {
                for (int x = textStartX; x < width; x++)
                {
                    var p = pixels[y * width + x];
                    if (p.R > 20 || p.G > 20 || p.B > 20)
                    {
                        textPixelsInLine1++;
                    }
                }
            }

            Assert.True(textPixelsInLine1 > 10, $"Expected visible Line 1 glyphs inside y=[1..{line1Height}), got {textPixelsInLine1}");
        }

        [AvaloniaFact]
        public async Task ReplaceWorkspaceMatchesAsync_WholeWordRegexAndFileFilter_ReplacesWithoutBlocking()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string matchCs = CreateTempFile(tempDir, "match.cs", "int foo = 1; int foobar = 2; int FOO = 3;");
                string skipCs = CreateTempFile(tempDir, "skip.cs", "int foo = 99;");
                string txtFile = CreateTempFile(tempDir, "notes.txt", "foo should stay untouched");

                var explorerTab = window._sidebarTabControl.Items.OfType<TabItem>().First();
                var explorerGrid = Assert.IsType<Grid>(explorerTab.Content);
                var fileTree = explorerGrid.Children.OfType<SidebarFileTree>().Single();
                fileTree.SetRootPath(tempDir);

                // Whole-word + case-sensitive + file filter ("*.cs;!skip.cs")
                int replaced = await window.ReplaceWorkspaceMatchesAsync(
                    findText: "foo",
                    replaceText: "bar",
                    caseSensitive: true,
                    wholeWord: true,
                    useRegex: false,
                    fileFilter: "*.cs;!skip.cs");

                Assert.Equal(1, replaced);
                Assert.Equal("int bar = 1; int foobar = 2; int FOO = 3;", File.ReadAllText(matchCs));
                Assert.Equal("int foo = 99;", File.ReadAllText(skipCs));
                Assert.Equal("foo should stay untouched", File.ReadAllText(txtFile));

                // Regex capture replacement
                int regexReplaced = await window.ReplaceWorkspaceMatchesAsync(
                    findText: @"foobar = (\d+)",
                    replaceText: "baz = $1",
                    caseSensitive: true,
                    wholeWord: false,
                    useRegex: true,
                    fileFilter: "match.cs");
                Assert.Equal(1, regexReplaced);
                Assert.Equal("int bar = 1; int baz = 2; int FOO = 3;", File.ReadAllText(matchCs));

                // Invalid regex must return 0 without throwing
                int invalidResult = await window.ReplaceWorkspaceMatchesAsync("[unclosed", "x", caseSensitive: false, useRegex: true);
                Assert.Equal(0, invalidResult);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void UndoRedo_InsertDeleteBatchEditsAndEmptyBoundaries_RoundTripViaEngine()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string filePath = CreateTempFile(tempDir, "undo_redo.txt", "hello");
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var canvas = window.ActiveCanvas;
                var doc = window._activeDocument!;

                // Empty-stack undo/redo boundaries must be safe no-ops
                window.PerformUndo();
                window.PerformRedo();
                Assert.Equal("hello", window.GetDocumentText(canvas.Document!));

                // 1. Insert " world"
                canvas.MoveCaret(0, 5);
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeTextInput(" world"));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello world"));

                // 2. Selection-replace "world" -> "earth" (BatchEdit)
                canvas.SetSelection(6, 11);
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeTextInput("earth"));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello earth"));

                // 3. Delete last character via Backspace
                canvas.MoveCaret(0, 11);
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Back));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello eart"));
                Assert.Equal(3, doc.UndoStack.Count);

                // Undo #3 via Ctrl+Z -> "hello earth"
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello earth"));

                // Undo #2 via Edit.Undo command -> "hello world"
                syncBefore = window.DocumentUiSyncVersion;
                window.ExecuteCommand("Edit.Undo");
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello world"));

                // Undo #1 via Ctrl+Z -> "hello"
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello"));
                Assert.Empty(doc.UndoStack);
                Assert.Equal(3, doc.RedoStack.Count);

                // Extra undo at empty boundary is a no-op
                canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("hello", window.GetDocumentText(canvas.Document!));

                // Redo via Ctrl+Y -> "hello world", then Edit.Redo -> "hello earth", then Ctrl+Shift+Z -> "hello eart"
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Y, KeyModifiers.Control));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello world"));

                syncBefore = window.DocumentUiSyncVersion;
                window.ExecuteCommand("Edit.Redo");
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello earth"));

                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control | KeyModifiers.Shift));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "hello eart"));
                Assert.Empty(doc.RedoStack);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void FindReplaceOverlay_MatchCaseWholeWordAndRegexToggles_FilterMatchesAndHandleInvalidRegex()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                string filePath = CreateTempFile(tempDir, "find_toggles.txt", "foo Foo foobar foo123");
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var canvas = window.ActiveCanvas;
                canvas.MoveCaret(0, 0);

                window.ExecuteCommand("Edit.Find");
                Dispatcher.UIThread.RunJobs();

                var overlay = window._activePane.FindReplaceOverlay!;
                var parts = GetFindReplaceParts(overlay);

                // Default (case-insensitive, substring): matches foo, Foo, foo(bar), foo(123) -> 4
                parts.FindInput.Text = "foo";
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(4, canvas.SearchMatches.Count);
                Assert.Equal("1 of 4", parts.StatusLabel.Text);

                // Toggle Match Case (Aa) -> matches foo, foo(bar), foo(123) -> 3
                parts.MatchCaseBtn.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(3, canvas.SearchMatches.Count);
                Assert.Equal("1 of 3", parts.StatusLabel.Text);

                // Toggle Whole Word (ab) with Match Case -> matches only "foo" -> 1
                parts.WholeWordBtn.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Single(canvas.SearchMatches);
                Assert.Equal("1 of 1", parts.StatusLabel.Text);

                // Turn off Match Case + Whole Word, turn on Regex (.*) -> pattern "foo\d+" matches "foo123"
                parts.MatchCaseBtn.IsChecked = false;
                parts.WholeWordBtn.IsChecked = false;
                parts.RegexBtn.IsChecked = true;
                parts.FindInput.Text = @"foo\d+";
                Dispatcher.UIThread.RunJobs();
                Assert.Single(canvas.SearchMatches);
                Assert.Equal("1 of 1", parts.StatusLabel.Text);

                // Invalid regex with Regex toggle ON shows "Invalid regex" and does not throw
                parts.FindInput.Text = "[unclosed";
                Dispatcher.UIThread.RunJobs();
                Assert.Empty(canvas.SearchMatches);
                Assert.Equal("Invalid regex", parts.StatusLabel.Text);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void EditorPane_HorizontalScrollbar_DetectsLongLinePastLine100()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                var lines = Enumerable.Range(0, 300)
                    .Select(i => i == 250 ? new string('w', 260) : "short")
                    .ToArray();
                string filePath = CreateTempFile(tempDir, "long_line_250.txt", string.Join("\n", lines));
                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document?.GetLineCount() == 300 && window.ActiveCanvas.Bounds.Width > 0));
                Dispatcher.UIThread.RunJobs();

                var pane = window._activePane;
                Assert.True(pane.HScroll.IsEnabled);
                Assert.True(pane.HScroll.Maximum > 0);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void RenderToGlacierCanvas_BreakpointsAndSearchHighlights_RenderVisiblePixels()
        {
            var canvas = new TestCanvas();
            using var doc = new Document(1, "alpha beta alpha\nsecond line\n".AsMemory(), "render_parity.cs");
            canvas.Document = doc;
            canvas.ToggleBreakpoint(1);
            canvas.UpdateSearchQuery("beta");

            const int width = 400;
            const int height = 100;
            using var fb = new LinearFramebuffer(width, height);
            using var graphicsCanvas = new CpuGraphicsCanvas(fb);
            canvas.RenderToGlacierCanvas(graphicsCanvas, width, height);

            var pixels = fb.AsRgbaSpan();
            int gutterWidth = (int)Math.Ceiling(canvas.GetGutterWidth());
            int line1Height = (int)Math.Ceiling(canvas.LineHeight);

            // Check for red breakpoint dot pixels in the gutter of line 1
            int redBreakpointPixels = 0;
            for (int y = 0; y < line1Height; y++)
            {
                for (int x = 0; x < gutterWidth; x++)
                {
                    var p = pixels[y * width + x];
                    if (p.R > 180 && p.G < 60 && p.B < 60)
                    {
                        redBreakpointPixels++;
                    }
                }
            }
            Assert.True(redBreakpointPixels > 10, $"Expected red breakpoint pixels in gutter, got {redBreakpointPixels}");

            // Check for gold/amber search highlight pixels in text area of line 1
            int highlightPixels = 0;
            for (int y = 0; y < line1Height; y++)
            {
                for (int x = gutterWidth + 10; x < width; x++)
                {
                    var p = pixels[y * width + x];
                    if (p.R > 80 && p.G > 60 && p.B < 30)
                    {
                        highlightPixels++;
                    }
                }
            }
            Assert.True(highlightPixels > 10, $"Expected search highlight pixels in text area, got {highlightPixels}");
        }

        [AvaloniaFact]
        public async Task OffsetZero_TypeEnterBackspaceUndoRedoAndSave_PreservesFullMultilineFile()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                const string initialContent = "line1\nline2\nline3\n";
                string filePath = CreateTempFile(tempDir, "offset0.cs", initialContent);

                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var doc = window._activeDocument!;
                var canvas = window.ActiveCanvas;
                canvas.MoveCaret(0, 0);
                Assert.Equal(0, canvas.CaretAbsoluteOffset);

                // 1. Type prefix at offset 0 (Line 1, Col 1) -> must preserve entire multi-line file
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeTextInput("// head "));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "// head line1\nline2\nline3\n"));
                Assert.True(doc.IsDirty);
                Assert.Equal("offset0.cs*", GetTabLabelText(window._activePane, 0));
                Assert.Equal(0, canvas.CaretLine);
                Assert.Equal(8, canvas.CaretCol);
                Assert.Contains("Line: 1, Col: 9", GetStatusBarText(window), StringComparison.Ordinal);

                // 2. Press Enter at offset 8 -> splits line 0 into two lines
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Enter));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "// head \nline1\nline2\nline3\n"));
                Assert.Equal(1, canvas.CaretLine);
                Assert.Equal(0, canvas.CaretCol);

                // 3. Press Backspace at line 1 col 0 -> rejoins line 0
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Back));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "// head line1\nline2\nline3\n"));
                Assert.Equal(0, canvas.CaretLine);
                Assert.Equal(8, canvas.CaretCol);

                // 4. Undo all 3 edits back to original multi-line content (including at offset 0)
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "// head \nline1\nline2\nline3\n"));

                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "// head line1\nline2\nline3\n"));

                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == initialContent));
                Assert.Equal(0, canvas.CaretLine);
                Assert.Equal(0, canvas.CaretCol);

                // 5. Redo prefix at offset 0 and save to disk
                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeKeyDown(Key.Y, KeyModifiers.Control));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!) == "// head line1\nline2\nline3\n"));
                Assert.Equal(0, canvas.CaretLine);
                Assert.Equal(8, canvas.CaretCol);

                await window.SaveFileAsync();
                Dispatcher.UIThread.RunJobs();
                Assert.False(doc.IsDirty);
                Assert.Equal("offset0.cs", GetTabLabelText(window._activePane, 0));
                Assert.Equal("// head line1\nline2\nline3\n", File.ReadAllText(filePath));
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }

        [AvaloniaFact]
        public void RapidEditBurst_UndoRedoAndFoldingRecomputation_ProducesExactTextAndCaret()
        {
            ShellWindow? window = null;
            EngineHost? engine = null;
            string? tempDir = null;
            try
            {
                window = CreateShellWithEngine(out engine, out tempDir);
                const string initialContent = "class Burst\n{\n    int x = 0;\n}\n";
                string filePath = CreateTempFile(tempDir, "burst.cs", initialContent);

                long syncBefore = window.DocumentUiSyncVersion;
                window.OpenFile(filePath);
                Assert.True(WaitForUiSync(window, syncBefore, () => window.ActiveCanvas.Document != null));

                var canvas = window.ActiveCanvas;
                canvas.MoveCaret(2, 14); // End of "    int x = 0;"

                // 20 rapid synced character insertions
                for (int i = 0; i < 20; i++)
                {
                    char ch = (char)('a' + (i % 20));
                    long stepSync = window.DocumentUiSyncVersion;
                    canvas.RaiseEvent(MakeTextInput(ch.ToString()));
                    Assert.True(WaitForUiSync(window, stepSync));
                }

                const string insertedComment = "abcdefghijklmnopqrst";
                string afterInsertText = $"class Burst\n{{\n    int x = 0;{insertedComment}\n}}\n";
                Assert.Equal(afterInsertText, window.GetDocumentText(canvas.Document!));
                Assert.Equal(2, canvas.CaretLine);
                Assert.Equal(34, canvas.CaretCol);

                // 20 rapid Ctrl+Z undos -> exact original text and caret
                long expectedVersion = window.DocumentUiSyncVersion + 20;
                for (int i = 0; i < 20; i++)
                {
                    canvas.RaiseEvent(MakeKeyDown(Key.Z, KeyModifiers.Control));
                }
                Assert.True(WaitForCondition(() => window.DocumentUiSyncVersion >= expectedVersion, timeoutMs: 5000));
                Assert.Equal(initialContent, window.GetDocumentText(canvas.Document!));
                Assert.Equal(2, canvas.CaretLine);
                Assert.Equal(14, canvas.CaretCol);

                // 20 rapid Ctrl+Y redos -> exact inserted text and caret
                expectedVersion = window.DocumentUiSyncVersion + 20;
                for (int i = 0; i < 20; i++)
                {
                    canvas.RaiseEvent(MakeKeyDown(Key.Y, KeyModifiers.Control));
                }
                Assert.True(WaitForCondition(() => window.DocumentUiSyncVersion >= expectedVersion, timeoutMs: 5000));
                Assert.Equal(afterInsertText, window.GetDocumentText(canvas.Document!));
                Assert.Equal(2, canvas.CaretLine);
                Assert.Equal(34, canvas.CaretCol);

                // Insert a nested braced block (multi-line) and verify folding ranges recompute cleanly
                syncBefore = window.DocumentUiSyncVersion;
                canvas.MoveCaret(2, 34);
                canvas.RaiseEvent(MakeKeyDown(Key.Enter));
                Assert.True(WaitForUiSync(window, syncBefore));

                syncBefore = window.DocumentUiSyncVersion;
                canvas.RaiseEvent(MakeTextInput("if (true)\n    {\n        x++;\n    }"));
                Assert.True(WaitForUiSync(window, syncBefore, () => window.GetDocumentText(canvas.Document!).Contains("if (true)", StringComparison.Ordinal)));

                Assert.True(canvas.FoldingRanges.Count >= 2, $"Expected >= 2 folding ranges after nested block insert, got {canvas.FoldingRanges.Count}");
                Assert.Equal(6, canvas.CaretLine);
                Assert.Equal(5, canvas.CaretCol);
            }
            finally
            {
                CloseShellCleanly(window, engine, tempDir);
            }
        }
    }
}
