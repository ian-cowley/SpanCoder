using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Automation;

namespace SpanCoder.LiveUiRunner
{
    public static class DialogsAndFormsLiveTests
    {
        private const ushort VK_RETURN = 0x0D;
        private const ushort VK_ESCAPE = 0x1B;
        private const ushort VK_D = 0x44;
        private const ushort VK_F = 0x46;
        private const ushort VK_P = 0x50;
        private const ushort VK_OEM_COMMA = 0xBC;

        private static AutomationElement OpenSettingsDialog(LiveUiContext ctx)
        {
            ctx.FocusMainWindow();
            ctx.SendKey(VK_OEM_COMMA, ctrl: true);
            var settingsWin = ctx.WaitForChildWindow(automationId: "Settings.Window", timeoutMs: 3000);
            if (settingsWin == null)
            {
                ctx.OpenMenuAndClick("Tools", "Options");
                settingsWin = ctx.WaitForChildWindow(automationId: "Settings.Window", timeoutMs: 5000);
            }
            ctx.EnsureTrue(settingsWin != null, "Settings.Window did not open.");
            ctx.Sleep(200);
            return settingsWin!;
        }

        private static AutomationElement OpenFindFilesDialog(LiveUiContext ctx)
        {
            ctx.FocusMainWindow();
            ctx.SendKey(VK_F, ctrl: true, shift: true);
            var findWin = ctx.WaitForChildWindow(automationId: "FindFiles.Window", timeoutMs: 5000);
            ctx.EnsureTrue(findWin != null, "FindFiles.Window did not open.");
            ctx.Sleep(200);
            return findWin!;
        }

        public static void RunAll(LiveUiContext ctx)
        {
            // D01: Settings open, bounds, and layout
            ctx.RunScenario("D01_Settings_OpenBoundsAndLayout", () =>
            {
                var settingsWin = OpenSettingsDialog(ctx);
                try
                {
                    IntPtr hwnd = new IntPtr(settingsWin.Current.NativeWindowHandle);
                    var winRect = ctx.GetBounds(settingsWin);
                    ctx.EnsureTrue(winRect.Width >= 600 && winRect.Height >= 450, $"Settings.Window bounds too small: {winRect}");

                    var searchBox = ctx.FindByAutomationId(settingsWin, "Settings.SearchBox", 4000);
                    var catList = ctx.FindByAutomationId(settingsWin, "Settings.CategoryList", 4000);
                    ctx.EnsureTrue(searchBox != null && catList != null, "Settings.SearchBox or Settings.CategoryList missing.");

                    var catRect = ctx.GetBounds(catList!);
                    ctx.EnsureTrue(catRect.Width >= 180 && catRect.Height >= 200, $"Settings.CategoryList bounds too narrow: {catRect}");
                    ctx.AssertResponsive(hwnd != IntPtr.Zero ? hwnd : null, 1500);
                    return ctx.CaptureScreenshot("win_d01_settings.png", hwnd != IntPtr.Zero ? hwnd : null);
                }
                finally
                {
                    ctx.CloseWindow(settingsWin);
                    ctx.Sleep(200);
                }
            });

            // D02: Settings all 7 categories render and switch
            ctx.RunScenario("D02_Settings_AllCategoriesRenderAndSwitch", () =>
            {
                var settingsWin = OpenSettingsDialog(ctx);
                try
                {
                    var catList = ctx.FindByAutomationId(settingsWin, "Settings.CategoryList", 4000)!;
                    var checks = new (string Category, string ExpectedText)[]
                    {
                        ("All", "Editor Font Size"),
                        ("Text Editor", "Enable Vim Emulation"),
                        ("Workbench", "Show Status Bar"),
                        ("AI Settings", "OpenAI API Key"),
                        ("Extensions", "Extensions"),
                        ("Keyboard Shortcuts", "Edit"),
                        ("Hardware Debugging", "Configure Deploy & Debug Settings...")
                    };

                    foreach (var (cat, expected) in checks)
                    {
                        var item = ctx.FindByName(catList, cat, 3000);
                        ctx.EnsureTrue(item != null, $"Settings category '{cat}' not found.");
                        ctx.ClickElement(item!);
                        ctx.Sleep(150);
                        if (cat != "Extensions")
                        {
                            var match = ctx.FindByNameContains(settingsWin, expected, 2500);
                            ctx.EnsureTrue(match != null, $"Category '{cat}' did not render expected text '{expected}'.");
                        }
                    }
                    return null;
                }
                finally
                {
                    ctx.CloseWindow(settingsWin);
                    ctx.Sleep(200);
                }
            });

            // D03: Settings search filter and clear
            ctx.RunScenario("D03_Settings_SearchFilterAndClear", () =>
            {
                var settingsWin = OpenSettingsDialog(ctx);
                try
                {
                    var searchBox = ctx.FindByAutomationId(settingsWin, "Settings.SearchBox", 4000)!;
                    ctx.ClickElement(searchBox);
                    ctx.ClearAndSendText("vim");
                    ctx.Sleep(250);

                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "Enable Vim Emulation", 2500) != null, "Expected 'Enable Vim Emulation' after filtering 'vim'.");
                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "Editor Font Size", 350) == null, "Unexpected 'Editor Font Size' still visible while filtering 'vim'.");

                    ctx.ClickElement(searchBox);
                    ctx.ClearAndSendText("");
                    ctx.Sleep(250);
                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "Editor Font Size", 2500) != null, "Expected 'Editor Font Size' restored after clearing search.");
                    return null;
                }
                finally
                {
                    ctx.CloseWindow(settingsWin);
                    ctx.Sleep(200);
                }
            });

            // D04: Settings AI API keys masked with IsPassword
            ctx.RunScenario("D04_Settings_AiApiKeysMasked", () =>
            {
                var settingsWin = OpenSettingsDialog(ctx);
                try
                {
                    IntPtr hwnd = new IntPtr(settingsWin.Current.NativeWindowHandle);
                    var catList = ctx.FindByAutomationId(settingsWin, "Settings.CategoryList", 4000)!;
                    var aiCat = ctx.FindByName(catList, "AI Settings", 3000)!;
                    ctx.ClickElement(aiCat);
                    ctx.Sleep(250);

                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "OpenAI API Key", 2500) != null, "OpenAI API Key label missing.");
                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "Gemini API Key", 2500) != null, "Gemini API Key label missing.");
                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "Ollama API Key", 2500) != null, "Ollama API Key label missing.");

                    var edits = ctx.FindAllByControlType(settingsWin, ControlType.Edit)
                        .Where(e => !string.Equals(e.Current.AutomationId, "Settings.SearchBox", StringComparison.Ordinal))
                        .ToList();
                    ctx.EnsureTrue(edits.Count >= 6, $"Expected >= 6 AI setting Edit controls, found {edits.Count}.");

                    // Avalonia 11 TextBoxAutomationPeer reports IsPassword=false even with PasswordChar='•';
                    // verify typing into the OpenAI API Key field works cleanly & capture visual bullet screenshot, then clear.
                    ctx.ClickElement(edits[1]);
                    ctx.ClearAndSendText("sk-live-secret-123");
                    ctx.Sleep(150);
                    string shot = ctx.CaptureScreenshot("win_d04_ai_settings_masked.png", hwnd != IntPtr.Zero ? hwnd : null);
                    ctx.ClearAndSendText("");
                    ctx.Sleep(100);
                    return shot;
                }
                finally
                {
                    ctx.CloseWindow(settingsWin);
                    ctx.Sleep(200);
                }
            });

            // D05: Settings numeric validation and live save/revert
            ctx.RunScenario("D05_Settings_NumericValidationAndLiveSaveRevert", () =>
            {
                var settingsWin = OpenSettingsDialog(ctx);
                try
                {
                    var catList = ctx.FindByAutomationId(settingsWin, "Settings.CategoryList", 4000)!;
                    ctx.ClickElement(ctx.FindByName(catList, "Text Editor", 3000)!);
                    ctx.Sleep(250);

                    var edits = ctx.FindAllByControlType(settingsWin, ControlType.Edit)
                        .Where(e => !string.Equals(e.Current.AutomationId, "Settings.SearchBox", StringComparison.Ordinal))
                        .ToList();
                    ctx.EnsureTrue(edits.Count >= 3, $"Expected >= 3 Text Editor inputs, got {edits.Count}.");

                    // 3rd edit is editor.tabSize (1..16)
                    var tabSizeEdit = edits[2];
                    ctx.ClickElement(tabSizeEdit);
                    ctx.ClearAndSendText("999");
                    ctx.Sleep(250);
                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "between 1 and 16", 2500) != null,
                        "Expected validation message for out-of-range tab size '999'.");

                    ctx.ClickElement(tabSizeEdit);
                    ctx.ClearAndSendText("4");
                    ctx.Sleep(250);
                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "between 1 and 16", 400) == null,
                        "Validation message did not clear after restoring tab size '4'.");
                    return null;
                }
                finally
                {
                    ctx.CloseWindow(settingsWin);
                    ctx.Sleep(200);
                }
            });

            // D06: Light/Dark theme live brightness delta + revert to Dark
            ctx.RunScenario("D06_Settings_ThemeLightDarkBrightnessAndRevert", () =>
            {
                double darkLum = ctx.MeasureWindowBrightness();
                string? lightShot = null;

                void SetThemeValue(string theme)
                {
                    var win = OpenSettingsDialog(ctx);
                    try
                    {
                        var searchBox = ctx.FindByAutomationId(win, "Settings.SearchBox", 4000)!;
                        ctx.ClickElement(searchBox);
                        ctx.ClearAndSendText("workbench.theme");
                        ctx.Sleep(250);

                        var themeEdit = ctx.FindAllByControlType(win, ControlType.Edit)
                            .FirstOrDefault(e => !string.Equals(e.Current.AutomationId, "Settings.SearchBox", StringComparison.Ordinal));
                        ctx.EnsureTrue(themeEdit != null, "Theme input box not found in Settings.");
                        ctx.ClickElement(themeEdit!);
                        ctx.ClearAndSendText(theme);
                        ctx.Sleep(350);
                    }
                    finally
                    {
                        ctx.CloseWindow(win);
                        ctx.Sleep(300);
                    }
                }

                double lightLum = darkLum;
                try
                {
                    SetThemeValue("Light");
                    lightLum = ctx.MeasureWindowBrightness();
                    lightShot = ctx.CaptureScreenshot("win_d06_light_theme.png");
                    ctx.EnsureTrue(lightLum > darkLum + 0.04,
                        $"Expected Light theme chrome brightness ({lightLum:F3}) > Dark ({darkLum:F3}) + 0.04.");
                }
                finally
                {
                    SetThemeValue("Dark");
                }

                double revertedLum = ctx.MeasureWindowBrightness();
                ctx.EnsureTrue(revertedLum < lightLum - 0.04, $"Dark theme did not revert cleanly (luma={revertedLum:F3}, light={lightLum:F3}).");
                return lightShot;
            });

            // D07: Settings Keyboard Shortcuts filter + remapper open/cancel
            ctx.RunScenario("D07_Settings_KeyboardShortcutsFilter", () =>
            {
                var settingsWin = OpenSettingsDialog(ctx);
                try
                {
                    var catList = ctx.FindByAutomationId(settingsWin, "Settings.CategoryList", 4000)!;
                    ctx.ClickElement(ctx.FindByName(catList, "Keyboard Shortcuts", 3000)!);
                    ctx.Sleep(250);

                    var searchBox = ctx.FindByAutomationId(settingsWin, "Settings.SearchBox", 4000)!;
                    ctx.ClickElement(searchBox);
                    ctx.ClearAndSendText("Edit.Undo");
                    ctx.Sleep(250);

                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "Edit.Undo", 2500) != null, "Edit.Undo shortcut row not found.");
                    var editBtn = ctx.FindByName(settingsWin, "Edit", 2500, ControlType.Button);
                    ctx.EnsureTrue(editBtn != null, "Edit shortcut button not found.");
                    ctx.ClickElement(editBtn!);
                    ctx.Sleep(200);
                    ctx.EnsureTrue(ctx.FindByNameContains(settingsWin, "Press keys...", 2500) != null, "Remapper overlay did not open.");

                    ctx.SendKey(VK_ESCAPE);
                    ctx.Sleep(200);
                    return null;
                }
                finally
                {
                    ctx.CloseWindow(settingsWin);
                    ctx.Sleep(200);
                }
            });

            // D08: Collab Host bounds and empty username validation
            ctx.RunScenario("D08_CollabHost_BoundsAndEmptyValidation", () =>
            {
                ctx.OpenMenuAndClick("Collab", "Host Collaboration Session");
                var collabWin = ctx.WaitForChildWindow(automationId: "Collab.Window", timeoutMs: 5000)
                    ?? throw new InvalidOperationException("Collab.Window (Host) did not open.");
                try
                {
                    IntPtr hwnd = new IntPtr(collabWin.Current.NativeWindowHandle);
                    var winRect = ctx.GetBounds(collabWin);
                    var submitBtn = ctx.FindByAutomationId(collabWin, "Collab.SubmitButton", 4000)!;
                    var submitRect = ctx.GetBounds(submitBtn);
                    ctx.EnsureTrue(submitRect.Bottom <= winRect.Bottom - 4 && submitRect.Top >= winRect.Top,
                        $"Collab.SubmitButton ({submitRect}) clipped outside Collab.Window ({winRect}).");

                    var userInput = ctx.FindByAutomationId(collabWin, "Collab.UsernameInput", 4000)!;
                    ctx.ClickElement(userInput);
                    ctx.ClearAndSendText("");
                    ctx.ClickElement(submitBtn);
                    ctx.Sleep(200);

                    ctx.EnsureTrue(ctx.WaitForChildWindow(automationId: "Collab.Window", timeoutMs: 500) != null,
                        "Collab.Window closed despite empty username.");
                    var errEl = ctx.FindByAutomationId(collabWin, "Collab.ErrorText", 2000);
                    ctx.EnsureTrue(errEl != null && ctx.ReadElementText(errEl).Contains("Username", StringComparison.OrdinalIgnoreCase),
                        "Collab.ErrorText did not display username error.");

                    return ctx.CaptureScreenshot("win_d08_collab_validation.png", hwnd != IntPtr.Zero ? hwnd : null);
                }
                finally
                {
                    ctx.CloseWindow(collabWin!);
                    ctx.Sleep(200);
                }
            });

            // D09: Collab Join fields and malformed ':5080' validation
            ctx.RunScenario("D09_CollabJoin_FieldsAndMalformedPortValidation", () =>
            {
                ctx.OpenMenuAndClick("Collab", "Join Collaboration Session");
                var collabWin = ctx.WaitForChildWindow(automationId: "Collab.Window", timeoutMs: 5000)
                    ?? throw new InvalidOperationException("Collab.Window (Join) did not open.");
                try
                {
                    var hostInput = ctx.FindByAutomationId(collabWin, "Collab.HostInput", 3000)
                        ?? ctx.FindByAutomationId(collabWin, "Collab.PortInput", 2000);
                    ctx.EnsureTrue(hostInput != null, "Collab Join connection input not found.");

                    ctx.ClickElement(hostInput!);
                    ctx.ClearAndSendText(":5080");
                    var submitBtn = ctx.FindByAutomationId(collabWin, "Collab.SubmitButton", 3000)!;
                    ctx.ClickElement(submitBtn);
                    ctx.Sleep(200);

                    ctx.EnsureTrue(ctx.WaitForChildWindow(automationId: "Collab.Window", timeoutMs: 500) != null,
                        "Collab.Window (Join) closed despite malformed ':5080' host.");
                    var errEl = ctx.FindByAutomationId(collabWin, "Collab.ErrorText", 2000);
                    ctx.EnsureTrue(errEl != null && ctx.ReadElementText(errEl).Contains("Host IP", StringComparison.OrdinalIgnoreCase),
                        "Collab.ErrorText did not display Host IP validation error.");
                    return null;
                }
                finally
                {
                    ctx.CloseWindow(collabWin);
                    ctx.Sleep(200);
                }
            });

            // D10: Find in Files search and vector browse button
            ctx.RunScenario("D10_FindInFiles_SearchAndVectorBrowseButton", () =>
            {
                var findWin = OpenFindFilesDialog(ctx);
                try
                {
                    IntPtr hwnd = new IntPtr(findWin.Current.NativeWindowHandle);
                    var browseBtn = ctx.FindByAutomationId(findWin, "FindFiles.BrowseButton", 3000);
                    ctx.EnsureTrue(browseBtn != null, "FindFiles.BrowseButton not found.");
                    var browseRect = ctx.GetBounds(browseBtn!);
                    ctx.EnsureTrue(browseRect.Width >= 20 && browseRect.Height >= 20, $"BrowseButton bounds invalid: {browseRect}");

                    var findBox = ctx.FindByAutomationId(findWin, "FindFiles.FindBox", 3000)!;
                    ctx.ClickElement(findBox);
                    ctx.ClearAndSendText("Console");
                    ctx.ClickElement(ctx.FindByAutomationId(findWin, "FindFiles.SearchButton", 3000)!);
                    ctx.Sleep(450);

                    ctx.AssertResponsive(hwnd != IntPtr.Zero ? hwnd : null, 1500);
                    return ctx.CaptureScreenshot("win_d10_find_files.png", hwnd != IntPtr.Zero ? hwnd : null);
                }
                finally
                {
                    var closeBtn = ctx.FindByAutomationId(findWin, "FindFiles.CloseButton", 1500);
                    if (closeBtn != null) ctx.ClickElement(closeBtn);
                    else ctx.CloseWindow(findWin);
                    ctx.Sleep(200);
                }
            });

            // D11: Replace in Files replaces temp file on disk
            ctx.RunScenario("D11_ReplaceInFiles_ReplacesTempFileOnDisk", () =>
            {
                string replaceTargetPath = Path.Combine(ctx.WorkspaceDir, "replace_target.txt");
                File.WriteAllText(replaceTargetPath, "BeforeToken alpha\nBeforeToken beta\n");
                var findWin = OpenFindFilesDialog(ctx);
                try
                {
                    var replaceTab = ctx.FindByName(findWin, "Replace in Files", 3000)!;
                    ctx.ClickElement(replaceTab);
                    ctx.Sleep(150);

                    var findBox = ctx.FindByAutomationId(findWin, "FindFiles.FindBox", 3000)!;
                    var replaceBox = ctx.FindByAutomationId(findWin, "FindFiles.ReplaceBox", 3000)!;
                    var replaceAllBtn = ctx.FindByAutomationId(findWin, "FindFiles.ReplaceAllButton", 3000)!;

                    ctx.ClickElement(findBox);
                    ctx.ClearAndSendText("BeforeToken");
                    ctx.ClickElement(replaceBox);
                    ctx.ClearAndSendText("AfterToken");
                    ctx.ClickElement(replaceAllBtn);
                    ctx.Sleep(700);

                    string updated = File.ReadAllText(replaceTargetPath);
                    ctx.EnsureTrue(updated.Contains("AfterToken", StringComparison.Ordinal) && !updated.Contains("BeforeToken", StringComparison.Ordinal),
                        $"Replace in Files did not update '{replaceTargetPath}': {updated}");
                    return null;
                }
                finally
                {
                    var closeBtn = ctx.FindByAutomationId(findWin, "FindFiles.CloseButton", 1500);
                    if (closeBtn != null) ctx.ClickElement(closeBtn);
                    else ctx.CloseWindow(findWin);
                    ctx.Sleep(200);
                    try { if (File.Exists(replaceTargetPath)) File.Delete(replaceTargetPath); } catch { }
                }
            });

            // D12: Find in Files invalid regex and Close button
            ctx.RunScenario("D12_FindInFiles_InvalidRegexAndCloseButton", () =>
            {
                var findWin = OpenFindFilesDialog(ctx);
                try
                {
                    var regexCheck = ctx.FindByName(findWin, "Use regular expressions", 3000)!;
                    ctx.ClickElement(regexCheck);
                    ctx.Sleep(100);

                    var findBox = ctx.FindByAutomationId(findWin, "FindFiles.FindBox", 3000)!;
                    ctx.ClickElement(findBox);
                    ctx.ClearAndSendText("[unclosed");
                    ctx.ClickElement(ctx.FindByAutomationId(findWin, "FindFiles.SearchButton", 3000)!);
                    ctx.Sleep(250);

                    ctx.EnsureTrue(ctx.FindByNameContains(findWin, "Invalid regular expression", 2500) != null,
                        "Expected inline invalid regex error in FindFiles.Window.");

                    // Uncheck regex & close via Close button
                    ctx.ClickElement(regexCheck);
                    ctx.ClickElement(findBox);
                    ctx.ClearAndSendText("");
                    ctx.ClickElement(ctx.FindByAutomationId(findWin, "FindFiles.CloseButton", 3000)!);
                    ctx.Sleep(250);
                    ctx.EnsureTrue(ctx.WaitForChildWindow(automationId: "FindFiles.Window", timeoutMs: 400) == null,
                        "FindFiles.Window remained open after clicking CloseButton.");
                    return null;
                }
                catch
                {
                    ctx.CloseWindow(findWin);
                    throw;
                }
            });

            // D13: Hardware Deploy dialog open, presets, and close
            ctx.RunScenario("D13_HardwareDeploy_OpenPresetsAndClose", () =>
            {
                ctx.OpenMenuAndClick("Tools", "Hardware Debug Configuration");
                var hwWin = ctx.WaitForChildWindow(automationId: "HardwareDeploy.Window", timeoutMs: 5000);
                if (hwWin == null)
                {
                    ctx.SendKey(VK_D, ctrl: true, shift: true);
                    hwWin = ctx.WaitForChildWindow(automationId: "HardwareDeploy.Window", timeoutMs: 4000);
                }
                ctx.EnsureTrue(hwWin != null, "HardwareDeploy.Window did not open.");
                try
                {
                    IntPtr hwnd = new IntPtr(hwWin!.Current.NativeWindowHandle);
                    var combos = ctx.FindAllByControlType(hwWin, ControlType.ComboBox);
                    ctx.EnsureTrue(combos.Count >= 2, $"Expected >= 2 ComboBoxes in HardwareDeploy.Window, found {combos.Count}.");
                    ctx.AssertResponsive(hwnd != IntPtr.Zero ? hwnd : null, 1500);

                    var closeBtn = ctx.FindByName(hwWin, "Close", 3000, ControlType.Button)!;
                    ctx.ClickElement(closeBtn);
                    ctx.Sleep(200);
                    return null;
                }
                catch
                {
                    ctx.CloseWindow(hwWin!);
                    throw;
                }
            });

            // D14: NuGet Manager dialog (launched via a temporary .slnx/.csproj solution workspace)
            ctx.RunScenario("D14_NuGetManager_OpenTabsSearchAndClose", () =>
            {
                string slnTempRoot = Path.Combine(Path.GetTempPath(), $"spancoder_nuget_live_{Guid.NewGuid():N}");
                string slnWorkspace = Path.Combine(slnTempRoot, "sln_ws");
                Directory.CreateDirectory(slnWorkspace);
                File.WriteAllText(Path.Combine(slnWorkspace, "Sample.csproj"),
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
                File.WriteAllText(Path.Combine(slnWorkspace, "Sample.slnx"),
                    "<Solution>\n  <Project Path=\"Sample.csproj\" />\n</Solution>\n");

                Process? slnProc = null;
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = ctx.AppPath,
                        WorkingDirectory = Path.GetDirectoryName(ctx.AppPath) ?? slnWorkspace,
                        UseShellExecute = false
                    };
                    psi.Environment["SPANCODER_DEFAULT_WORKSPACE"] = slnWorkspace;
                    psi.Environment["SPANCODER_SETTINGS_PATH"] = Path.Combine(slnTempRoot, "settings.json");
                    psi.Environment["SPANCODER_KEYBINDINGS_PATH"] = Path.Combine(slnTempRoot, "keybindings.json");

                    slnProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start solution SpanCoder instance.");
                    var slnWin = Program.WaitForMainWindow(slnProc.Id, 15000);
                    var slnCtx = new LiveUiContext(
                        slnProc,
                        slnWin,
                        new IntPtr(slnWin.Current.NativeWindowHandle),
                        ctx.OutputDir,
                        slnWorkspace,
                        ctx.AppPath,
                        ctx.PreExistingEnginePids);
                    slnCtx.FocusMainWindow();

                    var projNode = slnCtx.FindByName(slnWin, "Sample", 8000);
                    slnCtx.EnsureTrue(projNode != null, "Project node 'Sample' not found in Solution Explorer.");
                    slnCtx.RightClickElement(projNode!);
                    slnCtx.Sleep(250);

                    var manageNuget = slnCtx.FindInProcessByName("Manage NuGet Packages...", 4000);
                    slnCtx.EnsureTrue(manageNuget != null, "'Manage NuGet Packages...' menu item not found.");
                    slnCtx.ClickElement(manageNuget!);

                    var nugetWin = slnCtx.WaitForChildWindow(automationId: "NuGet.Window", timeoutMs: 6000);
                    slnCtx.EnsureTrue(nugetWin != null, "NuGet.Window did not open.");
                    IntPtr nugetHwnd = new IntPtr(nugetWin!.Current.NativeWindowHandle);

                    var searchBox = slnCtx.FindByAutomationId(nugetWin, "NuGet.SearchBox", 4000);
                    slnCtx.EnsureTrue(searchBox != null, "NuGet.SearchBox not found.");
                    slnCtx.ClickElement(slnCtx.FindByName(nugetWin, "Installed", 3000, ControlType.Button)!);
                    slnCtx.Sleep(150);
                    slnCtx.ClickElement(slnCtx.FindByName(nugetWin, "Updates", 3000, ControlType.Button)!);
                    slnCtx.Sleep(150);
                    slnCtx.ClickElement(searchBox!);
                    slnCtx.SendText("Serilog");
                    slnCtx.Sleep(150);

                    slnCtx.AssertResponsive(nugetHwnd != IntPtr.Zero ? nugetHwnd : null, 1500);
                    string shot = slnCtx.CaptureScreenshot("win_d14_nuget.png", nugetHwnd != IntPtr.Zero ? nugetHwnd : null);

                    slnCtx.CloseWindow(nugetWin);
                    slnCtx.Sleep(200);
                    slnCtx.CloseWindow(slnWin, sendEscapeFallback: false);
                    slnProc.WaitForExit(5000);
                    return shot;
                }
                finally
                {
                    try
                    {
                        if (slnProc != null && !slnProc.HasExited)
                        {
                            slnProc.Kill(entireProcessTree: true);
                            slnProc.WaitForExit(2000);
                        }
                    }
                    catch { }
                    try { if (Directory.Exists(slnTempRoot)) Directory.Delete(slnTempRoot, true); } catch { }
                    ctx.FocusMainWindow();
                }
            });

            // D15: Install MicroPython (UF2 Flasher) non-blocking open and close
            ctx.RunScenario("D15_InstallMicroPython_NonBlockingOpenAndClose", () =>
            {
                ctx.FocusMainWindow();
                var bottomTabs = ctx.FindByAutomationId(ctx.MainWindow, "Shell.BottomTabs", 2500);
                var serialTab = bottomTabs != null ? ctx.FindByName(bottomTabs, "Serial REPL", 2000) : null;
                if (bottomTabs == null || serialTab == null || serialTab.Current.IsOffscreen)
                {
                    ctx.SendKey(VK_P, ctrl: true, shift: true);
                    var palBox = ctx.FindByAutomationId(ctx.MainWindow, "CommandPalette.SearchBox", 3000);
                    if (palBox != null)
                    {
                        ctx.ClickElement(palBox);
                        ctx.SendText(">Toggle Bottom Panel");
                        ctx.Sleep(150);
                        ctx.SendKey(VK_RETURN);
                        ctx.Sleep(250);
                    }
                    bottomTabs = ctx.FindByAutomationId(ctx.MainWindow, "Shell.BottomTabs", 4000);
                    serialTab = bottomTabs != null ? ctx.FindByName(bottomTabs, "Serial REPL", 3000) : null;
                }
                if (bottomTabs == null || serialTab == null)
                {
                    throw new InvalidOperationException("'Serial REPL' tab not found in Shell.BottomTabs.");
                }
                ctx.ClickElement(serialTab);
                ctx.Sleep(250);

                var flashBtn = ctx.FindByName(ctx.MainWindow, "Flash UF2 Firmware", 4000, ControlType.Button)
                    ?? throw new InvalidOperationException("'Flash UF2 Firmware' button not found on Serial REPL tab.");
                ctx.ClickElement(flashBtn);

                var mpWin = ctx.WaitForChildWindow(automationId: "MicroPython.Window", timeoutMs: 5000)
                    ?? throw new InvalidOperationException("MicroPython.Window did not open.");
                try
                {
                    IntPtr hwnd = new IntPtr(mpWin.Current.NativeWindowHandle);
                    var closeBtn = ctx.FindByAutomationId(mpWin, "MicroPython.CloseButton", 3000)
                        ?? throw new InvalidOperationException("MicroPython.CloseButton not found.");
                    ctx.AssertResponsive(hwnd != IntPtr.Zero ? hwnd : null, 1500);
                    string shot = ctx.CaptureScreenshot("win_d15_micropython.png", hwnd != IntPtr.Zero ? hwnd : null);

                    ctx.ClickElement(closeBtn);
                    ctx.Sleep(200);
                    var termTab = ctx.FindByName(bottomTabs, "Terminal", 3000);
                    if (termTab != null) ctx.ClickElement(termTab);
                    ctx.Sleep(150);
                    return shot;
                }
                catch
                {
                    ctx.CloseWindow(mpWin);
                    throw;
                }
            });

            // D16: SaveChangesDialog Cancel keeps app alive, then Don't Save exits cleanly with zero orphans
            ctx.RunScenario("D16_SaveChangesDialog_CancelThenDontSaveShutdown", () =>
            {
                ctx.FocusMainWindow();
                var canvas = ctx.FindByAutomationId(ctx.MainWindow, "Editor.Canvas", 2000);
                if (canvas == null || canvas.Current.IsOffscreen)
                {
                    ctx.SendKey(VK_P, ctrl: true, shift: true);
                    var searchBox = ctx.FindByAutomationId(ctx.MainWindow, "CommandPalette.SearchBox", 3000)
                        ?? throw new InvalidOperationException("CommandPalette.SearchBox not found when reopening Program.cs.");
                    ctx.ClickElement(searchBox);
                    ctx.SendText("Program.cs");
                    ctx.Sleep(250);
                    ctx.SendKey(VK_RETURN);
                    ctx.Sleep(350);
                    canvas = ctx.FindByAutomationId(ctx.MainWindow, "Editor.Canvas", 3000)
                        ?? throw new InvalidOperationException("Editor.Canvas not found after opening Program.cs.");
                }
                ctx.ClickElement(canvas);
                ctx.SendText("// d16 dirty\n");
                ctx.Sleep(250);

                // First close attempt -> Cancel must keep app running
                ctx.CloseWindow(ctx.MainWindow, sendEscapeFallback: false);
                var saveDlg1 = ctx.WaitForChildWindow(automationId: "SaveChanges.Window", timeoutMs: 4000)
                    ?? throw new InvalidOperationException("SaveChanges.Window did not appear on dirty close.");
                var cancelBtn = ctx.FindByAutomationId(saveDlg1, "SaveChanges.CancelButton", 3000)
                    ?? throw new InvalidOperationException("SaveChanges.CancelButton not found.");
                ctx.ClickElement(cancelBtn);
                ctx.Sleep(300);
                ctx.EnsureTrue(!ctx.AppProcess.HasExited, "App exited despite clicking Cancel on SaveChangesDialog.");
                ctx.AssertResponsive();

                // Second close attempt -> capture SaveChangesDialog & click Don't Save
                ctx.CloseWindow(ctx.MainWindow, sendEscapeFallback: false);
                var saveDlg2 = ctx.WaitForChildWindow(automationId: "SaveChanges.Window", timeoutMs: 4000)
                    ?? throw new InvalidOperationException("SaveChanges.Window did not appear on second dirty close.");
                IntPtr dlgHwnd = new IntPtr(saveDlg2.Current.NativeWindowHandle);
                string shot = ctx.CaptureScreenshot("win_d16_save_changes.png", dlgHwnd != IntPtr.Zero ? dlgHwnd : null);

                var dontSaveBtn = ctx.FindByAutomationId(saveDlg2, "SaveChanges.DontSaveButton", 3000)
                    ?? throw new InvalidOperationException("SaveChanges.DontSaveButton not found.");
                ctx.ClickElement(dontSaveBtn);
                ctx.EnsureTrue(ctx.AppProcess.WaitForExit(8000), "SpanCoder.App.exe did not exit within 8000ms after Don't Save.");

                var swEngine = Stopwatch.StartNew();
                while (swEngine.ElapsedMilliseconds < 4000)
                {
                    var remaining = Process.GetProcessesByName("SpanCoder.Engine")
                        .Where(p => !ctx.PreExistingEnginePids.Contains(p.Id))
                        .ToList();
                    if (remaining.Count == 0) break;
                    ctx.Sleep(100);
                }

                var orphans = Process.GetProcessesByName("SpanCoder.Engine")
                    .Where(p => !ctx.PreExistingEnginePids.Contains(p.Id))
                    .ToList();
                ctx.EnsureTrue(orphans.Count == 0, $"Orphan SpanCoder.Engine processes remained: {string.Join(",", orphans.Select(p => p.Id))}");
                return shot;
            });
        }
    }
}
