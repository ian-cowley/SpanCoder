using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SpanCoder.Contracts;

namespace SpanCoder.Shell
{
    public partial class PtyHost : IDisposable
    {
        public event Action<byte[], int>? DataReceived;
        public event Action? Exited;

        private Process? _process;
        private SafeFileHandle? _hInputWrite;
        private SafeFileHandle? _hOutputRead;
        private FileStream? _conPtyInputStream;
        private IntPtr _hPC = IntPtr.Zero;
        private bool _isFallback;
        private bool _isDisposed;
        private CancellationTokenSource? _cts;

        private Stream? _fallbackInput;

        public bool IsFallback => _isFallback;

        public bool Start(string shellPath, string[] args, string workingDir, int cols, int rows)
        {
            _cts = new CancellationTokenSource();

            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    if (StartWindowsConPty(shellPath, args, workingDir, cols, rows))
                    {
                        return true;
                    }
                }
                else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    if (StartUnixPty(shellPath, args, workingDir, cols, rows))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogWarning($"[PtyHost] Native PTY start failed: {ex.Message}. Falling back to standard redirection.");
            }

            return StartFallback(shellPath, args, workingDir);
        }

        public void Write(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            Write(bytes, 0, bytes.Length);
        }

        public unsafe void Write(byte[] bytes, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            if (offset < 0 || offset > bytes.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset must be within the byte buffer bounds.");
            }
            if (count < 0 || count > bytes.Length - offset)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "Count must refer to a valid slice within the byte buffer.");
            }
            if (_isDisposed || count == 0) return;

            try
            {
                if (_fallbackInput != null)
                {
                    _fallbackInput.Write(bytes, offset, count);
                    _fallbackInput.Flush();
                }
                else if (_conPtyInputStream != null)
                {
                    _conPtyInputStream.Write(bytes, offset, count);
                    _conPtyInputStream.Flush();
                }
            }
            catch (Exception ex)
            {
                SpanCoderDiagnostics.LogError($"[PtyHost] Write failed: {ex.Message}");
            }
        }

        public void Resize(int cols, int rows)
        {
            if (_isDisposed || _isFallback) return;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && _hPC != IntPtr.Zero)
            {
                COORD size = new COORD { X = (short)cols, Y = (short)rows };
                ResizePseudoConsole(_hPC, size);
            }
        }

        private bool StartFallback(string shellPath, string[] args, string workingDir)
        {
            _isFallback = true;
            _process = new Process();
            _process.StartInfo.FileName = shellPath;
            foreach (var arg in args)
            {
                _process.StartInfo.ArgumentList.Add(arg);
            }
            _process.StartInfo.WorkingDirectory = workingDir;
            _process.StartInfo.RedirectStandardInput = true;
            _process.StartInfo.RedirectStandardOutput = true;
            _process.StartInfo.RedirectStandardError = true;
            _process.StartInfo.UseShellExecute = false;
            _process.StartInfo.CreateNoWindow = true;

            try
            {
                if (!_process.Start()) return false;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                SpanCoderDiagnostics.LogWarning($"[PtyHost] Fallback shell '{shellPath}' failed ({ex.Message}); trying default shell.");
                try
                {
                    _process.StartInfo.FileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "cmd.exe" : "/bin/sh";
                    _process.StartInfo.ArgumentList.Clear();
                    if (!_process.Start()) return false;
                }
                catch (Exception ex2) when (ex2 is Win32Exception or IOException or InvalidOperationException)
                {
                    SpanCoderDiagnostics.LogError($"[PtyHost] Default fallback shell failed: {ex2.Message}");
                    return false;
                }
            }

            StartProcessStreamsAndWait(_process);
            return true;
        }

        private void StartProcessStreamsAndWait(Process process)
        {
            _fallbackInput = process.StandardInput.BaseStream;

            StartReadLoop(process.StandardOutput.BaseStream);
            StartReadLoop(process.StandardError.BaseStream);

            Task.Run(async () =>
            {
                try
                {
                    await process.WaitForExitAsync(_cts?.Token ?? CancellationToken.None);
                    Exited?.Invoke();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[PtyHost] Process wait exit ended: {ex.Message}");
                }
            });
        }

        private void StartReadLoop(Stream stream)
        {
            Task.Run(async () =>
            {
                byte[] buffer = new byte[4096];
                try
                {
                    while (!_isDisposed && _cts != null && !_cts.Token.IsCancellationRequested)
                    {
                        int read = await stream.ReadAsync(buffer, 0, buffer.Length, _cts.Token);
                        if (read <= 0) break;
                        byte[] chunk = buffer.AsSpan(0, read).ToArray();
                        DataReceived?.Invoke(chunk, read);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[PtyHost] Fallback read loop closed: {ex.Message}");
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogWarning($"[PtyHost] Fallback read loop unexpected error: {ex.Message}");
                }
            });
        }

        #region Windows ConPTY

        [StructLayout(LayoutKind.Sequential)]
        private struct COORD
        {
            public short X;
            public short Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint flags, out IntPtr phpc);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial int ClosePseudoConsole(IntPtr hpc);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial int ResizePseudoConsole(IntPtr hpc, COORD size);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, uint nSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool CreateProcessW(
            string lpApplicationName,
            char* lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = (IntPtr)0x00020016;

        private unsafe bool StartWindowsConPty(string shellPath, string[] args, string workingDir, int cols, int rows)
        {
            if (!CreatePipe(out var hInputRead, out _hInputWrite, IntPtr.Zero, 0)) return false;
            if (!CreatePipe(out _hOutputRead, out var hOutputWrite, IntPtr.Zero, 0))
            {
                hInputRead.Dispose();
                _hInputWrite.Dispose();
                _hInputWrite = null;
                return false;
            }

            COORD size = new COORD { X = (short)cols, Y = (short)rows };
            int hr = CreatePseudoConsole(size, hInputRead, hOutputWrite, 0, out _hPC);

            // Close pipe endpoints transferred to the pseudoconsole; SafeFileHandle.Dispose ensures single-close semantics
            hInputRead.Dispose();
            hOutputWrite.Dispose();

            if (hr != 0)
            {
                _hInputWrite.Dispose();
                _hInputWrite = null;
                _hOutputRead.Dispose();
                _hOutputRead = null;
                return false;
            }

            IntPtr lpSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);

            IntPtr lpAttributeList = Marshal.AllocHGlobal(lpSize);
            if (!InitializeProcThreadAttributeList(lpAttributeList, 1, 0, ref lpSize))
            {
                Marshal.FreeHGlobal(lpAttributeList);
                CleanupConPtyHandles();
                return false;
            }

            IntPtr pPC = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(pPC, _hPC);

            if (!UpdateProcThreadAttribute(lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, pPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                Marshal.FreeHGlobal(pPC);
                DeleteProcThreadAttributeList(lpAttributeList);
                Marshal.FreeHGlobal(lpAttributeList);
                CleanupConPtyHandles();
                return false;
            }

            var siEx = new STARTUPINFOEX();
            siEx.StartupInfo.cb = sizeof(STARTUPINFOEX);
            siEx.lpAttributeList = lpAttributeList;

            string cmdLine = args.Length > 0
                ? $"\"{shellPath}\" {string.Join(" ", args)}"
                : $"\"{shellPath}\"";
            char[] cmdBuf = (cmdLine + '\0').ToCharArray();

            PROCESS_INFORMATION pi;
            bool success;
            fixed (char* pCmd = cmdBuf)
            {
                success = CreateProcessW(
                    shellPath,
                    pCmd,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    EXTENDED_STARTUPINFO_PRESENT,
                    IntPtr.Zero,
                    workingDir,
                    ref siEx,
                    out pi);
            }

            Marshal.FreeHGlobal(pPC);
            DeleteProcThreadAttributeList(lpAttributeList);
            Marshal.FreeHGlobal(lpAttributeList);

            if (!success)
            {
                CleanupConPtyHandles();
                return false;
            }

            // Wrap raw Win32 process/thread handles in SafeFileHandle(ownsHandle: true) and dispose immediately
            if (pi.hProcess != IntPtr.Zero)
            {
                using var procHandle = new SafeFileHandle(pi.hProcess, ownsHandle: true);
            }
            if (pi.hThread != IntPtr.Zero)
            {
                using var threadHandle = new SafeFileHandle(pi.hThread, ownsHandle: true);
            }

            _conPtyInputStream = new FileStream(_hInputWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
            var outputHandle = _hOutputRead;

            Task.Run(() =>
            {
                byte[] buffer = new byte[4096];
                try
                {
                    if (outputHandle == null || outputHandle.IsInvalid || outputHandle.IsClosed) return;
                    using var fs = new FileStream(outputHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
                    while (!_isDisposed && _cts != null && !_cts.Token.IsCancellationRequested)
                    {
                        int read = fs.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        byte[] chunk = buffer.AsSpan(0, read).ToArray();
                        DataReceived?.Invoke(chunk, read);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[PtyHost] ConPTY read loop closed: {ex.Message}");
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogWarning($"[PtyHost] ConPTY read loop unexpected error: {ex.Message}");
                }
                finally
                {
                    Exited?.Invoke();
                }
            });

            return true;
        }

        private void CleanupConPtyHandles()
        {
            if (_hPC != IntPtr.Zero)
            {
                ClosePseudoConsole(_hPC);
                _hPC = IntPtr.Zero;
            }
            _conPtyInputStream?.Dispose();
            _conPtyInputStream = null;
            _hInputWrite?.Dispose();
            _hInputWrite = null;
            _hOutputRead?.Dispose();
            _hOutputRead = null;
        }

        #endregion

        #region Unix PTY (Out-of-Process via script; zero fork() in .NET CLR)

        internal static string FormatPosixShellCommand(string executable, string[] args)
        {
            static string QuotePosixArg(string value) =>
                "'" + (value ?? string.Empty).Replace("'", "'\\''", StringComparison.Ordinal) + "'";

            var sb = new StringBuilder();
            sb.Append(QuotePosixArg(executable));
            if (args != null)
            {
                foreach (string arg in args)
                {
                    sb.Append(' ').Append(QuotePosixArg(arg));
                }
            }
            return sb.ToString();
        }

        private bool StartUnixPty(string shellPath, string[] args, string workingDir, int cols, int rows)
        {
            string scriptPath = File.Exists("/usr/bin/script") ? "/usr/bin/script" : "script";
            var process = new Process();
            process.StartInfo.FileName = scriptPath;
            process.StartInfo.WorkingDirectory = workingDir;
            process.StartInfo.RedirectStandardInput = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.Environment["TERM"] = "xterm-256color";
            process.StartInfo.Environment["COLUMNS"] = Math.Clamp(cols, 1, 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            process.StartInfo.Environment["LINES"] = Math.Clamp(rows, 1, 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (OperatingSystem.IsLinux())
            {
                process.StartInfo.ArgumentList.Add("-q");
                process.StartInfo.ArgumentList.Add("-f");
                process.StartInfo.ArgumentList.Add("-e");
                process.StartInfo.ArgumentList.Add("-c");
                process.StartInfo.ArgumentList.Add(FormatPosixShellCommand(shellPath, args));
                process.StartInfo.ArgumentList.Add("/dev/null");
            }
            else if (OperatingSystem.IsMacOS())
            {
                process.StartInfo.ArgumentList.Add("-q");
                process.StartInfo.ArgumentList.Add("/dev/null");
                process.StartInfo.ArgumentList.Add(shellPath);
                foreach (string arg in args)
                {
                    process.StartInfo.ArgumentList.Add(arg);
                }
            }
            else
            {
                process.Dispose();
                return false;
            }

            try
            {
                if (!process.Start())
                {
                    process.Dispose();
                    return false;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                SpanCoderDiagnostics.LogWarning($"[PtyHost] Out-of-process Unix PTY ('{scriptPath}') unavailable: {ex.Message}");
                process.Dispose();
                return false;
            }

            _isFallback = false;
            _process = process;
            StartProcessStreamsAndWait(process);
            return true;
        }

        #endregion

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            _cts?.Cancel();
            _cts?.Dispose();

            try
            {
                if (_process != null)
                {
                    _fallbackInput?.Dispose();
                    _fallbackInput = null;
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                    _process.Dispose();
                    _process = null;
                }
                else
                {
                    CleanupConPtyHandles();
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or ObjectDisposedException)
            {
                SpanCoderDiagnostics.LogDebug($"[PtyHost] Dispose cleanup: {ex.Message}");
            }
        }
    }
}
