using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace SpanCoder.LiveUiRunner
{
    public sealed record TestScenarioResult(
        string Id,
        bool Passed,
        long ElapsedMs,
        int PingMs,
        string? ScreenshotPath,
        string? Error);

    public sealed class LiveUiContext
    {
        // Win32 Virtual Keys
        private const ushort VK_BACK = 0x08;
        private const ushort VK_TAB = 0x09;
        private const ushort VK_RETURN = 0x0D;
        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_MENU = 0x12;
        private const ushort VK_ESCAPE = 0x1B;
        private const ushort VK_A = 0x41;

        private const uint INPUT_MOUSE = 0;
        private const uint INPUT_KEYBOARD = 1;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        private const uint WM_NULL = 0x0000;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint PW_RENDERFULLCONTENT = 0x00000002;
        private const int SW_RESTORE = 9;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public INPUTUNION U;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            UIntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out UIntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        internal static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

        private readonly List<TestScenarioResult> _results = new();

        public Process AppProcess { get; }
        public AutomationElement MainWindow { get; private set; }
        public IntPtr MainHwnd { get; }
        public string OutputDir { get; }
        public string WorkspaceDir { get; }
        public IReadOnlyList<TestScenarioResult> Results => _results;

        internal string AppPath { get; }
        internal HashSet<int> PreExistingEnginePids { get; }

        public LiveUiContext(
            Process appProcess,
            AutomationElement mainWindow,
            IntPtr mainHwnd,
            string outputDir,
            string workspaceDir,
            string appPath,
            HashSet<int> preExistingEnginePids)
        {
            AppProcess = appProcess;
            MainWindow = mainWindow;
            MainHwnd = mainHwnd;
            OutputDir = outputDir;
            WorkspaceDir = workspaceDir;
            AppPath = appPath;
            PreExistingEnginePids = preExistingEnginePids;
        }

        public void RunScenario(string id, Func<string?> body)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (AppProcess.HasExited)
                {
                    throw new InvalidOperationException($"SpanCoder.App.exe exited unexpectedly (exit code {AppProcess.ExitCode}) before '{id}'.");
                }

                string? shot = body();
                sw.Stop();
                int ping = AppProcess.HasExited ? 0 : AssertResponsive();
                _results.Add(new TestScenarioResult(id, true, sw.ElapsedMilliseconds, ping, shot, null));
                Console.WriteLine($"[PASS] {id} ({sw.ElapsedMilliseconds}ms, ping={ping}ms)");
            }
            catch (Exception ex)
            {
                sw.Stop();
                _results.Add(new TestScenarioResult(id, false, sw.ElapsedMilliseconds, -1, null, ex.Message));
                Console.Error.WriteLine($"[FAIL] {id}: {ex.Message}");
                RecoverAfterFailure();
            }
        }

        private void RecoverAfterFailure()
        {
            if (AppProcess.HasExited) return;
            try
            {
                SendKey(VK_ESCAPE);
                Sleep(100);
                SendKey(VK_ESCAPE);
                Sleep(100);

                var pidCond = new PropertyCondition(AutomationElement.ProcessIdProperty, AppProcess.Id);
                var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, pidCond);
                foreach (AutomationElement w in windows)
                {
                    try
                    {
                        if (w.Current.NativeWindowHandle != MainHwnd.ToInt64())
                        {
                            CloseWindow(w, sendEscapeFallback: true);
                        }
                    }
                    catch
                    {
                    }
                }
                FocusMainWindow();
            }
            catch
            {
            }
        }

        public AutomationElement? FindByAutomationId(AutomationElement root, string automationId, int timeoutMs = 4000)
        {
            var sw = Stopwatch.StartNew();
            var cond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var el = root.FindFirst(TreeScope.Descendants, cond);
                    if (el != null) return el;
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(50);
            }
            return null;
        }

        public AutomationElement? FindByName(AutomationElement root, string name, int timeoutMs = 4000, ControlType? controlType = null)
        {
            var sw = Stopwatch.StartNew();
            Condition cond = controlType != null
                ? new AndCondition(
                    new PropertyCondition(AutomationElement.NameProperty, name),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, controlType))
                : new PropertyCondition(AutomationElement.NameProperty, name);

            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var el = root.FindFirst(TreeScope.Descendants, cond);
                    if (el != null) return el;
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(50);
            }
            return null;
        }

        public AutomationElement? FindByNameContains(AutomationElement root, string substring, int timeoutMs = 4000, ControlType? controlType = null)
        {
            var sw = Stopwatch.StartNew();
            Condition cond = controlType != null
                ? new PropertyCondition(AutomationElement.ControlTypeProperty, controlType)
                : Condition.TrueCondition;

            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var all = root.FindAll(TreeScope.Descendants, cond);
                    foreach (AutomationElement el in all)
                    {
                        try
                        {
                            string n = el.Current.Name ?? "";
                            if (n.Contains(substring, StringComparison.OrdinalIgnoreCase))
                            {
                                return el;
                            }
                        }
                        catch (ElementNotAvailableException)
                        {
                        }
                    }
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(50);
            }
            return null;
        }

        public AutomationElement? FindInProcessByAutomationId(string automationId, int timeoutMs = 4000)
        {
            var sw = Stopwatch.StartNew();
            var pidCond = new PropertyCondition(AutomationElement.ProcessIdProperty, AppProcess.Id);
            var idCond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var roots = AutomationElement.RootElement.FindAll(TreeScope.Children, pidCond);
                    foreach (AutomationElement r in roots)
                    {
                        try
                        {
                            if (string.Equals(r.Current.AutomationId, automationId, StringComparison.Ordinal))
                            {
                                return r;
                            }
                            var match = r.FindFirst(TreeScope.Descendants, idCond);
                            if (match != null) return match;
                        }
                        catch (ElementNotAvailableException)
                        {
                        }
                    }
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(50);
            }
            return null;
        }

        public AutomationElement? FindInProcessByName(string name, int timeoutMs = 4000, ControlType? controlType = null)
        {
            var sw = Stopwatch.StartNew();
            var pidCond = new PropertyCondition(AutomationElement.ProcessIdProperty, AppProcess.Id);
            Condition nameCond = controlType != null
                ? new AndCondition(
                    new PropertyCondition(AutomationElement.NameProperty, name),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, controlType))
                : new PropertyCondition(AutomationElement.NameProperty, name);

            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var roots = AutomationElement.RootElement.FindAll(TreeScope.Children, pidCond);
                    foreach (AutomationElement r in roots)
                    {
                        try
                        {
                            var match = r.FindFirst(TreeScope.Descendants, nameCond);
                            if (match != null) return match;
                        }
                        catch (ElementNotAvailableException)
                        {
                        }
                    }
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(50);
            }
            return null;
        }

        public AutomationElement? WaitForChildWindow(string? automationId = null, string? titleContains = null, int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            var pidCond = new PropertyCondition(AutomationElement.ProcessIdProperty, AppProcess.Id);
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var roots = AutomationElement.RootElement.FindAll(TreeScope.Children, pidCond);
                    foreach (AutomationElement w in roots)
                    {
                        try
                        {
                            if (automationId != null)
                            {
                                if (string.Equals(w.Current.AutomationId, automationId, StringComparison.Ordinal))
                                {
                                    return w;
                                }
                                var child = w.FindFirst(
                                    TreeScope.Descendants,
                                    new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
                                if (child != null) return child;
                            }
                            else if (titleContains != null)
                            {
                                string title = w.Current.Name ?? "";
                                if (w.Current.NativeWindowHandle != MainHwnd.ToInt64() &&
                                    title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
                                {
                                    return w;
                                }
                            }
                            else
                            {
                                if (w.Current.NativeWindowHandle != MainHwnd.ToInt64() &&
                                    w.Current.BoundingRectangle.Width >= 80 &&
                                    w.Current.BoundingRectangle.Height >= 80)
                                {
                                    return w;
                                }
                            }
                        }
                        catch (ElementNotAvailableException)
                        {
                        }
                    }
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(75);
            }
            return null;
        }

        public List<AutomationElement> FindAllByControlType(AutomationElement root, ControlType controlType)
        {
            var list = new List<AutomationElement>();
            try
            {
                var found = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, controlType));
                foreach (AutomationElement el in found)
                {
                    list.Add(el);
                }
            }
            catch (ElementNotAvailableException)
            {
            }
            return list;
        }

        public string ReadElementText(AutomationElement el)
        {
            try
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
                {
                    return vp.Current.Value ?? "";
                }

                string name = el.Current.Name ?? "";
                if (!string.IsNullOrEmpty(name))
                {
                    return name;
                }

                if (el.TryGetCurrentPattern(TextPattern.Pattern, out object? tpObj) && tpObj is TextPattern tp)
                {
                    return tp.DocumentRange.GetText(512) ?? "";
                }

                var childText = el.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                if (childText != null)
                {
                    return childText.Current.Name ?? "";
                }
            }
            catch (ElementNotAvailableException)
            {
            }
            return "";
        }

        public System.Windows.Rect GetBounds(AutomationElement el)
        {
            try
            {
                return el.Current.BoundingRectangle;
            }
            catch (ElementNotAvailableException)
            {
                return System.Windows.Rect.Empty;
            }
        }

        public void FocusMainWindow()
        {
            if (MainHwnd != IntPtr.Zero)
            {
                ShowWindow(MainHwnd, SW_RESTORE);
                SetForegroundWindow(MainHwnd);
                Thread.Sleep(50);
                try
                {
                    MainWindow = AutomationElement.FromHandle(MainHwnd);
                }
                catch
                {
                }
            }
        }

        public void ClickElement(AutomationElement el, bool doubleClick = false)
        {
            var rect = GetBounds(el);
            bool offscreen = false;
            try
            {
                offscreen = el.Current.IsOffscreen;
            }
            catch (ElementNotAvailableException)
            {
            }

            if (!rect.IsEmpty && rect.Width > 0 && rect.Height > 0 && !offscreen)
            {
                int cx = (int)(rect.Left + rect.Width / 2.0);
                int cy = (int)(rect.Top + rect.Height / 2.0);
                ClickPoint(cx, cy, doubleClick);
                return;
            }

            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
            {
                inv.Invoke();
                return;
            }

            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
            {
                sel.Select();
                return;
            }

            throw new InvalidOperationException($"Element '{el.Current.AutomationId}/{el.Current.Name}' is offscreen and has no Invoke/SelectionItem pattern.");
        }

        public void RightClickElement(AutomationElement el)
        {
            var rect = GetBounds(el);
            EnsureTrue(!rect.IsEmpty && rect.Width > 0 && rect.Height > 0, $"Cannot right-click element '{el.Current.AutomationId}/{el.Current.Name}' with empty bounds.");
            int cx = (int)(rect.Left + rect.Width / 2.0);
            int cy = (int)(rect.Top + rect.Height / 2.0);
            SetCursorPos(cx, cy);
            Thread.Sleep(25);
            SendMouseButton(MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP);
        }

        public void ClickPoint(int x, int y, bool doubleClick = false)
        {
            SetCursorPos(x, y);
            Thread.Sleep(25);
            SendMouseButton(MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP);
            if (doubleClick)
            {
                Thread.Sleep(45);
                SendMouseButton(MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP);
            }
        }

        public void DragPoints(int x1, int y1, int x2, int y2, int steps = 12)
        {
            FocusMainWindow();
            int size = Marshal.SizeOf<INPUT>();

            SetCursorPos(x1, y1);
            Thread.Sleep(30);

            var down = new INPUT[1];
            down[0].type = INPUT_MOUSE;
            down[0].U.mi.dwFlags = MOUSEEVENTF_LEFTDOWN;
            SendInput(1, down, size);
            Thread.Sleep(25);

            int totalSteps = Math.Max(1, steps);
            for (int i = 1; i <= totalSteps; i++)
            {
                int ix = x1 + (x2 - x1) * i / totalSteps;
                int iy = y1 + (y2 - y1) * i / totalSteps;
                SetCursorPos(ix, iy);
                Thread.Sleep(15);
            }

            var up = new INPUT[1];
            up[0].type = INPUT_MOUSE;
            up[0].U.mi.dwFlags = MOUSEEVENTF_LEFTUP;
            SendInput(1, up, size);
            Thread.Sleep(25);
        }

        public void SendText(string text)
        {
            int size = Marshal.SizeOf<INPUT>();
            foreach (char ch in text)
            {
                if (ch == '\n')
                {
                    SendKey(VK_RETURN);
                    continue;
                }
                if (ch == '\t')
                {
                    SendKey(VK_TAB);
                    continue;
                }

                var inputs = new INPUT[2];
                inputs[0].type = INPUT_KEYBOARD;
                inputs[0].U.ki.wScan = ch;
                inputs[0].U.ki.dwFlags = KEYEVENTF_UNICODE;
                inputs[1].type = INPUT_KEYBOARD;
                inputs[1].U.ki.wScan = ch;
                inputs[1].U.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
                SendInput((uint)inputs.Length, inputs, size);
                Thread.Sleep(4);
            }
        }

        public void ClearAndSendText(string text)
        {
            SendKey(VK_A, ctrl: true);
            Sleep(30);
            SendKey(VK_BACK);
            Sleep(30);
            if (!string.IsNullOrEmpty(text))
            {
                SendText(text);
            }
        }

        public void SendKey(ushort vk, bool ctrl = false, bool shift = false, bool alt = false)
        {
            var downKeys = new List<ushort>();
            if (ctrl) downKeys.Add(VK_CONTROL);
            if (shift) downKeys.Add(VK_SHIFT);
            if (alt) downKeys.Add(VK_MENU);
            downKeys.Add(vk);

            int size = Marshal.SizeOf<INPUT>();
            var inputs = new INPUT[downKeys.Count * 2];

            for (int i = 0; i < downKeys.Count; i++)
            {
                inputs[i].type = INPUT_KEYBOARD;
                inputs[i].U.ki.wVk = downKeys[i];
            }

            for (int i = 0; i < downKeys.Count; i++)
            {
                int idx = downKeys.Count + i;
                inputs[idx].type = INPUT_KEYBOARD;
                inputs[idx].U.ki.wVk = downKeys[downKeys.Count - 1 - i];
                inputs[idx].U.ki.dwFlags = KEYEVENTF_KEYUP;
            }

            SendInput((uint)inputs.Length, inputs, size);
            Thread.Sleep(30);
        }

        public void Sleep(int ms)
        {
            Thread.Sleep(ms);
        }

        public void OpenMenuAndClick(string topMenuName, string? itemName = null)
        {
            FocusMainWindow();
            var mainMenu = FindByAutomationId(MainWindow, "Shell.MainMenu", 4000)
                ?? throw new InvalidOperationException("Shell.MainMenu not found.");
            var topItem = FindByName(mainMenu, topMenuName, 4000)
                ?? throw new InvalidOperationException($"Top menu '{topMenuName}' not found.");
            ClickElement(topItem);
            Sleep(250);

            if (itemName != null)
            {
                var sub = FindInProcessByName(itemName, 2500)
                    ?? FindInProcessByNameContains(itemName, 2000)
                    ?? throw new InvalidOperationException($"Menu item '{itemName}' not found under '{topMenuName}'.");
                ClickElement(sub);
                Sleep(150);
            }
        }

        private AutomationElement? FindInProcessByNameContains(string substring, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            var pidCond = new PropertyCondition(AutomationElement.ProcessIdProperty, AppProcess.Id);
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    var roots = AutomationElement.RootElement.FindAll(TreeScope.Children, pidCond);
                    foreach (AutomationElement r in roots)
                    {
                        var found = FindByNameContains(r, substring, 150);
                        if (found != null) return found;
                    }
                }
                catch (ElementNotAvailableException)
                {
                }
                Thread.Sleep(50);
            }
            return null;
        }

        public void CloseWindow(AutomationElement win, bool sendEscapeFallback = true)
        {
            try
            {
                if (win.TryGetCurrentPattern(WindowPattern.Pattern, out object? patternObj) &&
                    patternObj is WindowPattern wp)
                {
                    wp.Close();
                    return;
                }
            }
            catch (ElementNotAvailableException)
            {
                return;
            }

            if (sendEscapeFallback)
            {
                try
                {
                    IntPtr hwnd = new IntPtr(win.Current.NativeWindowHandle);
                    if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
                }
                catch (ElementNotAvailableException)
                {
                }
                SendKey(VK_ESCAPE);
            }
        }

        public void ResizeMainWindow(int width, int height)
        {
            FocusMainWindow();
            if (MainWindow.TryGetCurrentPattern(TransformPattern.Pattern, out object? tpObj) &&
                tpObj is TransformPattern tp &&
                tp.Current.CanResize)
            {
                tp.Resize(width, height);
                Sleep(200);
                var rect = GetBounds(MainWindow);
                if (Math.Abs(rect.Width - width) <= 30 && Math.Abs(rect.Height - height) <= 30)
                {
                    return;
                }
            }

            if (MainHwnd != IntPtr.Zero)
            {
                SetWindowPos(MainHwnd, IntPtr.Zero, 0, 0, width, height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                Sleep(250);
            }
        }

        public int AssertResponsive(IntPtr? hwnd = null, int maxMs = 1500)
        {
            if (hwnd == null && AppProcess.HasExited)
            {
                throw new InvalidOperationException($"SpanCoder.App.exe exited unexpectedly (exit code {AppProcess.ExitCode}).");
            }

            IntPtr target = hwnd ?? MainHwnd;
            var sw = Stopwatch.StartNew();
            IntPtr res = SendMessageTimeout(target, WM_NULL, UIntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, (uint)maxMs, out _);
            sw.Stop();
            if (res == IntPtr.Zero)
            {
                throw new InvalidOperationException($"Window 0x{target:X} did not respond to WM_NULL within {maxMs}ms.");
            }
            return (int)sw.ElapsedMilliseconds;
        }

        public string CaptureScreenshot(string fileName, IntPtr? hwnd = null)
        {
            IntPtr target = hwnd ?? MainHwnd;
            string fullPath = Path.IsPathRooted(fileName) ? fileName : Path.Combine(OutputDir, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

            using var bmp = CaptureBitmap(target);
            if (!HasColorVariance(bmp))
            {
                throw new InvalidOperationException($"Captured screenshot '{fullPath}' is blank (zero color variance).");
            }
            bmp.Save(fullPath, ImageFormat.Png);
            return fullPath;
        }

        public double MeasureWindowBrightness(IntPtr? hwnd = null)
        {
            IntPtr target = hwnd ?? MainHwnd;
            using var bmp = CaptureBitmap(target);
            int stepX = Math.Max(1, bmp.Width / 32);
            int stepY = Math.Max(1, bmp.Height / 32);
            double totalLuma = 0;
            int count = 0;

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    Color c = bmp.GetPixel(x, y);
                    totalLuma += (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
                    count++;
                }
            }

            return count > 0 ? totalLuma / count : 0.0;
        }

        public void EnsureTrue(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static void SendMouseButton(uint downFlag, uint upFlag)
        {
            int size = Marshal.SizeOf<INPUT>();
            var inputs = new INPUT[2];
            inputs[0].type = INPUT_MOUSE;
            inputs[0].U.mi.dwFlags = downFlag;
            inputs[1].type = INPUT_MOUSE;
            inputs[1].U.mi.dwFlags = upFlag;
            SendInput((uint)inputs.Length, inputs, size);
        }

        private static Bitmap CaptureBitmap(IntPtr hwnd)
        {
            if (!GetWindowRect(hwnd, out RECT rc))
            {
                throw new InvalidOperationException("GetWindowRect failed.");
            }

            int width = Math.Max(1, rc.Right - rc.Left);
            int height = Math.Max(1, rc.Bottom - rc.Top);
            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            bool captured;
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                try
                {
                    captured = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }

                if (!captured || !HasColorVariance(bmp))
                {
                    g.CopyFromScreen(rc.Left, rc.Top, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
                }
            }
            return bmp;
        }

        private static bool HasColorVariance(Bitmap bmp)
        {
            int stepX = Math.Max(1, bmp.Width / 24);
            int stepY = Math.Max(1, bmp.Height / 24);
            int? firstRgb = null;

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    int argb = bmp.GetPixel(x, y).ToArgb();
                    if (firstRgb == null)
                    {
                        firstRgb = argb;
                    }
                    else if (argb != firstRgb.Value)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
