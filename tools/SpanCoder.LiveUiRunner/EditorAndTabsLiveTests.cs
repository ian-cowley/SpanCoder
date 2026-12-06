using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace SpanCoder.LiveUiRunner
{
    public static class EditorAndTabsLiveTests
    {
        private const ushort VK_BACK = 0x08;
        private const ushort VK_RETURN = 0x0D;
        private const ushort VK_TAB = 0x09;
        private const ushort VK_ESCAPE = 0x1B;
        private const ushort VK_PRIOR = 0x21;  // PageUp
        private const ushort VK_NEXT = 0x22;   // PageDown
        private const ushort VK_END = 0x23;
        private const ushort VK_HOME = 0x24;
        private const ushort VK_0 = 0x30;
        private const ushort VK_A = 0x41;
        private const ushort VK_C = 0x43;
        private const ushort VK_F = 0x46;
        private const ushort VK_H = 0x48;
        private const ushort VK_P = 0x50;
        private const ushort VK_S = 0x53;
        private const ushort VK_V = 0x56;
        private const ushort VK_X = 0x58;
        private const ushort VK_Y = 0x59;
        private const ushort VK_Z = 0x5A;
        private const ushort VK_OEM_PLUS = 0xBB;
        private const ushort VK_OEM_MINUS = 0xBD;
        private const ushort VK_OEM_2 = 0xBF;  // '/'

        public static void RunAll(LiveUiContext ctx)
        {
            // E01: Open multiple files (Program.cs, utils.py, notes.md)
            ctx.RunScenario("E01_OpenMultipleFiles_CsPyMd", () =>
            {
                OpenFile(ctx, "Program.cs");
                OpenFile(ctx, "utils.py");
                OpenFile(ctx, "notes.md");

                ctx.EnsureTrue(ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.Program.cs", 3000) != null, "Editor.Tab.Program.cs not found");
                ctx.EnsureTrue(ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.utils.py", 3000) != null, "Editor.Tab.utils.py not found");
                ctx.EnsureTrue(ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.notes.md", 3000) != null, "Editor.Tab.notes.md not found");
                ctx.AssertResponsive();
                return null;
            });

            // E02: Tab switching updates canvas, language block, and status bar
            ctx.RunScenario("E02_TabSwitching_UpdatesCanvasAndStatusBar", () =>
            {
                SwitchToTab(ctx, "Program.cs", "C#");
                SwitchToTab(ctx, "utils.py", "Python");
                SwitchToTab(ctx, "notes.md", "Markdown");
                SwitchToTab(ctx, "Program.cs", "C#");
                ctx.AssertResponsive();
                return null;
            });

            // E03: Real typing (ASCII, Unicode, Tab, Enter) + dirty indicator
            ctx.RunScenario("E03_RealTyping_AsciiUnicodeTabsNewlines", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_END, ctrl: true);
                ctx.Sleep(100);

                string beforeStatus = ReadStatusBar(ctx);
                ctx.SendKey(VK_RETURN);
                ctx.SendText("// live_αβ");
                ctx.SendKey(VK_TAB);
                ctx.SendText("end");
                ctx.Sleep(300);

                string afterStatus = ReadStatusBar(ctx);
                ctx.EnsureTrue(!string.Equals(beforeStatus, afterStatus, StringComparison.Ordinal),
                    $"Expected status bar caret/line update after typing; before='{beforeStatus}', after='{afterStatus}'");

                var tab = RequireByAutomationId(ctx, "Editor.Tab.Program.cs");
                ctx.EnsureTrue(ctx.FindByName(tab, "Program.cs*", 2500) != null,
                    "Expected dirty indicator 'Program.cs*' on tab after typing");
                ctx.AssertResponsive();
                return null;
            });

            // E04: Standard navigation keys (Home, End, Ctrl+Home, Ctrl+End, PageUp, PageDown)
            ctx.RunScenario("E04_NavigationKeys_HomeEndCtrlHomeCtrlEndPageUpDown", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);

                ctx.SendKey(VK_HOME, ctrl: true);
                ctx.Sleep(150);
                string topStatus = ReadStatusBar(ctx);
                ctx.EnsureTrue(topStatus.Contains("Line: 1, Col: 1", StringComparison.Ordinal),
                    $"Expected Ctrl+Home -> Line: 1, Col: 1, got '{topStatus}'");

                ctx.SendKey(VK_END);
                ctx.Sleep(150);
                string lineEndStatus = ReadStatusBar(ctx);
                ctx.EnsureTrue(lineEndStatus.Contains("Line: 1,", StringComparison.Ordinal) &&
                               !lineEndStatus.Contains("Col: 1 ", StringComparison.Ordinal),
                    $"Expected End to advance Col on Line 1, got '{lineEndStatus}'");

                ctx.SendKey(VK_HOME);
                ctx.Sleep(120);
                string lineStartStatus = ReadStatusBar(ctx);
                ctx.EnsureTrue(lineStartStatus.Contains("Line: 1, Col: 1", StringComparison.Ordinal),
                    $"Expected Home -> Line: 1, Col: 1, got '{lineStartStatus}'");

                ctx.SendKey(VK_END, ctrl: true);
                ctx.Sleep(150);
                string bottomStatus = ReadStatusBar(ctx);
                ctx.EnsureTrue(!bottomStatus.Contains("Line: 1,", StringComparison.Ordinal),
                    $"Expected Ctrl+End to move past Line 1, got '{bottomStatus}'");

                ctx.SendKey(VK_PRIOR); // PageUp
                ctx.Sleep(120);
                string afterPageUp = ReadStatusBar(ctx);
                ctx.EnsureTrue(afterPageUp.Contains("Line: 1,", StringComparison.Ordinal),
                    $"Expected PageUp to return to Line 1, got '{afterPageUp}'");

                ctx.SendKey(VK_NEXT); // PageDown
                ctx.Sleep(120);
                string afterPageDown = ReadStatusBar(ctx);
                ctx.EnsureTrue(!afterPageDown.Contains("Line: 1,", StringComparison.Ordinal),
                    $"Expected PageDown to advance past Line 1, got '{afterPageDown}'");

                ctx.AssertResponsive();
                return null;
            });

            // E05: Select All, Copy, Cut, Paste, and selection-replace
            ctx.RunScenario("E05_SelectAll_CopyCutPaste_AndSelectionReplace", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);

                ctx.SendKey(VK_A, ctrl: true);
                ctx.Sleep(120);
                ctx.SendKey(VK_C, ctrl: true);
                ctx.Sleep(120);
                ctx.SendKey(VK_X, ctrl: true);
                ctx.Sleep(250);

                string afterCut = ReadStatusBar(ctx);
                ctx.EnsureTrue(afterCut.Contains("Total Lines: 1", StringComparison.Ordinal),
                    $"Expected Total Lines: 1 after Ctrl+A + Ctrl+X, got '{afterCut}'");

                ctx.SendKey(VK_V, ctrl: true);
                ctx.Sleep(300);
                string afterPaste = ReadStatusBar(ctx);
                ctx.EnsureTrue(!afterPaste.Contains("Total Lines: 1 ", StringComparison.Ordinal) &&
                               !afterPaste.EndsWith("Total Lines: 1", StringComparison.Ordinal),
                    $"Expected multi-line restore after Ctrl+V, got '{afterPaste}'");

                // Selection replace on last line
                ctx.SendKey(VK_END, ctrl: true);
                ctx.SendKey(VK_RETURN);
                ctx.SendText("replace_me");
                ctx.Sleep(150);
                ctx.SendKey(VK_HOME);
                ctx.SendKey(VK_END, shift: true);
                ctx.SendText("REPLACED");
                ctx.Sleep(200);

                ctx.AssertResponsive();
                return null;
            });

            // E06: Multi-step Undo/Redo + boundary safety
            ctx.RunScenario("E06_UndoRedo_MultiStepAndBoundaries", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_END, ctrl: true);
                ctx.SendKey(VK_RETURN);
                ctx.SendText("// u1");
                ctx.SendKey(VK_RETURN);
                ctx.SendText("// u2");
                ctx.Sleep(250);

                string beforeUndo = ReadStatusBar(ctx);
                for (int i = 0; i < 4; i++)
                {
                    ctx.SendKey(VK_Z, ctrl: true);
                    ctx.Sleep(80);
                }
                ctx.Sleep(150);
                string afterUndo = ReadStatusBar(ctx);
                ctx.EnsureTrue(!string.Equals(beforeUndo, afterUndo, StringComparison.Ordinal),
                    $"Expected status bar update after Ctrl+Z; before='{beforeUndo}', after='{afterUndo}'");

                // Redo 3 steps
                for (int i = 0; i < 3; i++)
                {
                    ctx.SendKey(VK_Y, ctrl: true);
                    ctx.Sleep(80);
                }
                ctx.Sleep(150);

                // Boundary extra undo/redo stress (must remain responsive)
                for (int i = 0; i < 20; i++)
                {
                    ctx.SendKey(VK_Z, ctrl: true);
                }
                ctx.Sleep(150);
                for (int i = 0; i < 5; i++)
                {
                    ctx.SendKey(VK_Y, ctrl: true);
                }
                ctx.Sleep(150);

                ctx.AssertResponsive();
                return null;
            });

            // E07: Toggle Line Comment via toolbar and Ctrl+/
            ctx.RunScenario("E07_ToggleLineComment_AndBlockComment", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_HOME, ctrl: true);
                ctx.Sleep(100);

                var commentBtn = RequireByAutomationId(ctx, "Toolbar.Edit.ToggleLineComment");
                ctx.ClickElement(commentBtn);
                ctx.Sleep(150);
                ctx.ClickElement(commentBtn);
                ctx.Sleep(150);

                ctx.ClickElement(canvas);
                ctx.SendKey(VK_OEM_2, ctrl: true);
                ctx.Sleep(150);
                ctx.SendKey(VK_OEM_2, ctrl: true);
                ctx.Sleep(150);

                ctx.AssertResponsive();
                return null;
            });

            // E08: Live keyboard Zoom In / Out / Reset
            ctx.RunScenario("E08_ZoomInOutReset_LiveKeyboard", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_OEM_PLUS, ctrl: true);
                ctx.Sleep(100);
                ctx.SendKey(VK_OEM_PLUS, ctrl: true);
                ctx.Sleep(100);
                ctx.SendKey(VK_OEM_MINUS, ctrl: true);
                ctx.Sleep(100);
                ctx.SendKey(VK_0, ctrl: true);
                ctx.Sleep(150);

                ctx.AssertResponsive();
                return null;
            });

            // E09: Find Overlay search, Next, Prev, and match counter
            ctx.RunScenario("E09_FindOverlay_SearchNextPrevAndMatchCounter", () =>
            {
                // Guarantee >= 2 "Console" matches regardless of prior E05/E06 undo/replace state
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_END, ctrl: true);
                ctx.SendKey(VK_RETURN);
                ctx.SendText("Console.WriteLine(\"e09_a\");");
                ctx.SendKey(VK_RETURN);
                ctx.SendText("Console.WriteLine(\"e09_b\");");
                ctx.Sleep(250);
                ctx.SendKey(VK_F, ctrl: true);

                var findBox = RequireByAutomationId(ctx, "FindOverlay.FindBox");
                ctx.ClickElement(findBox);
                ctx.ClearAndSendText("Console");
                ctx.Sleep(250);

                var statusEl = RequireByAutomationId(ctx, "FindOverlay.Status");
                string status1 = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(status1.Contains("of", StringComparison.OrdinalIgnoreCase),
                    $"Expected match counter '<n> of <m>' for 'Console', got '{status1}'");

                ctx.ClickElement(RequireByAutomationId(ctx, "FindOverlay.Next"));
                ctx.Sleep(150);
                string statusAfterNext = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(statusAfterNext.Contains("of", StringComparison.OrdinalIgnoreCase),
                    $"Expected match counter after Next, got '{statusAfterNext}'");

                ctx.ClickElement(RequireByAutomationId(ctx, "FindOverlay.Prev"));
                ctx.Sleep(150);
                string statusAfterPrev = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(statusAfterPrev.Contains("of", StringComparison.OrdinalIgnoreCase),
                    $"Expected match counter after Prev, got '{statusAfterPrev}'");

                ctx.AssertResponsive();
                string shot = ctx.CaptureScreenshot("win_e09_find.png");
                ctx.SendKey(VK_ESCAPE);
                ctx.Sleep(150);
                return shot;
            });

            // E10: Find Overlay MatchCase, WholeWord, Regex, and Invalid Regex resilience
            ctx.RunScenario("E10_FindOverlay_CaseWholeWordRegexAndInvalidRegex", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_F, ctrl: true);

                var findBox = RequireByAutomationId(ctx, "FindOverlay.FindBox");
                var matchCase = RequireByAutomationId(ctx, "FindOverlay.MatchCase");
                var wholeWord = RequireByAutomationId(ctx, "FindOverlay.WholeWord");
                var regexBtn = RequireByAutomationId(ctx, "FindOverlay.Regex");
                var statusEl = RequireByAutomationId(ctx, "FindOverlay.Status");

                ctx.ClickElement(findBox);
                ctx.ClearAndSendText("console");
                ctx.Sleep(150);

                ctx.ClickElement(matchCase);
                ctx.Sleep(150);
                string caseStatus = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(caseStatus.Contains("No results", StringComparison.OrdinalIgnoreCase),
                    $"Expected 'No results' with MatchCase on 'console', got '{caseStatus}'");
                ctx.ClickElement(matchCase); // turn back off

                ctx.ClickElement(wholeWord);
                ctx.ClickElement(regexBtn);
                ctx.ClickElement(findBox);
                ctx.ClearAndSendText("[unclosed");
                ctx.Sleep(200);

                string invalidStatus = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(invalidStatus.Contains("Invalid regex", StringComparison.OrdinalIgnoreCase),
                    $"Expected 'Invalid regex' status, got '{invalidStatus}'");

                // Reset toggles & close cleanly
                ctx.ClickElement(findBox);
                ctx.SendKey(VK_A, ctrl: true);
                ctx.SendKey(VK_BACK);
                ctx.ClickElement(wholeWord);
                ctx.ClickElement(regexBtn);
                ctx.SendKey(VK_ESCAPE);
                ctx.Sleep(150);
                ctx.AssertResponsive();
                return null;
            });

            // E11: Find Overlay Replace and Replace All
            ctx.RunScenario("E11_FindOverlay_ReplaceAndReplaceAll", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_END, ctrl: true);
                ctx.SendKey(VK_RETURN);
                ctx.SendText("token_a token_a");
                ctx.Sleep(200);

                ctx.SendKey(VK_H, ctrl: true);
                var findBox = RequireByAutomationId(ctx, "FindOverlay.FindBox");
                var replaceBox = RequireByAutomationId(ctx, "FindOverlay.ReplaceBox");
                var statusEl = RequireByAutomationId(ctx, "FindOverlay.Status");

                ctx.ClickElement(findBox);
                ctx.ClearAndSendText("token_a");
                ctx.ClickElement(replaceBox);
                ctx.ClearAndSendText("token_b");
                ctx.Sleep(150);

                string beforeRep = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(beforeRep.Contains("of", StringComparison.OrdinalIgnoreCase),
                    $"Expected matches for token_a before replace, got '{beforeRep}'");

                ctx.ClickElement(RequireByAutomationId(ctx, "FindOverlay.Replace"));
                ctx.Sleep(250);
                string afterSingle = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(afterSingle.Contains("1 of 1", StringComparison.OrdinalIgnoreCase) ||
                               afterSingle.Contains("of", StringComparison.OrdinalIgnoreCase),
                    $"Expected remaining match after single Replace, got '{afterSingle}'");

                ctx.ClickElement(RequireByAutomationId(ctx, "FindOverlay.ReplaceAll"));
                ctx.Sleep(250);
                string afterAll = ctx.ReadElementText(statusEl);
                ctx.EnsureTrue(afterAll.Contains("No results", StringComparison.OrdinalIgnoreCase),
                    $"Expected 'No results' after ReplaceAll, got '{afterAll}'");

                ctx.SendKey(VK_ESCAPE);
                ctx.Sleep(150);
                ctx.AssertResponsive();
                return null;
            });

            // E12: Right-click Context Menu on Editor.Canvas
            ctx.RunScenario("E12_ContextMenu_RightClickEditorCanvas", () =>
            {
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.RightClickElement(canvas);
                ctx.Sleep(250);

                var copyItem = ctx.FindInProcessByName("Copy", 2500);
                var pasteItem = ctx.FindInProcessByName("Paste", 2500);
                ctx.EnsureTrue(copyItem != null && pasteItem != null,
                    "Expected 'Copy' and 'Paste' items in editor context menu");

                ctx.SendKey(VK_ESCAPE);
                ctx.Sleep(150);
                ctx.AssertResponsive();
                return null;
            });

            // E13: Split pane via real mouse drag, dirty '*' mirroring, focus sync, and close
            ctx.RunScenario("E13_SplitPane_RealMouseDragFocusSyncAndClose", () =>
            {
                // Ensure active Program.cs tab is dirty before splitting
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);
                ctx.SendKey(VK_END, ctrl: true);
                ctx.SendText(" ");
                ctx.Sleep(200);

                var handle = RequireByAutomationId(ctx, "Editor.SplitHandle");
                var hr = ctx.GetBounds(handle);
                int hx = (int)(hr.Left + hr.Width / 2);
                int hy = (int)(hr.Top + hr.Height / 2);
                ctx.DragPoints(hx, hy, hx, hy + 80);
                ctx.Sleep(400);

                var canvases = FindAllByAutomationId(ctx.MainWindow, "Editor.Canvas");
                ctx.EnsureTrue(canvases.Count >= 2, $"Expected >= 2 Editor.Canvas panes after split drag, found {canvases.Count}");

                // Verify dirty '*' mirrored onto secondary pane's Program.cs tab
                var tabs = FindAllByAutomationId(ctx.MainWindow, "Editor.Tab.Program.cs");
                ctx.EnsureTrue(tabs.Count >= 2, $"Expected >= 2 Program.cs tabs after split, found {tabs.Count}");
                bool secondaryDirty = ctx.FindByName(tabs[1], "Program.cs*", 2000) != null;
                ctx.EnsureTrue(secondaryDirty, "Expected secondary split pane tab to mirror dirty '*' state");

                string shot = ctx.CaptureScreenshot("win_e13_split_dirty.png");

                // Click upper and lower canvases to verify focus switching & responsiveness
                ctx.ClickElement(canvases[0]);
                ctx.Sleep(150);
                ctx.EnsureTrue(ReadStatusBar(ctx).Contains("Program.cs", StringComparison.OrdinalIgnoreCase),
                    "Expected status bar to show Program.cs when clicking upper pane");

                ctx.ClickElement(canvases[1]);
                ctx.Sleep(150);
                ctx.EnsureTrue(ReadStatusBar(ctx).Contains("Program.cs", StringComparison.OrdinalIgnoreCase),
                    "Expected status bar to show Program.cs when clicking lower pane");

                // Close secondary pane via its "Close Pane" ('✕') action button
                var tab2Bounds = ctx.GetBounds(tabs[1]);
                var closePaneButtons = ctx.FindAllByControlType(ctx.MainWindow, ControlType.Button)
                    .Where(b => !b.Current.IsOffscreen &&
                                (b.Current.Name ?? "") == "✕" &&
                                !(b.Current.AutomationId ?? "").StartsWith("Editor.TabClose.", StringComparison.Ordinal) &&
                                !(b.Current.AutomationId ?? "").StartsWith("FindOverlay.", StringComparison.Ordinal))
                    .OrderBy(b => b.Current.BoundingRectangle.Top)
                    .ToList();
                var secondaryCloseBtn = closePaneButtons.LastOrDefault(b => b.Current.BoundingRectangle.Top >= tab2Bounds.Top - 15)
                    ?? closePaneButtons.LastOrDefault();
                ctx.EnsureTrue(secondaryCloseBtn != null, $"Expected secondary pane close button, found {closePaneButtons.Count}");
                ctx.ClickElement(secondaryCloseBtn!);
                ctx.Sleep(300);

                var remainingCanvases = FindAllByAutomationId(ctx.MainWindow, "Editor.Canvas");
                ctx.EnsureTrue(remainingCanvases.Count == 1,
                    $"Expected 1 Editor.Canvas after closing secondary pane, found {remainingCanvases.Count}");
                ctx.AssertResponsive();
                return shot;
            });

            // E14: Close inactive, active, and last tab cleanly, then reopen Program.cs cleanly
            ctx.RunScenario("E14_CloseTabs_InactiveActiveAndLastTabCleanState", () =>
            {
                CloseTabAndHandleSavePrompt(ctx, "notes.md");
                CloseTabAndHandleSavePrompt(ctx, "utils.py");
                CloseTabAndHandleSavePrompt(ctx, "Program.cs");

                string emptyStatus = ReadStatusBar(ctx);
                ctx.EnsureTrue(emptyStatus.Contains("No file open", StringComparison.OrdinalIgnoreCase),
                    $"Expected 'No file open' after closing last tab, got '{emptyStatus}'");

                // Reopen clean Program.cs for downstream test suites
                OpenFile(ctx, "Program.cs");
                ctx.EnsureTrue(ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.Program.cs", 3000) != null,
                    "Expected Program.cs to reopen cleanly");
                ctx.AssertResponsive();
                return null;
            });

            // E15: Typing and saving at offset 0 (Line 1, Col 1) preserves full multi-line file on disk
            ctx.RunScenario("E15_OffsetZeroEdit_PreservesFullFileOnSave", () =>
            {
                string notesPath = Path.Combine(ctx.WorkspaceDir, "notes.md");
                ctx.EnsureTrue(File.Exists(notesPath), $"Expected workspace file '{notesPath}' to exist");
                string originalContent = File.ReadAllText(notesPath);
                ctx.EnsureTrue(originalContent.Contains('\n'), "Expected multi-line notes.md for offset-0 regression check");

                OpenFile(ctx, "notes.md");
                RequireByAutomationId(ctx, "Editor.Tab.notes.md", 3000);
                var canvas = RequireByAutomationId(ctx, "Editor.Canvas");
                ctx.ClickElement(canvas);

                // Navigate to offset 0 (Line 1, Col 1)
                ctx.SendKey(VK_HOME, ctrl: true);
                ctx.Sleep(150);
                string startStatus = ReadStatusBar(ctx);
                ctx.EnsureTrue(startStatus.Contains("Line: 1, Col: 1", StringComparison.Ordinal),
                    $"Expected Ctrl+Home -> Line: 1, Col: 1 before offset-0 insert, got '{startStatus}'");

                const string prefix = "<!-- offset0 -->";
                ctx.SendText(prefix);

                bool becameDirty = false;
                var dirtyDeadline = Environment.TickCount64 + 3000;
                while (Environment.TickCount64 < dirtyDeadline)
                {
                    try
                    {
                        var liveTab = ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.notes.md", 200);
                        if (liveTab != null && ctx.FindByName(liveTab, "notes.md*", 150) != null)
                        {
                            becameDirty = true;
                            break;
                        }
                    }
                    catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
                    {
                        // RebuildTabs() may swap the tab control mid-query
                    }
                    ctx.Sleep(100);
                }
                ctx.EnsureTrue(becameDirty,
                    "Expected dirty indicator 'notes.md*' after typing at offset 0");

                ctx.SendKey(VK_S, ctrl: true);
                string expectedNormalized = (prefix + originalContent).Replace("\r\n", "\n");
                string savedDisk = "";
                bool savedClean = false;
                var deadline = Environment.TickCount64 + 3500;
                while (Environment.TickCount64 < deadline)
                {
                    savedDisk = File.ReadAllText(notesPath);
                    bool tabClean = false;
                    try
                    {
                        var liveTab = ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.notes.md", 150);
                        tabClean = liveTab != null && ctx.FindByName(liveTab, "notes.md*", 100) == null;
                    }
                    catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
                    {
                        // RebuildTabs() may swap the tab control mid-query
                    }
                    if (tabClean && string.Equals(savedDisk.Replace("\r\n", "\n"), expectedNormalized, StringComparison.Ordinal))
                    {
                        savedClean = true;
                        break;
                    }
                    ctx.Sleep(150);
                }

                ctx.EnsureTrue(savedClean,
                    $"Expected saved notes.md to preserve full multi-line content with offset-0 prefix. Actual:\n{savedDisk}");

                // Close notes.md and ensure Program.cs remains active for downstream suites
                CloseTabAndHandleSavePrompt(ctx, "notes.md");
                var progTab = RequireByAutomationId(ctx, "Editor.Tab.Program.cs", 3000);
                ctx.ClickElement(progTab);
                ctx.Sleep(200);
                ctx.AssertResponsive();
                return null;
            });
        }

        private static AutomationElement RequireByAutomationId(LiveUiContext ctx, string automationId, int timeoutMs = 4000)
        {
            var el = ctx.FindByAutomationId(ctx.MainWindow, automationId, timeoutMs);
            ctx.EnsureTrue(el != null, $"AutomationId '{automationId}' not found within {timeoutMs}ms");
            return el!;
        }

        private static List<AutomationElement> FindAllByAutomationId(AutomationElement root, string automationId)
        {
            var cond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
            var col = root.FindAll(TreeScope.Descendants, cond);
            var list = new List<AutomationElement>(col.Count);
            foreach (AutomationElement item in col)
            {
                list.Add(item);
            }
            return list;
        }

        private static string ReadStatusBar(LiveUiContext ctx)
        {
            var el = RequireByAutomationId(ctx, "StatusBar.MainText", 3000);
            return ctx.ReadElementText(el);
        }

        private static void OpenFile(LiveUiContext ctx, string fileName)
        {
            var existingTab = ctx.FindByAutomationId(ctx.MainWindow, $"Editor.Tab.{fileName}", 300);
            if (existingTab != null)
            {
                ctx.ClickElement(existingTab);
                ctx.Sleep(250);
                return;
            }

            // Try Explorer first if visible, else fall back to Command Palette (Ctrl+Shift+P)
            var explorerItem = ctx.FindByName(ctx.MainWindow, fileName, 800);
            if (explorerItem != null)
            {
                ctx.ClickElement(explorerItem);
                ctx.Sleep(300);
                if (ctx.FindByAutomationId(ctx.MainWindow, $"Editor.Tab.{fileName}", 800) != null)
                {
                    return;
                }
                ctx.ClickElement(explorerItem, doubleClick: true);
                ctx.Sleep(350);
                if (ctx.FindByAutomationId(ctx.MainWindow, $"Editor.Tab.{fileName}", 800) != null)
                {
                    return;
                }
            }

            ctx.FocusMainWindow();
            ctx.SendKey(VK_P, ctrl: true, shift: true);
            var searchBox = RequireByAutomationId(ctx, "CommandPalette.SearchBox", 3000);
            ctx.ClickElement(searchBox);
            ctx.ClearAndSendText(fileName);
            ctx.Sleep(350);
            ctx.SendKey(VK_RETURN);
            ctx.Sleep(400);
        }

        private static void SwitchToTab(LiveUiContext ctx, string fileName, string expectedLang)
        {
            var tab = RequireByAutomationId(ctx, $"Editor.Tab.{fileName}");
            ctx.ClickElement(tab);
            ctx.Sleep(250);

            string mainText = ReadStatusBar(ctx);
            string langText = ctx.ReadElementText(RequireByAutomationId(ctx, "StatusBar.Language"));
            ctx.EnsureTrue(mainText.Contains(fileName, StringComparison.OrdinalIgnoreCase),
                $"Expected status bar MainText to contain '{fileName}', got '{mainText}'");
            ctx.EnsureTrue(langText.Contains(expectedLang, StringComparison.OrdinalIgnoreCase),
                $"Expected status bar Language '{expectedLang}', got '{langText}'");
        }

        private static void CloseTabAndHandleSavePrompt(LiveUiContext ctx, string fileName)
        {
            var tab = ctx.FindByAutomationId(ctx.MainWindow, $"Editor.Tab.{fileName}", 500);
            bool isDirty = tab != null && ctx.FindByName(tab, $"{fileName}*", 300) != null;

            var closeBtn = RequireByAutomationId(ctx, $"Editor.TabClose.{fileName}", 3000);
            ctx.ClickElement(closeBtn);

            var saveWin = ctx.WaitForChildWindow(automationId: "SaveChanges.Window", timeoutMs: isDirty ? 2500 : 600);
            if (saveWin != null)
            {
                var dontSave = ctx.FindByAutomationId(saveWin, "SaveChanges.DontSaveButton", 2000)
                    ?? ctx.FindInProcessByAutomationId("SaveChanges.DontSaveButton", 1000);
                ctx.EnsureTrue(dontSave != null, $"SaveChanges.Window appeared for {fileName} but DontSaveButton was not found");
                ctx.ClickElement(dontSave!);
                ctx.Sleep(300);
            }

            bool closed = false;
            var deadline = Environment.TickCount64 + 2500;
            while (Environment.TickCount64 < deadline)
            {
                if (ctx.FindByAutomationId(ctx.MainWindow, $"Editor.Tab.{fileName}", 100) == null)
                {
                    closed = true;
                    break;
                }
                ctx.Sleep(150);
            }
            ctx.EnsureTrue(closed, $"Expected {fileName} tab to be closed");
        }
    }
}
