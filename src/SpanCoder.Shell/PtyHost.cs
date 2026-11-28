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
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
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
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            Write(bytes, 0, bytes.Length);
        }

        public unsafe void Write(byte[] bytes, int offset, int count)
        {
            if (_isDisposed || count <= 0) return;

            try
            {
                if (_isFallback)
                {
                    _fallbackInput?.Write(bytes, offset, count);
                    _fallbackInput?.Flush();
                }
                else if (_conPtyInputStream != null)
                {
                    _conPtyInputStream.Write(bytes, offset, count);
                    _conPtyInputStream.Flush();
                }
                else if (_unixFd != -1)
                {
                    fixed (byte* pBytes = &bytes[offset])
                    {
                        write(_unixFd, pBytes, count);
                    }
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

            _fallbackInput = _process.StandardInput.BaseStream;

            StartReadLoop(_process.StandardOutput.BaseStream);
            StartReadLoop(_process.StandardError.BaseStream);

            Task.Run(async () =>
            {
                try
                {
                    await _process.WaitForExitAsync(_cts?.Token ?? CancellationToken.None);
                    Exited?.Invoke();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[PtyHost] Fallback wait exit ended: {ex.Message}");
                }
            });

            return true;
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

        #region Unix PTY

        [LibraryImport("libutil", SetLastError = true)]
        private static partial int forkpty(out int amaster, IntPtr name, IntPtr termp, IntPtr winp);

        [LibraryImport("libc", SetLastError = true)]
        private static unsafe partial int execvp(IntPtr file, IntPtr* argv);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int chdir(IntPtr path);

        [LibraryImport("libc")]
        private static partial void _exit(int status);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int kill(int pid, int sig);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int waitpid(int pid, out int status, int options);

        [LibraryImport("libc", SetLastError = true)]
        private static unsafe partial int write(int fd, byte* buf, int count);

        [LibraryImport("libc", SetLastError = true)]
        private static unsafe partial int read(int fd, byte* buf, int count);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int close(int fd);

        private int _unixFd = -1;
        private int _unixChildPid = -1;

        private unsafe bool StartUnixPty(string shellPath, string[] args, string workingDir, int cols, int rows)
        {
            // Pre-marshal all UTF-8 buffers BEFORE forkpty() so the forked child never touches the managed heap or malloc
            IntPtr nativeWorkDir = Marshal.StringToCoTaskMemUTF8(workingDir);
            IntPtr nativeShell = Marshal.StringToCoTaskMemUTF8(shellPath);
            int argvLen = args.Length + 2;
            IntPtr* nativeArgv = (IntPtr*)NativeMemory.Alloc((nuint)argvLen, (nuint)IntPtr.Size);
            nativeArgv[0] = nativeShell;
            for (int i = 0; i < args.Length; i++)
            {
                nativeArgv[i + 1] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }
            nativeArgv[args.Length + 1] = IntPtr.Zero;

            int masterFd;
            int pid;

            try
            {
                pid = forkpty(out masterFd, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                SpanCoderDiagnostics.LogWarning($"[PtyHost] Unix forkpty unavailable: {ex.Message}");
                FreeNativePtyBuffers(nativeWorkDir, nativeArgv, args.Length + 1);
                return false;
            }

            if (pid == 0)
            {
                // Async-signal-safe syscalls only in forked child
                chdir(nativeWorkDir);
                execvp(nativeShell, nativeArgv);
                _exit(127);
            }

            FreeNativePtyBuffers(nativeWorkDir, nativeArgv, args.Length + 1);

            if (pid < 0) return false;

            _unixChildPid = pid;
            _unixFd = masterFd;

            Task.Run(() =>
            {
                byte[] buffer = new byte[4096];
                try
                {
                    while (!_isDisposed && _unixFd != -1)
                    {
                        int bytesRead;
                        fixed (byte* pBuf = buffer)
                        {
                            bytesRead = read(_unixFd, pBuf, buffer.Length);
                        }
                        if (bytesRead <= 0) break;
                        byte[] chunk = buffer.AsSpan(0, bytesRead).ToArray();
                        DataReceived?.Invoke(chunk, bytesRead);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    SpanCoderDiagnostics.LogDebug($"[PtyHost] Unix PTY read loop closed: {ex.Message}");
                }
                catch (Exception ex)
                {
                    SpanCoderDiagnostics.LogWarning($"[PtyHost] Unix PTY read loop unexpected error: {ex.Message}");
                }
                finally
                {
                    Exited?.Invoke();
                }
            });

            return true;
        }

        private static unsafe void FreeNativePtyBuffers(IntPtr workDir, IntPtr* argv, int count)
        {
            if (workDir != IntPtr.Zero) Marshal.FreeCoTaskMem(workDir);
            for (int i = 0; i < count; i++)
            {
                if (argv[i] != IntPtr.Zero) Marshal.FreeCoTaskMem(argv[i]);
            }
            NativeMemory.Free(argv);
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
                if (_isFallback)
                {
                    _fallbackInput?.Dispose();
                    if (_process != null && !_process.HasExited)
                    {
                        _process.Kill();
                    }
                    _process?.Dispose();
                }
                else
                {
                    CleanupConPtyHandles();

                    if (_unixChildPid > 0)
                    {
                        kill(_unixChildPid, 9);
                        waitpid(_unixChildPid, out _, 1);
                        _unixChildPid = -1;
                    }

                    if (_unixFd != -1)
                    {
                        close(_unixFd);
                        _unixFd = -1;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or ObjectDisposedException)
            {
                SpanCoderDiagnostics.LogDebug($"[PtyHost] Dispose cleanup: {ex.Message}");
            }
        }
    }
}
