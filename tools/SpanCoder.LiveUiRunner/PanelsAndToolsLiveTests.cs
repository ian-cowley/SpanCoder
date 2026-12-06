using System;
using System.Windows.Automation;

namespace SpanCoder.LiveUiRunner
{
    public static class PanelsAndToolsLiveTests
    {
        private const ushort VK_F5 = 0x74;
        private const ushort VK_F10 = 0x79;

        private static AutomationElement RequireById(LiveUiContext ctx, AutomationElement root, string automationId, int timeoutMs = 4000)
        {
            var el = ctx.FindByAutomationId(root, automationId, timeoutMs);
            ctx.EnsureTrue(el != null, $"Element with AutomationId '{automationId}' not found within {timeoutMs}ms.");
            return el!;
        }

        private static AutomationElement RequireByName(LiveUiContext ctx, AutomationElement root, string name, int timeoutMs = 4000, ControlType? controlType = null)
        {
            var el = ctx.FindByName(root, name, timeoutMs, controlType);
            ctx.EnsureTrue(el != null, $"Element named '{name}' not found within {timeoutMs}ms.");
            return el!;
        }

        private static AutomationElement RequireByNameContains(LiveUiContext ctx, AutomationElement root, string substring, int timeoutMs = 4000, ControlType? controlType = null)
        {
            var el = ctx.FindByNameContains(root, substring, timeoutMs, controlType);
            ctx.EnsureTrue(el != null, $"Element containing '{substring}' not found within {timeoutMs}ms.");
            return el!;
        }

        private static void EnsureHasPositiveBounds(LiveUiContext ctx, AutomationElement el, string label)
        {
            var rect = ctx.GetBounds(el);
            ctx.EnsureTrue(!rect.IsEmpty && rect.Width > 0 && rect.Height > 0, $"{label} has empty bounds ({rect}).");
        }

        private static void SelectBottomTab(LiveUiContext ctx, string tabName)
        {
            var bottomTabs = RequireById(ctx, ctx.MainWindow, "Shell.BottomTabs");
            var tabLabel = RequireByName(ctx, bottomTabs, tabName);
            ctx.ClickElement(tabLabel);
            ctx.Sleep(150);

            // Walk up to TabItem to verify SelectionItemPattern.IsSelected
            AutomationElement? cursor = tabLabel;
            AutomationElement? tabItem = null;
            for (int i = 0; i < 6 && cursor != null; i++)
            {
                if (cursor.Current.ControlType == ControlType.TabItem)
                {
                    tabItem = cursor;
                    break;
                }
                cursor = TreeWalker.ControlViewWalker.GetParent(cursor);
            }

            ctx.EnsureTrue(tabItem != null, $"Parent TabItem not found for bottom tab '{tabName}'.");
            if (tabItem!.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) &&
                selObj is SelectionItemPattern sel)
            {
                ctx.EnsureTrue(sel.Current.IsSelected, $"Bottom tab '{tabName}' was not selected after clicking.");
            }
        }

        public static void RunAll(LiveUiContext ctx)
        {
            // P01: Explorer expand/collapse and nested file open
            ctx.RunScenario("P01_Explorer_ExpandCollapseAndNestedFileOpen", () =>
            {
                ctx.FocusMainWindow();
                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.Explorer"));
                ctx.Sleep(150);

                var subFolder = ctx.FindByName(ctx.MainWindow, "sub", 2500);
                if (subFolder == null)
                {
                    // Re-click Explorer if sidebar had been collapsed
                    ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.Explorer"));
                    ctx.Sleep(200);
                    subFolder = RequireByName(ctx, ctx.MainWindow, "sub", 4000);
                }

                // Expand 'sub' folder if helper.cs isn't visible yet
                var helperItem = ctx.FindByName(ctx.MainWindow, "helper.cs", 800);
                if (helperItem == null)
                {
                    ctx.ClickElement(subFolder!);
                    ctx.Sleep(250);
                    helperItem = ctx.FindByName(ctx.MainWindow, "helper.cs", 2500);
                    if (helperItem == null)
                    {
                        ctx.ClickElement(subFolder!, doubleClick: true);
                        ctx.Sleep(250);
                        helperItem = RequireByName(ctx, ctx.MainWindow, "helper.cs", 3000);
                    }
                }

                ctx.ClickElement(helperItem!);
                ctx.Sleep(300);
                var mainStatus = RequireById(ctx, ctx.MainWindow, "StatusBar.MainText");
                if (!ctx.ReadElementText(mainStatus).Contains("helper.cs", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.ClickElement(helperItem!, doubleClick: true);
                    ctx.Sleep(350);
                }

                ctx.EnsureTrue(
                    ctx.ReadElementText(mainStatus).Contains("helper.cs", StringComparison.OrdinalIgnoreCase),
                    $"Expected StatusBar.MainText to contain 'helper.cs', got '{ctx.ReadElementText(mainStatus)}'.");

                ctx.AssertResponsive();
                string shot = ctx.CaptureScreenshot("win_p01_nested_file.png");

                // Verify collapse and re-expand of 'sub' folder without error
                subFolder = RequireByName(ctx, ctx.MainWindow, "sub", 3000);
                ctx.ClickElement(subFolder);
                ctx.Sleep(150);
                ctx.ClickElement(subFolder);
                ctx.Sleep(150);
                ctx.EnsureTrue(ctx.FindByName(ctx.MainWindow, "helper.cs", 2500) != null, "helper.cs should be visible after re-expanding 'sub'.");

                // Close helper.cs tab so workspace returns cleanly to Program.cs
                var closeHelper = ctx.FindByAutomationId(ctx.MainWindow, "Editor.TabClose.helper.cs", 1500);
                if (closeHelper != null)
                {
                    ctx.ClickElement(closeHelper);
                    ctx.Sleep(150);
                }
                ctx.AssertResponsive();
                return shot;
            });

            // P02: Source Control controls and non-git resilience
            ctx.RunScenario("P02_SourceControl_ControlsAndNonGitResilience", () =>
            {
                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.SourceControl"));
                ctx.Sleep(200);

                var commitMsg = RequireById(ctx, ctx.MainWindow, "Git.CommitMessage");
                var btnRefresh = RequireById(ctx, ctx.MainWindow, "Git.Refresh");
                var btnPull = RequireById(ctx, ctx.MainWindow, "Git.Pull");
                var btnStageAll = RequireById(ctx, ctx.MainWindow, "Git.StageAll");
                var btnUnstageAll = RequireById(ctx, ctx.MainWindow, "Git.UnstageAll");
                var btnCommit = RequireById(ctx, ctx.MainWindow, "Git.Commit");
                var btnPush = RequireById(ctx, ctx.MainWindow, "Git.Push");

                EnsureHasPositiveBounds(ctx, commitMsg, "Git.CommitMessage");
                EnsureHasPositiveBounds(ctx, btnRefresh, "Git.Refresh");
                EnsureHasPositiveBounds(ctx, btnPull, "Git.Pull");
                EnsureHasPositiveBounds(ctx, btnStageAll, "Git.StageAll");
                EnsureHasPositiveBounds(ctx, btnUnstageAll, "Git.UnstageAll");
                EnsureHasPositiveBounds(ctx, btnCommit, "Git.Commit");
                EnsureHasPositiveBounds(ctx, btnPush, "Git.Push");

                ctx.ClickElement(btnRefresh);
                ctx.Sleep(300);
                ctx.AssertResponsive();
                return null;
            });

            // P03: Source Control empty commit feedback and stage/unstage resilience
            ctx.RunScenario("P03_SourceControl_CommitEmptyFeedbackAndButtons", () =>
            {
                var commitMsg = RequireById(ctx, ctx.MainWindow, "Git.CommitMessage");
                ctx.ClickElement(commitMsg);
                ctx.ClearAndSendText("");
                ctx.Sleep(100);

                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "Git.Commit"));
                ctx.Sleep(250);
                ctx.AssertResponsive();

                var statusText = ctx.ReadElementText(RequireById(ctx, ctx.MainWindow, "StatusBar.MainText"));
                ctx.EnsureTrue(
                    statusText.Contains("commit message", StringComparison.OrdinalIgnoreCase) ||
                    statusText.Contains("Git", StringComparison.OrdinalIgnoreCase) ||
                    statusText.Contains("failed", StringComparison.OrdinalIgnoreCase),
                    $"Expected empty-commit or git status feedback, got '{statusText}'.");

                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "Git.StageAll"));
                ctx.Sleep(250);
                ctx.AssertResponsive();

                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "Git.UnstageAll"));
                ctx.Sleep(250);
                ctx.AssertResponsive();
                return null;
            });

            // P04: Run & Debug sidebar lists and idle safety
            ctx.RunScenario("P04_RunAndDebug_SidebarListsAndIdleSafety", () =>
            {
                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.RunAndDebug"));
                ctx.Sleep(200);

                EnsureHasPositiveBounds(ctx, RequireByName(ctx, ctx.MainWindow, "VARIABLES"), "VARIABLES");
                EnsureHasPositiveBounds(ctx, RequireByName(ctx, ctx.MainWindow, "CALL STACK"), "CALL STACK");
                EnsureHasPositiveBounds(ctx, RequireByName(ctx, ctx.MainWindow, "BREAKPOINTS"), "BREAKPOINTS");

                // Invoke idle step-over and stop debugging commands safely without spawning a debugger
                ctx.OpenMenuAndClick("Debug", "Step Over");
                ctx.Sleep(150);
                ctx.AssertResponsive();

                ctx.OpenMenuAndClick("Debug", "Stop Debugging");
                ctx.Sleep(150);
                ctx.AssertResponsive();

                // Also press F10 and Shift+F5 when idle
                ctx.SendKey(VK_F10);
                ctx.Sleep(100);
                ctx.SendKey(VK_F5, shift: true);
                ctx.Sleep(100);
                ctx.AssertResponsive();
                return null;
            });

            // P05: Extensions sidebar list and details render
            ctx.RunScenario("P05_ExtensionsSidebar_ListAndDetailsRender", () =>
            {
                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.Extensions"));
                ctx.Sleep(250);

                var prettierItem = RequireByNameContains(ctx, ctx.MainWindow, "Prettier", 4000);
                EnsureHasPositiveBounds(ctx, prettierItem, "Prettier extension item");
                ctx.ClickElement(prettierItem);
                ctx.Sleep(300);
                ctx.AssertResponsive();

                string shot = ctx.CaptureScreenshot("win_p05_extensions.png");

                // Return to Program.cs tab if details tab opened
                var progTab = ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.Program.cs", 1500);
                if (progTab != null)
                {
                    ctx.ClickElement(progTab);
                    ctx.Sleep(150);
                }
                var closeExt = ctx.FindByAutomationId(ctx.MainWindow, "Editor.TabClose.prettier-extension", 1500);
                if (closeExt != null)
                {
                    ctx.ClickElement(closeExt);
                    ctx.Sleep(150);
                }
                return shot;
            });

            // P06: AI Chat snake_case P0 non-freeze guard and Clear button
            ctx.RunScenario("P06_AiChat_SnakeCaseP0FreezeGuardAndClear", () =>
            {
                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.AiChat"));
                ctx.Sleep(200);

                var prompt = RequireById(ctx, ctx.MainWindow, "AiChat.PromptInput");
                ctx.ClickElement(prompt);
                ctx.ClearAndSendText("check snake_case and *unclosed_md");
                ctx.Sleep(100);

                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "AiChat.SendButton"));
                ctx.Sleep(250);

                int ping = ctx.AssertResponsive(maxMs: 1000);
                ctx.EnsureTrue(ping < 1000, $"UI thread took {ping}ms after snake_case/*unclosed AI prompt.");

                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "AiChat.ClearButton"));
                ctx.Sleep(150);
                ctx.AssertResponsive();
                return null;
            });

            // P07: AI Chat Model Configuration expander & YOLO toggle
            ctx.RunScenario("P07_AiChat_ModelConfigExpanderAndYoloToggle", () =>
            {
                var expander = RequireByNameContains(ctx, ctx.MainWindow, "Model Configuration", 4000);
                ctx.ClickElement(expander);
                ctx.Sleep(200);
                EnsureHasPositiveBounds(ctx, RequireByNameContains(ctx, ctx.MainWindow, "Provider:", 3000), "Model Config Provider");

                var yolo = RequireByNameContains(ctx, ctx.MainWindow, "YOLO Mode", 3000);
                ctx.ClickElement(yolo);
                ctx.Sleep(150);
                ctx.AssertResponsive();

                string shot = ctx.CaptureScreenshot("win_p07_ai_chat.png");

                // Restore YOLO unchecked and collapse expander, then return to Explorer
                ctx.ClickElement(yolo);
                ctx.Sleep(100);
                ctx.ClickElement(expander);
                ctx.Sleep(100);
                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.Explorer"));
                ctx.Sleep(150);
                ctx.AssertResponsive();
                return shot;
            });

            // P08: Bottom panel Terminal and Output live tabs
            ctx.RunScenario("P08_BottomPanel_TerminalAndOutputLive", () =>
            {
                SelectBottomTab(ctx, "Output");
                EnsureHasPositiveBounds(ctx, RequireByName(ctx, ctx.MainWindow, "Clear Output", 3000), "Clear Output button");
                EnsureHasPositiveBounds(ctx, RequireByName(ctx, ctx.MainWindow, "Word Wrap", 3000), "Word Wrap checkbox");
                ctx.AssertResponsive();

                string shot = ctx.CaptureScreenshot("win_p08_output.png");

                SelectBottomTab(ctx, "Terminal");
                ctx.AssertResponsive();
                return shot;
            });

            // P09: Bottom panel Performance live graphs
            ctx.RunScenario("P09_BottomPanel_PerformanceLiveGraphs", () =>
            {
                SelectBottomTab(ctx, "Performance");
                ctx.Sleep(1200); // Allow live 1s DispatcherTimer tick to sample CPU/memory
                ctx.AssertResponsive();
                return ctx.CaptureScreenshot("win_p09_perf.png");
            });

            // P10: Bottom panel Serial REPL and Find Results
            ctx.RunScenario("P10_BottomPanel_SerialReplAndFindResults", () =>
            {
                SelectBottomTab(ctx, "Serial REPL");
                EnsureHasPositiveBounds(ctx, RequireByName(ctx, ctx.MainWindow, "Connect", 3000), "Serial Connect button");
                EnsureHasPositiveBounds(ctx, RequireByName(ctx, ctx.MainWindow, "Flash UF2 Firmware", 3000), "Flash UF2 button");
                var rescanBtn = ctx.FindByName(ctx.MainWindow, "↻", 1500);
                if (rescanBtn != null)
                {
                    ctx.ClickElement(rescanBtn);
                    ctx.Sleep(150);
                }
                ctx.AssertResponsive();

                SelectBottomTab(ctx, "Find Results");
                EnsureHasPositiveBounds(ctx, RequireByNameContains(ctx, ctx.MainWindow, "search results", 3000), "Find Results summary");
                ctx.AssertResponsive();

                // Restore Terminal bottom tab and Explorer sidebar
                SelectBottomTab(ctx, "Terminal");
                ctx.ClickElement(RequireById(ctx, ctx.MainWindow, "ActivityBar.Explorer"));
                ctx.Sleep(100);
                var progTab = ctx.FindByAutomationId(ctx.MainWindow, "Editor.Tab.Program.cs", 1500);
                if (progTab != null)
                {
                    ctx.ClickElement(progTab);
                    ctx.Sleep(100);
                }
                ctx.AssertResponsive();
                return null;
            });
        }
    }
}
