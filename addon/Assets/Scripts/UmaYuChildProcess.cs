using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Minimal Win32 child-process launcher for the encoder and muxer.
///
/// <para>Unity's managed <c>System.Diagnostics.Process</c> cannot start a child process in this
/// IL2CPP player (every <c>Process.Start</c> variant fails inside <c>CreateProcess</c> with no
/// Win32 error), so this helper calls <c>CreateProcessW</c> directly and exposes the same three
/// things the recorder needs: a writable stdin pipe, a drained stderr tail and a joinable exit
/// code.</para>
/// </summary>
public sealed class UmaYuChildProcess : IDisposable
{
    private const int HandleFlagInherit = 0x00000001;
    private const uint CreateNoWindow = 0x08000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const int StartfUseStdHandles = 0x00000100;
    private const int ProcThreadAttributeHandleList = 0x00020002;
    private const uint Infinite = 0xFFFFFFFF;
    private const int StdinPipeBytes = 1 << 20;
    private const int DrainBufferBytes = 1 << 14;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const int StdOutputHandle = -11;
    private static readonly IntPtr InvalidHandle = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string Reserved;
        public string Desktop;
        public string Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short ReservedSize;
        public IntPtr ReservedPointer;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string name, uint access, uint share,
        ref SecurityAttributes attributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int index);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr readPipe, out IntPtr writePipe,
        ref SecurityAttributes attributes, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
        IntPtr environment, string currentDirectory, ref StartupInfoEx startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributeList,
        int attributeCount, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributeList, uint flags,
        IntPtr attribute, IntPtr value, IntPtr size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly object _stderrGate = new object();
    private readonly Queue<string> _stderrTail = new Queue<string>();
    private readonly int _stderrTailLines;
    private readonly IntPtr _processHandle;
    private IntPtr _stdinHandle;
    private IntPtr _stderrHandle;
    private Stream _standardInput;
    private Thread _stderrThread;
    private volatile bool _exited;
    private int _exitCode = -1;
    private bool _disposed;

    private UmaYuChildProcess(IntPtr processHandle, IntPtr stdinHandle, IntPtr stderrHandle,
        int stderrTailLines)
    {
        _processHandle = processHandle;
        _stdinHandle = stdinHandle;
        _stderrHandle = stderrHandle;
        _stderrTailLines = stderrTailLines;

        if (stdinHandle != IntPtr.Zero)
        {
            // The handle is closed explicitly in CloseInput, so EOF is delivered at a known point
            // instead of whenever a finalizer runs.
            _standardInput = new FileStream(new SafeFileHandle(stdinHandle, false), FileAccess.Write,
                StdinPipeBytes / 8, false);
        }
        if (stderrHandle != IntPtr.Zero)
        {
            _stderrThread = new Thread(DrainStderr) { IsBackground = true, Name = "UmaYuStderr" };
            _stderrThread.Start();
        }
    }

    /// <summary>Writable end of the child's stdin, or null when it was not piped.</summary>
    public Stream StandardInput => _standardInput;

    /// <summary>True once the child has exited (as observed by <see cref="WaitForExit"/>).</summary>
    public bool HasExited => _exited || HasProcessExited();

    /// <summary>Exit code of the child; -1 until it is known.</summary>
    public int ExitCode
    {
        get
        {
            if (!_exited && HasProcessExited()) WaitForExit(0);
            return _exitCode;
        }
    }

    /// <summary>The last stderr lines the child produced, joined for one log line.</summary>
    public string StderrTail
    {
        get
        {
            lock (_stderrGate)
            {
                return _stderrTail.Count == 0 ? string.Empty : string.Join(" | ", _stderrTail.ToArray());
            }
        }
    }

    /// <summary>
    /// Starts <paramref name="executable"/> with <paramref name="arguments"/>, stdin piped in and
    /// stderr drained on a background thread. Throws <see cref="InvalidOperationException"/> with
    /// the Win32 error when the child cannot be created.
    /// </summary>
    public static UmaYuChildProcess Start(string executable, string arguments, int stderrTailLines)
    {
        SecurityAttributes inheritable = new SecurityAttributes
        {
            Length = Marshal.SizeOf(typeof(SecurityAttributes)),
            InheritHandle = 1
        };

        IntPtr stdinRead = IntPtr.Zero;
        IntPtr stdinWrite = IntPtr.Zero;
        IntPtr stderrRead = IntPtr.Zero;
        IntPtr stderrWrite = IntPtr.Zero;
        IntPtr stdoutTarget = IntPtr.Zero;
        ProcessInformation information = new ProcessInformation();

        try
        {
            if (!CreatePipe(out stdinRead, out stdinWrite, ref inheritable, StdinPipeBytes))
            {
                throw Win32("CreatePipe(stdin)");
            }
            if (!SetHandleInformation(stdinWrite, HandleFlagInherit, 0))
            {
                throw Win32("SetHandleInformation(stdin)");
            }
            if (!CreatePipe(out stderrRead, out stderrWrite, ref inheritable, 0))
            {
                throw Win32("CreatePipe(stderr)");
            }
            if (!SetHandleInformation(stderrRead, HandleFlagInherit, 0))
            {
                throw Win32("SetHandleInformation(stderr)");
            }

            // A piped child needs all three std handles: an invalid stdout makes writers such as
            // FFmpeg's null muxer stall instead of exiting. The child's stdout goes to the NUL
            // device, everything the recorder needs arrives on stderr.
            stdoutTarget = CreateFile("NUL", GenericWrite, FileShareReadWrite, ref inheritable,
                OpenExisting, 0, IntPtr.Zero);
            if (stdoutTarget == InvalidHandle) stdoutTarget = GetStdHandle(StdOutputHandle);

            StartupInfoEx startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = Marshal.SizeOf(typeof(StartupInfoEx)),
                    StdInput = stdinRead,
                    StdOutput = stdoutTarget,
                    StdError = stderrWrite,
                    Flags = StartfUseStdHandles
                }
            };

            // Restrict inheritance to exactly the three transported handles: without the explicit
            // list the child can inherit the parent's own stdin write end, and then never sees EOF
            // when that pipe is closed at the end of a recording.
            IntPtr attributeList = IntPtr.Zero;
            IntPtr handleList = IntPtr.Zero;
            try
            {
                IntPtr listSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref listSize);
                attributeList = Marshal.AllocHGlobal(listSize);
                if (InitializeProcThreadAttributeList(attributeList, 1, 0, ref listSize))
                {
                    IntPtr[] handles = { stdinRead, stdoutTarget, stderrWrite };
                    handleList = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
                    Marshal.Copy(handles, 0, handleList, handles.Length);
                    if (UpdateProcThreadAttribute(attributeList, 0,
                        (IntPtr)ProcThreadAttributeHandleList, handleList,
                        (IntPtr)(handles.Length * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                    {
                        startup.AttributeList = attributeList;
                    }
                }

                string commandLine = Quote(executable) + (string.IsNullOrEmpty(arguments)
                    ? string.Empty
                    : " " + arguments);
                StringBuilder buffer = new StringBuilder(commandLine, commandLine.Length + 1);

                uint flags = CreateNoWindow | (startup.AttributeList != IntPtr.Zero
                    ? ExtendedStartupInfoPresent
                    : 0);
                bool started = CreateProcess(executable, buffer, IntPtr.Zero, IntPtr.Zero, true,
                    flags, IntPtr.Zero, null, ref startup, out information);
                if (!started)
                {
                    throw Win32("CreateProcess");
                }
            }
            finally
            {
                if (attributeList != IntPtr.Zero)
                {
                    DeleteProcThreadAttributeList(attributeList);
                    Marshal.FreeHGlobal(attributeList);
                }
                if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            }
        }
        catch
        {
            CloseIfOpen(ref stdinRead);
            CloseIfOpen(ref stdinWrite);
            CloseIfOpen(ref stderrRead);
            CloseIfOpen(ref stderrWrite);
            CloseIfOpen(ref stdoutTarget);
            throw;
        }

        CloseHandle(information.Thread);
        CloseIfOpen(ref stdoutTarget);
        // The child owns its ends; keeping them open in the parent would stop EOF propagation.
        CloseIfOpen(ref stdinRead);
        CloseIfOpen(ref stderrWrite);

        return new UmaYuChildProcess(information.Process, stdinWrite, stderrRead, stderrTailLines);
    }

    /// <summary>Closes the child's stdin so it flushes and terminates.</summary>
    public void CloseInput()
    {
        Stream input = _standardInput;
        _standardInput = null;
        if (input != null)
        {
            try
            {
                input.Flush();
            }
            catch (Exception)
            {
                // A child that already died breaks the pipe; nothing useful to do about it.
            }
            input.Dispose();
        }

        IntPtr handle = _stdinHandle;
        _stdinHandle = IntPtr.Zero;
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    /// <summary>Waits for the child to exit; returns false on timeout.</summary>
    public bool WaitForExit(int timeoutMs)
    {
        if (_processHandle == IntPtr.Zero) return true;
        uint wait = timeoutMs < 0 ? Infinite : (uint)timeoutMs;
        if (WaitForSingleObject(_processHandle, wait) != 0) return false;

        _exited = true;
        uint code;
        if (GetExitCodeProcess(_processHandle, out code)) _exitCode = unchecked((int)code);
        return true;
    }

    /// <summary>Terminates the child if it is still running.</summary>
    public void Kill()
    {
        if (_processHandle == IntPtr.Zero) return;
        if (!HasExited) TerminateProcess(_processHandle, 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CloseInput();
        if (_stderrThread != null)
        {
            _stderrThread.Join(2000);
            _stderrThread = null;
        }
        CloseIfOpen(ref _stderrHandle);
        if (_processHandle != IntPtr.Zero) CloseHandle(_processHandle);
    }

    private void DrainStderr()
    {
        IntPtr handle = _stderrHandle;
        if (handle == IntPtr.Zero) return;
        try
        {
            using (FileStream stream = new FileStream(new SafeFileHandle(handle, false),
                       FileAccess.Read, DrainBufferBytes, false))
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, false,
                       DrainBufferBytes))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lock (_stderrGate)
                    {
                        _stderrTail.Enqueue(line);
                        while (_stderrTail.Count > _stderrTailLines) _stderrTail.Dequeue();
                    }
                }
            }
        }
        catch (Exception)
        {
            // The pipe closes when the child exits; a read failure there carries no information.
        }
    }

    private bool HasProcessExited()
    {
        return _processHandle != IntPtr.Zero && WaitForSingleObject(_processHandle, 0) == 0;
    }

    private static Exception Win32(string call)
    {
        int error = Marshal.GetLastWin32Error();
        return new InvalidOperationException(call + " failed with Win32 error " + error);
    }

    private static void CloseIfOpen(ref IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        CloseHandle(handle);
        handle = IntPtr.Zero;
    }

    /// <summary>Quotes one path for a Windows command line.</summary>
    private static string Quote(string value)
    {
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }
}
