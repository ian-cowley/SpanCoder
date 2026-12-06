using System;
using System.Diagnostics;
using System.Linq;
using System.Windows.Automation;

namespace SpanCoder.LiveUiRunner;

/// <summary>
/// Live Windows UIA3 tests (S01..S14) covering SpanCoder Shell Chrome:
/// main window, top-level menus, toolbar, activity bar, status bar,
/// command palette, view toggles, Zen Mode, resize, and live extension chrome.
/// </summary>
public static class ShellChromeLiveTests
{
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_DOWN = 0x28;
    private const ushort VK_P = 0x50;
    private const ushort VK_S = 0x53;
    private const ushort VK_F1 = 0x70;

    private static readonly string[] TopLevelMenuNames =
    {
        "File",
        "Edit",
        "View",
        "Debug",
        "Tools",
        "Collab",
        "Build",
        "Help"
    };

    private static readonly (string TopMenu, string ExpectedChild)[] TopMenuChecks =
    {
        ("File", "Open"),
        ("Edit", "Undo"),
        ("View", "Command Palette"),
        ("Debug", "Start Debugging"),
        ("Tools", "Options"),
        ("Collab", "Host Collaboration Session"),
        ("Build", "Deploy to Hardware"),
        ("Help", "Help Center")
    };

    private static readonly string[] BuiltInToolbarIds =
    {
        "Toolbar.Edit.ToggleLineComment",
        "Toolbar.Edit.ToggleBlockComment",
        "Toolbar.Build.HotReload",
        "Toolbar.Build.DeployToHardware",
        "Toolbar.Help.Open"
    };

    private static readonly string[] ExtensionToolbarIds =
    {
        "Toolbar.prettier.format",
        "Toolbar.html-preview.show",
        "Toolbar.languages.cargoBuild"
    };

    public static void RunAll(LiveUiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        S01_LaunchWindowBoundsAndTitle(ctx);
        S02_MainMenu_OpenEveryTopLevelMenu(ctx);
        S03_Toolbar_AllButtonsVisibleAndClickable(ctx);
        S04_ActivityBar_ClickEveryViewAndVerifyPanel(ctx);
        S05_ActivityBar_CollapseAndReExpandSidebar(ctx);
        S06_StatusBar_AllBlocksVisibleAndAccurate(ctx);
        S07_StatusBar_GitBranchClickOpensBranchSwitcher(ctx);
        S08_CommandPalette_OpenFilterNavAndEscape(ctx);
        S09_CommandPalette_QuickOpenFileSwitch(ctx);
        S10_CommandPalette_NoMatchAndRapidCycles(ctx);
        S11_ViewToggles_SidebarBottomToolbar(ctx);
        S12_ZenMode_EnterAndRestoreExactState(ctx);
        S13_WindowResize_1024x700_And_1280x800(ctx);
        S14_ExtensionToolbarAndStatusItems_LoadedLive(ctx);
        S15_HelpCenter_F1ContextSearchAndIllustrations(ctx);

        EnsureBaselineChromeState(ctx);
    }

    private static void S01_LaunchWindowBoundsAndTitle(LiveUiContext ctx)
    {
        ctx.RunScenario("S01_LaunchWindowBoundsAndTitle", () =>
        {
            ctx.FocusMainWindow();
            ctx.AssertResponsive();

            string title = ctx.MainWindow.Current.Name ?? string.Empty;
            ctx.EnsureTrue(
                title.Contains("SpanCoder", StringComparison.OrdinalIgnoreCase),
                $"Expected window title to contain 'SpanCoder', got '{title}'.");

            var bounds = ctx.GetBounds(ctx.MainWindow);
            ctx.EnsureTrue(
                bounds.Width >= 1100 && bounds.Height >= 700,
                $"Expected launch window bounds >= 1100x700, got {bounds.Width:0}x{bounds.Height:0}.");

            string[] requiredIds =
            {
                "Shell.MainMenu",
                "Toolbar.Edit.ToggleLineComment",
                "Shell.SidebarTabs",
                "Shell.BottomTabs",
                "StatusBar.GitBranch",
                "StatusBar.Encoding",
                "StatusBar.Language",
                "Editor.Canvas"
            };
            foreach (string id in requiredIds)
            {
                ctx.EnsureTrue(
                    WaitVisible(ctx, id, 4000),
                    $"Required shell element '{id}' was not visible at startup.");
            }

            return ctx.CaptureScreenshot("win_s01_launch.png");
        });
    }

    private static void S02_MainMenu_OpenEveryTopLevelMenu(LiveUiContext ctx)
    {
        ctx.RunScenario("S02_MainMenu_OpenEveryTopLevelMenu", () =>
        {
            ctx.FocusMainWindow();
            var mainMenu = RequireByAutomationId(ctx, "Shell.MainMenu");

            foreach (string menuName in TopLevelMenuNames)
            {
                var top = ctx.FindByName(mainMenu, menuName, 3000, ControlType.MenuItem);
                ctx.EnsureTrue(top != null, $"Top-level menu '{menuName}' missing in Shell.MainMenu.");
            }

            try
            {
                foreach ((string topMenu, string expectedChild) in TopMenuChecks)
                {
                    var top = ctx.FindByName(mainMenu, topMenu, 3000, ControlType.MenuItem);
                    ctx.EnsureTrue(top != null, $"Top-level menu '{topMenu}' missing.");

                    ctx.ClickElement(top!);
                    ctx.Sleep(220);

                    var child = ctx.FindInProcessByName(expectedChild, 3000, ControlType.MenuItem)
                             ?? ctx.FindInProcessByName(expectedChild, 1500);
                    ctx.EnsureTrue(
                        child != null && !child.Current.IsOffscreen,
                        $"Opening menu '{topMenu}' did not reveal expected item '{expectedChild}'.");

                    DismissActivePopup(ctx);
                }
            }
            finally
            {
                SafeCleanup(() => DismissActivePopup(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S03_Toolbar_AllButtonsVisibleAndClickable(LiveUiContext ctx)
    {
        ctx.RunScenario("S03_Toolbar_AllButtonsVisibleAndClickable", () =>
        {
            ctx.FocusMainWindow();

            // Shell.Toolbar is an Avalonia StackPanel (no UIA peer), so verify every toolbar Button directly.
            string[] expectedButtons = BuiltInToolbarIds.Concat(ExtensionToolbarIds).ToArray();
            ctx.EnsureTrue(
                WaitUntil(ctx, () => expectedButtons.All(id => IsVisible(ctx, id)), 5000),
                $"Expected all {expectedButtons.Length} toolbar buttons ({string.Join(", ", expectedButtons)}) to be visible.");

            foreach (string buttonId in expectedButtons)
            {
                var button = RequireByAutomationId(ctx, buttonId, 2000);
                var rect = ctx.GetBounds(button);
                string name = button.Current.Name ?? string.Empty;
                ctx.EnsureTrue(
                    !button.Current.IsOffscreen && rect.Width > 0 && rect.Height > 0,
                    $"Toolbar button '{buttonId}' has invalid bounds ({rect.Width:0}x{rect.Height:0}).");
                ctx.EnsureTrue(
                    !string.IsNullOrWhiteSpace(name),
                    $"Toolbar button '{buttonId}' has empty Automation/UIA Name.");
                ctx.EnsureTrue(
                    !ContainsGarbledText(name),
                    $"Toolbar button '{buttonId}' text appears garbled: '{name}'.");
            }

            try
            {
                // Click safe non-modal built-in toolbar button twice and save so Program.cs stays clean
                var commentBtn = RequireByAutomationId(ctx, "Toolbar.Edit.ToggleLineComment");
                ctx.ClickElement(commentBtn);
                ctx.Sleep(150);
                ctx.AssertResponsive();

                ctx.ClickElement(commentBtn);
                ctx.Sleep(150);
                ctx.SendKey(VK_S, ctrl: true);
                ctx.Sleep(150);
            }
            finally
            {
                SafeCleanup(() => EnsureBaselineChromeState(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S04_ActivityBar_ClickEveryViewAndVerifyPanel(LiveUiContext ctx)
    {
        ctx.RunScenario("S04_ActivityBar_ClickEveryViewAndVerifyPanel", () =>
        {
            ctx.FocusMainWindow();
            EnsureSidebarVisible(ctx);

            try
            {
                // 1. Source Control
                ctx.ClickElement(RequireByAutomationId(ctx, "ActivityBar.SourceControl"));
                ctx.EnsureTrue(
                    WaitVisible(ctx, "Git.CommitMessage", 3500),
                    "ActivityBar.SourceControl did not show Git.CommitMessage.");

                // 2. Run and Debug
                ctx.ClickElement(RequireByAutomationId(ctx, "ActivityBar.RunAndDebug"));
                var sidebarTabs = RequireByAutomationId(ctx, "Shell.SidebarTabs");
                ctx.EnsureTrue(
                    ctx.FindByNameContains(sidebarTabs, "VARIABLES", 3500) != null,
                    "ActivityBar.RunAndDebug did not show VARIABLES section.");

                // 3. Extensions
                ctx.ClickElement(RequireByAutomationId(ctx, "ActivityBar.Extensions"));
                sidebarTabs = RequireByAutomationId(ctx, "Shell.SidebarTabs");
                ctx.EnsureTrue(
                    ctx.FindByNameContains(sidebarTabs, "Prettier", 3500) != null,
                    "ActivityBar.Extensions did not show Marketplace extension entries.");

                // 4. AI Chat
                ctx.ClickElement(RequireByAutomationId(ctx, "ActivityBar.AiChat"));
                ctx.EnsureTrue(
                    WaitVisible(ctx, "AiChat.PromptInput", 3500),
                    "ActivityBar.AiChat did not show AiChat.PromptInput.");

                // 5. Explorer
                ctx.ClickElement(RequireByAutomationId(ctx, "ActivityBar.Explorer"));
                sidebarTabs = RequireByAutomationId(ctx, "Shell.SidebarTabs");
                ctx.EnsureTrue(
                    ctx.FindByNameContains(sidebarTabs, "EXPLORER", 3500) != null,
                    "ActivityBar.Explorer did not restore EXPLORER view.");
            }
            finally
            {
                SafeCleanup(() => ActivateExplorer(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S05_ActivityBar_CollapseAndReExpandSidebar(LiveUiContext ctx)
    {
        ctx.RunScenario("S05_ActivityBar_CollapseAndReExpandSidebar", () =>
        {
            ctx.FocusMainWindow();
            ActivateExplorer(ctx);

            var editorBefore = RequireByAutomationId(ctx, "Editor.Canvas");
            double initialEditorWidth = ctx.GetBounds(editorBefore).Width;

            try
            {
                var explorerBtn = RequireByAutomationId(ctx, "ActivityBar.Explorer");
                ctx.ClickElement(explorerBtn);

                ctx.EnsureTrue(
                    WaitUntil(ctx, () => !IsVisible(ctx, "Shell.SidebarTabs"), 3500),
                    "Clicking active ActivityBar.Explorer did not collapse Shell.SidebarTabs.");

                var editorCollapsed = RequireByAutomationId(ctx, "Editor.Canvas");
                double collapsedEditorWidth = ctx.GetBounds(editorCollapsed).Width;
                ctx.EnsureTrue(
                    collapsedEditorWidth >= initialEditorWidth + 100,
                    $"Expected Editor.Canvas to widen when sidebar collapsed (before={initialEditorWidth:0}, after={collapsedEditorWidth:0}).");

                ctx.ClickElement(explorerBtn);
                ctx.EnsureTrue(
                    WaitVisible(ctx, "Shell.SidebarTabs", 3500),
                    "Clicking ActivityBar.Explorer again did not re-expand Shell.SidebarTabs.");

                var editorRestored = RequireByAutomationId(ctx, "Editor.Canvas");
                double restoredEditorWidth = ctx.GetBounds(editorRestored).Width;
                ctx.EnsureTrue(
                    Math.Abs(restoredEditorWidth - initialEditorWidth) < 25,
                    $"Expected Editor.Canvas width to restore (initial={initialEditorWidth:0}, restored={restoredEditorWidth:0}).");
            }
            finally
            {
                SafeCleanup(() => EnsureSidebarVisible(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S06_StatusBar_AllBlocksVisibleAndAccurate(LiveUiContext ctx)
    {
        ctx.RunScenario("S06_StatusBar_AllBlocksVisibleAndAccurate", () =>
        {
            ctx.FocusMainWindow();
            var winBounds = ctx.GetBounds(ctx.MainWindow);

            // Shell.StatusBar is an Avalonia Grid (no UIA peer), so verify every status TextBlock directly.
            string[] blockIds =
            {
                "StatusBar.GitBranch",
                "StatusBar.MainText",
                "StatusBar.Encoding",
                "StatusBar.Language"
            };

            foreach (string id in blockIds)
            {
                var block = RequireByAutomationId(ctx, id);
                var rect = ctx.GetBounds(block);
                string text = ctx.ReadElementText(block);
                ctx.EnsureTrue(
                    !block.Current.IsOffscreen && rect.Width > 0 && rect.Height > 0,
                    $"Status block '{id}' is not visibly laid out.");
                ctx.EnsureTrue(
                    rect.Top >= winBounds.Bottom - 80 && rect.Bottom <= winBounds.Bottom + 16,
                    $"Status block '{id}' outside bottom status strip ({rect.Top:0}..{rect.Bottom:0} vs window bottom {winBounds.Bottom:0}).");
                ctx.EnsureTrue(
                    !string.IsNullOrWhiteSpace(text) && !ContainsGarbledText(text),
                    $"Status block '{id}' has empty or garbled text: '{text}'.");
            }

            string gitText = ctx.ReadElementText(RequireByAutomationId(ctx, "StatusBar.GitBranch"));
            ctx.EnsureTrue(
                gitText.StartsWith("Git:", StringComparison.OrdinalIgnoreCase),
                $"Expected StatusBar.GitBranch to start with 'Git:', got '{gitText}'.");

            string encodingText = ctx.ReadElementText(RequireByAutomationId(ctx, "StatusBar.Encoding"));
            ctx.EnsureTrue(
                encodingText.Contains("UTF", StringComparison.OrdinalIgnoreCase)
                || encodingText.Contains("Plain", StringComparison.OrdinalIgnoreCase),
                $"Unexpected StatusBar.Encoding text: '{encodingText}'.");

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S07_StatusBar_GitBranchClickOpensBranchSwitcher(LiveUiContext ctx)
    {
        ctx.RunScenario("S07_StatusBar_GitBranchClickOpensBranchSwitcher", () =>
        {
            ctx.FocusMainWindow();
            try
            {
                var branchBlock = RequireByAutomationId(ctx, "StatusBar.GitBranch");
                ctx.ClickElement(branchBlock);

                ctx.EnsureTrue(
                    WaitVisible(ctx, "CommandPalette.SearchBox", 4000),
                    "Clicking StatusBar.GitBranch did not open branch switcher CommandPalette.");

                var list = RequireByAutomationId(ctx, "CommandPalette.List");
                var createBranchItem = ctx.FindByNameContains(list, "Create new branch", 3500);
                ctx.EnsureTrue(
                    createBranchItem != null,
                    "Branch switcher palette did not list 'Create new branch...'.");

                CloseCommandPaletteIfOpen(ctx);
                ctx.EnsureTrue(
                    !IsVisible(ctx, "CommandPalette.SearchBox"),
                    "Branch switcher palette remained visible after Escape.");
            }
            finally
            {
                SafeCleanup(() => CloseCommandPaletteIfOpen(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S08_CommandPalette_OpenFilterNavAndEscape(LiveUiContext ctx)
    {
        ctx.RunScenario("S08_CommandPalette_OpenFilterNavAndEscape", () =>
        {
            ctx.FocusMainWindow();
            string? shot = null;
            try
            {
                var search = OpenCommandPalette(ctx);
                ctx.ClickElement(search);
                ctx.ClearAndSendText(">Split");
                ctx.Sleep(300);

                var list = RequireByAutomationId(ctx, "CommandPalette.List");
                var match = ctx.FindByNameContains(list, "Split", 3000);
                ctx.EnsureTrue(
                    match != null,
                    "Command Palette filter '>Split' did not surface a matching Split command.");

                ctx.SendKey(VK_DOWN);
                ctx.Sleep(150);
                shot = ctx.CaptureScreenshot("win_s08_palette.png");

                CloseCommandPaletteIfOpen(ctx);
                ctx.EnsureTrue(
                    !IsVisible(ctx, "CommandPalette.SearchBox"),
                    "Command Palette did not close after Escape.");
            }
            finally
            {
                SafeCleanup(() => CloseCommandPaletteIfOpen(ctx));
            }

            ctx.AssertResponsive();
            return shot;
        });
    }

    private static void S09_CommandPalette_QuickOpenFileSwitch(LiveUiContext ctx)
    {
        ctx.RunScenario("S09_CommandPalette_QuickOpenFileSwitch", () =>
        {
            ctx.FocusMainWindow();
            string? shot = null;
            try
            {
                OpenWorkspaceFileViaPalette(ctx, "utils.py");

                var langBlock = RequireByAutomationId(ctx, "StatusBar.Language");
                ctx.EnsureTrue(
                    WaitUntil(
                        ctx,
                        () => ctx.ReadElementText(langBlock).Contains("Python", StringComparison.OrdinalIgnoreCase),
                        4000),
                    $"Opening utils.py did not update StatusBar.Language to Python (got '{ctx.ReadElementText(langBlock)}').");

                var tab = ctx.FindByNameContains(ctx.MainWindow, "utils.py", 3000);
                ctx.EnsureTrue(
                    tab != null,
                    "Opening utils.py via Quick Open did not display 'utils.py' in editor chrome.");

                shot = ctx.CaptureScreenshot("win_s09_quick_open.png");

                // Restore Program.cs as active document
                OpenWorkspaceFileViaPalette(ctx, "Program.cs");
                WaitUntil(
                    ctx,
                    () => ctx.ReadElementText(RequireByAutomationId(ctx, "StatusBar.Language"))
                             .Contains("C#", StringComparison.OrdinalIgnoreCase),
                    3000);
            }
            finally
            {
                SafeCleanup(() => CloseCommandPaletteIfOpen(ctx));
            }

            ctx.AssertResponsive();
            return shot;
        });
    }

    private static void S10_CommandPalette_NoMatchAndRapidCycles(LiveUiContext ctx)
    {
        ctx.RunScenario("S10_CommandPalette_NoMatchAndRapidCycles", () =>
        {
            ctx.FocusMainWindow();
            try
            {
                var search = OpenCommandPalette(ctx);
                ctx.ClickElement(search);
                ctx.ClearAndSendText("zzzz_no_such_command_xyz_999");

                ctx.EnsureTrue(
                    WaitUntil(
                        ctx,
                        () => ctx.ReadElementText(search).Contains("zzzz", StringComparison.OrdinalIgnoreCase),
                        2000),
                    $"Expected CommandPalette.SearchBox to receive no-match query, got '{ctx.ReadElementText(search)}'.");

                ctx.EnsureTrue(
                    WaitVisible(ctx, "CommandPalette.List", 2500),
                    "CommandPalette.List should remain visible on bogus no-match query.");
                ctx.Sleep(250);

                // CommandPalette selects index 0 and closes on Enter whenever _filteredItems.Count > 0;
                // on 0 matches, pressing Enter must be a safe no-op that leaves SearchBox open.
                ctx.SendKey(VK_RETURN);
                ctx.Sleep(200);
                ctx.EnsureTrue(
                    IsVisible(ctx, "CommandPalette.SearchBox"),
                    "Pressing Enter on empty Command Palette results unexpectedly dismissed the palette.");
                ctx.AssertResponsive();
                CloseCommandPaletteIfOpen(ctx);

                // Rapid open / close stability cycles
                for (int i = 0; i < 4; i++)
                {
                    ctx.SendKey(VK_P, ctrl: true, shift: true);
                    ctx.Sleep(130);
                    ctx.SendKey(VK_ESCAPE);
                    ctx.Sleep(130);
                }

                CloseCommandPaletteIfOpen(ctx);
                ctx.EnsureTrue(
                    !IsVisible(ctx, "CommandPalette.SearchBox"),
                    "Command Palette stuck open after rapid open/close cycles.");
            }
            finally
            {
                SafeCleanup(() => CloseCommandPaletteIfOpen(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S11_ViewToggles_SidebarBottomToolbar(LiveUiContext ctx)
    {
        ctx.RunScenario("S11_ViewToggles_SidebarBottomToolbar", () =>
        {
            ctx.FocusMainWindow();
            EnsureBaselineChromeState(ctx);

            try
            {
                // 1. Toggle Bottom Panel hide & restore
                RunPaletteCommand(ctx, ">Toggle Bottom Panel", "Toggle Bottom Panel");
                ctx.EnsureTrue(
                    WaitUntil(ctx, () => !IsVisible(ctx, "Shell.BottomTabs"), 3500),
                    ">Toggle Bottom Panel did not hide Shell.BottomTabs.");
                RunPaletteCommand(ctx, ">Toggle Bottom Panel", "Toggle Bottom Panel");
                ctx.EnsureTrue(
                    WaitVisible(ctx, "Shell.BottomTabs", 3500),
                    ">Toggle Bottom Panel did not restore Shell.BottomTabs.");

                // 2. Toggle Sidebar hide & restore
                RunPaletteCommand(ctx, ">Toggle Sidebar", "Toggle Sidebar");
                ctx.EnsureTrue(
                    WaitUntil(ctx, () => !IsVisible(ctx, "Shell.SidebarTabs"), 3500),
                    ">Toggle Sidebar did not hide Shell.SidebarTabs.");
                RunPaletteCommand(ctx, ">Toggle Sidebar", "Toggle Sidebar");
                ctx.EnsureTrue(
                    WaitVisible(ctx, "Shell.SidebarTabs", 3500),
                    ">Toggle Sidebar did not restore Shell.SidebarTabs.");

                // 3. Toggle Toolbar hide & restore (observed via UIA-peered Toolbar.Edit.ToggleLineComment)
                RunPaletteCommand(ctx, ">Toggle Toolbar", "Toggle Toolbar");
                ctx.EnsureTrue(
                    WaitUntil(ctx, () => !IsToolbarVisible(ctx), 3500),
                    ">Toggle Toolbar did not hide the toolbar.");
                RunPaletteCommand(ctx, ">Toggle Toolbar", "Toggle Toolbar");
                ctx.EnsureTrue(
                    WaitUntil(ctx, () => IsToolbarVisible(ctx), 3500),
                    ">Toggle Toolbar did not restore the toolbar.");
            }
            finally
            {
                SafeCleanup(() => EnsureBaselineChromeState(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S12_ZenMode_EnterAndRestoreExactState(LiveUiContext ctx)
    {
        ctx.RunScenario("S12_ZenMode_EnterAndRestoreExactState", () =>
        {
            ctx.FocusMainWindow();
            EnsureBaselineChromeState(ctx);

            var editorInitial = ctx.GetBounds(RequireByAutomationId(ctx, "Editor.Canvas"));
            string? shot = null;

            try
            {
                RunPaletteCommand(ctx, ">Toggle Zen Mode", "Toggle Zen Mode");

                string[] hiddenInZenIds =
                {
                    "Shell.MainMenu",
                    "Toolbar.Edit.ToggleLineComment",
                    "Shell.SidebarTabs",
                    "Shell.BottomTabs",
                    "StatusBar.Language"
                };

                ctx.EnsureTrue(
                    WaitUntil(ctx, () => hiddenInZenIds.All(id => !IsVisible(ctx, id)), 4000),
                    "Entering Zen Mode did not hide all surrounding shell chrome regions.");

                var editorZen = ctx.GetBounds(RequireByAutomationId(ctx, "Editor.Canvas"));
                ctx.EnsureTrue(
                    editorZen.Width > editorInitial.Width + 150 && editorZen.Height > editorInitial.Height + 120,
                    $"Expected Editor.Canvas to expand in Zen Mode (before={editorInitial.Width:0}x{editorInitial.Height:0}, zen={editorZen.Width:0}x{editorZen.Height:0}).");

                shot = ctx.CaptureScreenshot("win_s12_zen.png");

                // Exit Zen Mode via Command Palette (menu & toolbar are hidden during Zen Mode)
                RunPaletteCommand(ctx, ">Toggle Zen Mode", "Toggle Zen Mode");

                ctx.EnsureTrue(
                    WaitUntil(ctx, () => hiddenInZenIds.All(id => IsVisible(ctx, id)), 4000),
                    "Exiting Zen Mode did not restore exact pre-Zen shell chrome visibility.");
            }
            finally
            {
                SafeCleanup(() => EnsureBaselineChromeState(ctx));
            }

            ctx.AssertResponsive();
            return shot;
        });
    }

    private static void S13_WindowResize_1024x700_And_1280x800(LiveUiContext ctx)
    {
        ctx.RunScenario("S13_WindowResize_1024x700_And_1280x800", () =>
        {
            ctx.FocusMainWindow();
            try
            {
                ctx.ResizeMainWindow(1024, 700);
                ctx.Sleep(350);

                var smallWin = ctx.GetBounds(ctx.MainWindow);
                ctx.EnsureTrue(
                    Math.Abs(smallWin.Width - 1024) <= 80 && Math.Abs(smallWin.Height - 700) <= 80,
                    $"Expected window size ~1024x700, got {smallWin.Width:0}x{smallWin.Height:0}.");

                var statusSmall = ctx.GetBounds(RequireByAutomationId(ctx, "StatusBar.Language"));
                var editorSmall = ctx.GetBounds(RequireByAutomationId(ctx, "Editor.Canvas"));
                ctx.EnsureTrue(
                    statusSmall.Bottom <= smallWin.Bottom + 16 && editorSmall.Width > 180 && editorSmall.Height > 120,
                    "StatusBar or Editor.Canvas clipped improperly at 1024x700.");
                ctx.AssertResponsive();

                ctx.ResizeMainWindow(1280, 800);
                ctx.Sleep(350);

                var normalWin = ctx.GetBounds(ctx.MainWindow);
                ctx.EnsureTrue(
                    Math.Abs(normalWin.Width - 1280) <= 80 && Math.Abs(normalWin.Height - 800) <= 80
                    && normalWin.Width > smallWin.Width + 150,
                    $"Expected restored window size ~1280x800, got {normalWin.Width:0}x{normalWin.Height:0}.");

                ctx.EnsureTrue(
                    WaitVisible(ctx, "StatusBar.Language", 3000) && WaitVisible(ctx, "Editor.Canvas", 3000),
                    "Shell chrome missing after restoring 1280x800.");
            }
            finally
            {
                SafeCleanup(() => ctx.ResizeMainWindow(1280, 800));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S14_ExtensionToolbarAndStatusItems_LoadedLive(LiveUiContext ctx)
    {
        ctx.RunScenario("S14_ExtensionToolbarAndStatusItems_LoadedLive", () =>
        {
            ctx.FocusMainWindow();

            ctx.EnsureTrue(
                WaitUntil(ctx, () => ExtensionToolbarIds.All(id => IsVisible(ctx, id)), 6000),
                $"Expected live extension toolbar buttons ({string.Join(", ", ExtensionToolbarIds)}) to be loaded and visible.");

            var cargoStatus = ctx.FindByNameContains(ctx.MainWindow, "Cargo:", 4000);
            ctx.EnsureTrue(
                cargoStatus != null && !cargoStatus.Current.IsOffscreen,
                "Expected Languages extension status bar item ('Cargo: ...') inside status bar.");

            var cargoBounds = ctx.GetBounds(cargoStatus!);
            ctx.EnsureTrue(
                cargoBounds.Width > 10 && cargoBounds.Height > 5,
                "Languages extension status bar item has zero bounds.");

            // Confirm Extensions sidebar shows live installed status ("Uninstall") and return to Explorer
            try
            {
                ActivateExplorer(ctx);
                ctx.ClickElement(RequireByAutomationId(ctx, "ActivityBar.Extensions"));
                var sidebarTabs = RequireByAutomationId(ctx, "Shell.SidebarTabs");
                var uninstallBtn = ctx.FindByName(sidebarTabs, "Uninstall", 3500, ControlType.Button);
                ctx.EnsureTrue(
                    uninstallBtn != null,
                    "Expected at least one pre-installed live plugin with 'Uninstall' button in Extensions sidebar.");
            }
            finally
            {
                SafeCleanup(() => ActivateExplorer(ctx));
            }

            ctx.AssertResponsive();
            return null;
        });
    }

    private static void S15_HelpCenter_F1ContextSearchAndIllustrations(LiveUiContext ctx)
    {
        ctx.RunScenario("S15_HelpCenter_F1ContextSearchAndIllustrations", () =>
        {
            ctx.FocusMainWindow();
            EnsureBaselineChromeState(ctx);
            AutomationElement? helpWin = null;
            string? shot = null;

            try
            {
                ctx.SendKey(VK_F1);
                helpWin = ctx.WaitForChildWindow(automationId: "Help.Window", timeoutMs: 5000);
                ctx.EnsureTrue(helpWin != null, "Pressing F1 did not open Help.Window.");

                var titleEl = ctx.FindByAutomationId(helpWin!, "Help.ContentTitle", 3500);
                ctx.EnsureTrue(titleEl != null, "Help.ContentTitle not found inside Help.Window.");
                string initialTitle = ctx.ReadElementText(titleEl!);
                ctx.EnsureTrue(
                    !string.IsNullOrWhiteSpace(initialTitle),
                    "Help.ContentTitle was empty on Help.Window open.");

                var searchBox = ctx.FindByAutomationId(helpWin!, "Help.SearchBox", 3500);
                ctx.EnsureTrue(searchBox != null, "Help.SearchBox not found inside Help.Window.");
                ctx.ClickElement(searchBox!);
                ctx.ClearAndSendText("debugging");
                ctx.Sleep(300);

                var topicList = ctx.FindByAutomationId(helpWin!, "Help.TopicList", 3500);
                ctx.EnsureTrue(topicList != null, "Help.TopicList not found inside Help.Window.");

                var debugTopic = ctx.FindByName(topicList!, "Debugging & DAP", 3500)
                              ?? ctx.FindByNameContains(topicList!, "Debugging", 2000);
                ctx.EnsureTrue(
                    debugTopic != null,
                    "Searching 'debugging' in Help.SearchBox did not show 'Debugging & DAP' in Help.TopicList.");

                ctx.ClickElement(debugTopic!);
                string latestTitle = string.Empty;
                ctx.EnsureTrue(
                    WaitUntil(
                        ctx,
                        () =>
                        {
                            var currentTitleEl = ctx.FindByAutomationId(helpWin!, "Help.ContentTitle", 200);
                            if (currentTitleEl == null)
                            {
                                return false;
                            }

                            latestTitle = ctx.ReadElementText(currentTitleEl);
                            return latestTitle.Contains("Debugging", StringComparison.OrdinalIgnoreCase);
                        },
                        3500),
                    $"Selecting 'Debugging & DAP' did not update Help.ContentTitle (got '{latestTitle}').");

                ctx.EnsureTrue(
                    ctx.FindByAutomationId(helpWin!, "Help.BackButton", 2500) != null
                    && ctx.FindByAutomationId(helpWin!, "Help.ForwardButton", 2500) != null
                    && ctx.FindByAutomationId(helpWin!, "Help.TryItButton", 2500) != null
                    && ctx.FindByAutomationId(helpWin!, "Help.CloseButton", 2500) != null,
                    "Expected Back, Forward, TryIt, and Close buttons inside Help.Window.");

                IntPtr helpHwnd = new IntPtr(helpWin!.Current.NativeWindowHandle);
                shot = ctx.CaptureScreenshot("win_s15_help_center.png", helpHwnd != IntPtr.Zero ? (IntPtr?)helpHwnd : null);

                ctx.SendKey(VK_ESCAPE);
                ctx.Sleep(250);
                var stillOpen = ctx.WaitForChildWindow(automationId: "Help.Window", timeoutMs: 400);
                if (stillOpen != null)
                {
                    ctx.CloseWindow(stillOpen);
                }

                helpWin = null;
            }
            finally
            {
                if (helpWin != null)
                {
                    SafeCleanup(() => ctx.CloseWindow(helpWin));
                }

                SafeCleanup(() => ctx.FocusMainWindow());
            }

            ctx.AssertResponsive();
            return shot;
        });
    }

    private static AutomationElement RequireByAutomationId(LiveUiContext ctx, string automationId, int timeoutMs = 4000)
    {
        var el = ctx.FindByAutomationId(ctx.MainWindow, automationId, timeoutMs);
        ctx.EnsureTrue(el != null, $"Required UI element '{automationId}' was not found within {timeoutMs}ms.");
        return el!;
    }

    private static bool IsElementVisibleInstance(LiveUiContext ctx, AutomationElement el)
    {
        try
        {
            if (el.Current.IsOffscreen)
            {
                return false;
            }

            var bounds = ctx.GetBounds(el);
            return !bounds.IsEmpty && bounds.Width > 1 && bounds.Height > 1;
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private static bool IsVisible(LiveUiContext ctx, string automationId)
    {
        var el = ctx.FindByAutomationId(ctx.MainWindow, automationId, 120);
        return el != null && IsElementVisibleInstance(ctx, el);
    }

    private static bool IsToolbarVisible(LiveUiContext ctx)
        => IsVisible(ctx, "Toolbar.Edit.ToggleLineComment");

    private static bool IsStatusBarVisible(LiveUiContext ctx)
        => IsVisible(ctx, "StatusBar.Language") || IsVisible(ctx, "StatusBar.GitBranch");

    private static bool WaitVisible(LiveUiContext ctx, string automationId, int timeoutMs = 4000)
        => WaitUntil(ctx, () => IsVisible(ctx, automationId), timeoutMs);

    private static bool WaitUntil(LiveUiContext ctx, Func<bool> predicate, int timeoutMs = 4000, int pollMs = 100)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
            {
                return true;
            }

            ctx.Sleep(pollMs);
        }

        return predicate();
    }

    private static AutomationElement OpenCommandPalette(LiveUiContext ctx)
    {
        ctx.FocusMainWindow();
        ctx.SendKey(VK_P, ctrl: true, shift: true);
        ctx.EnsureTrue(
            WaitVisible(ctx, "CommandPalette.SearchBox", 3500),
            "Ctrl+Shift+P did not open CommandPalette.SearchBox.");
        return RequireByAutomationId(ctx, "CommandPalette.SearchBox", 1500);
    }

    private static void RunPaletteCommand(LiveUiContext ctx, string commandText, string expectedMatchSubstring)
    {
        var search = OpenCommandPalette(ctx);
        ctx.ClickElement(search);
        ctx.ClearAndSendText(commandText);
        ctx.Sleep(250);

        var list = RequireByAutomationId(ctx, "CommandPalette.List", 2500);
        var match = ctx.FindByNameContains(list, expectedMatchSubstring, 3000);
        ctx.EnsureTrue(
            match != null,
            $"Command Palette query '{commandText}' did not match '{expectedMatchSubstring}'.");

        ctx.SendKey(VK_RETURN);
        ctx.EnsureTrue(
            WaitUntil(ctx, () => !IsVisible(ctx, "CommandPalette.SearchBox"), 3500),
            $"Command Palette remained open after executing '{commandText}'.");
        ctx.Sleep(200);
    }

    private static void OpenWorkspaceFileViaPalette(LiveUiContext ctx, string fileName)
    {
        var search = OpenCommandPalette(ctx);
        ctx.ClickElement(search);
        ctx.ClearAndSendText(fileName);
        ctx.Sleep(300);

        var list = RequireByAutomationId(ctx, "CommandPalette.List", 2500);
        var match = ctx.FindByNameContains(list, fileName, 3500);
        ctx.EnsureTrue(
            match != null,
            $"Quick Open query '{fileName}' did not list matching file.");

        ctx.SendKey(VK_RETURN);
        ctx.EnsureTrue(
            WaitUntil(ctx, () => !IsVisible(ctx, "CommandPalette.SearchBox"), 3500),
            $"Quick Open remained open after selecting '{fileName}'.");
        ctx.Sleep(300);
    }

    private static void CloseCommandPaletteIfOpen(LiveUiContext ctx)
    {
        if (IsVisible(ctx, "CommandPalette.SearchBox"))
        {
            ctx.SendKey(VK_ESCAPE);
            WaitUntil(ctx, () => !IsVisible(ctx, "CommandPalette.SearchBox"), 2500);
            ctx.Sleep(100);
        }
    }

    private static void DismissActivePopup(LiveUiContext ctx)
    {
        ctx.SendKey(VK_ESCAPE);
        ctx.Sleep(120);
        ctx.SendKey(VK_ESCAPE);
        ctx.Sleep(100);
    }

    private static void EnsureSidebarVisible(LiveUiContext ctx)
    {
        if (!IsVisible(ctx, "Shell.SidebarTabs"))
        {
            RunPaletteCommand(ctx, ">Toggle Sidebar", "Toggle Sidebar");
            WaitVisible(ctx, "Shell.SidebarTabs", 3000);
        }
    }

    private static void ActivateExplorer(LiveUiContext ctx)
    {
        EnsureSidebarVisible(ctx);
        var sidebarTabs = ctx.FindByAutomationId(ctx.MainWindow, "Shell.SidebarTabs", 1000);
        var explorerHeader = sidebarTabs != null ? ctx.FindByNameContains(sidebarTabs, "EXPLORER", 300) : null;
        if (explorerHeader == null || !IsElementVisibleInstance(ctx, explorerHeader))
        {
            var explorerBtn = ctx.FindByAutomationId(ctx.MainWindow, "ActivityBar.Explorer", 2000);
            if (explorerBtn != null)
            {
                ctx.ClickElement(explorerBtn);
                ctx.Sleep(200);
            }
        }
    }

    private static void EnsureBaselineChromeState(LiveUiContext ctx)
    {
        CloseCommandPaletteIfOpen(ctx);

        // Check Zen Mode using UIA-peered controls (MainMenu AND StatusBar.Language/GitBranch hidden)
        if (!IsVisible(ctx, "Shell.MainMenu") && !IsStatusBarVisible(ctx))
        {
            RunPaletteCommand(ctx, ">Toggle Zen Mode", "Toggle Zen Mode");
            ctx.Sleep(250);
        }

        if (!IsVisible(ctx, "Shell.MainMenu"))
        {
            RunPaletteCommand(ctx, ">Toggle Menu Bar", "Toggle Menu Bar");
        }

        if (!IsToolbarVisible(ctx))
        {
            RunPaletteCommand(ctx, ">Toggle Toolbar", "Toggle Toolbar");
        }

        if (!IsVisible(ctx, "Shell.SidebarTabs"))
        {
            RunPaletteCommand(ctx, ">Toggle Sidebar", "Toggle Sidebar");
        }

        if (!IsVisible(ctx, "Shell.BottomTabs"))
        {
            RunPaletteCommand(ctx, ">Toggle Bottom Panel", "Toggle Bottom Panel");
        }

        if (!IsStatusBarVisible(ctx))
        {
            RunPaletteCommand(ctx, ">Toggle Status Bar", "Toggle Status Bar");
        }

        ActivateExplorer(ctx);
        ctx.ResizeMainWindow(1280, 800);
        ctx.Sleep(200);
    }

    private static bool ContainsGarbledText(string text)
        => text.Contains('\uFFFD')
           || text.Contains("âš", StringComparison.Ordinal)
           || text.Contains("ðŸ", StringComparison.Ordinal);

    private static void SafeCleanup(Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch
        {
            // Preserve the primary scenario failure exception if cleanup also fails.
        }
    }
}
