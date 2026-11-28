using System.Runtime.InteropServices;
using DeskBox.Platform;
using Microsoft.Win32.SafeHandles;

namespace DeskBox.Services.Terminal;

/// <summary>
/// One pseudo-console session: a Linux (WSL) or Linux-like child process attached to ConPTY,
/// with two byte pumps between the child and the managed host.
///
/// ConPTY is the documented Windows mechanism for hosting a character-mode program
/// (<c>CreatePseudoConsole</c> + <c>PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE</c> + <c>CreateProcess</c>
/// with <c>EXTENDED_STARTUPINFO_PRESENT</c>). The host owns rendering; the child only sees a
/// regular console, which is exactly how Windows Terminal runs <c>wsl.exe</c>.
/// </summary>
internal sealed class ConPtySession : IAsyncDisposable
{
    private const int OutputBufferSize = 8192;
    private const uint WaitObject0 = 0;

    private readonly object _disposeGate = new();
    private readonly CancellationTokenSource _lifetime = new();

    private nint _pseudoConsole;
    private nint _attributeList;
    private nint _processHandle;
    private nint _threadHandle;
    private FileStream? _inputStream;
    private FileStream? _outputStream;
    private Task? _outputPump;
    private short _columns;
    private short _rows;
    private bool _disposed;

    private ConPtySession(short columns, short rows)
    {
        _columns = columns;
        _rows = rows;
    }

    /// <summary>Raised on a background thread for every chunk the child writes.</summary>
    public event Action<byte[]>? OutputReceived;

    /// <summary>Raised once when the child process exits.</summary>
    public event Action<int>? Exited;

    public short Columns => _columns;

    public short Rows => _rows;

    public bool IsRunning => !_disposed && _processHandle != 0;

    /// <summary>
    /// Starts <paramref name="commandLine"/> attached to a fresh pseudo console. Throws when the
    /// ConPTY API is unavailable (Windows builds before 1809) so callers can fall back.
    /// </summary>
    public static ConPtySession Start(
        string commandLine,
        short columns,
        short rows,
        string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            throw new PlatformNotSupportedException("ConPTY requires Windows 10 1809 or later.");
        }

        short safeColumns = (short)Math.Clamp((int)columns, 20, 500);
        short safeRows = (short)Math.Clamp((int)rows, 5, 300);
        var session = new ConPtySession(safeColumns, safeRows);
        session.StartCore(commandLine, workingDirectory);
        return session;
    }

    private unsafe void StartCore(string commandLine, string? workingDirectory)
    {
        nint inputRead = 0;
        nint inputWrite = 0;
        nint outputRead = 0;
        nint outputWrite = 0;
        try
        {
            if (!ConPtyNativeMethods.CreatePipe(out inputRead, out inputWrite, 0, 0))
            {
                throw new InvalidOperationException($"CreatePipe failed: {Marshal.GetLastWin32Error()}");
            }

            if (!ConPtyNativeMethods.CreatePipe(out outputRead, out outputWrite, 0, 0))
            {
                throw new InvalidOperationException($"CreatePipe failed: {Marshal.GetLastWin32Error()}");
            }

            int hr = ConPtyNativeMethods.CreatePseudoConsole(
                new ConPtyNativeMethods.Coord(_columns, _rows),
                inputRead,
                outputWrite,
                0,
                out _pseudoConsole);
            if (hr < 0 || _pseudoConsole == 0)
            {
                throw new InvalidOperationException($"CreatePseudoConsole failed: 0x{hr:X8}");
            }

            // The console owns its ends now; keeping the client handles open would leak them
            // for the lifetime of the session.
            ConPtyNativeMethods.CloseHandle(inputRead);
            inputRead = 0;
            ConPtyNativeMethods.CloseHandle(outputWrite);
            outputWrite = 0;

            StartChildProcess(commandLine, workingDirectory);

            _inputStream = new FileStream(
                new SafeFileHandle(inputWrite, ownsHandle: true),
                FileAccess.Write,
                bufferSize: 4096,
                isAsync: false);
            inputWrite = 0;

            _outputStream = new FileStream(
                new SafeFileHandle(outputRead, ownsHandle: true),
                FileAccess.Read,
                bufferSize: OutputBufferSize,
                isAsync: false);
            outputRead = 0;

            _outputPump = Task.Run(PumpOutput);
        }
        catch
        {
            if (inputRead != 0) ConPtyNativeMethods.CloseHandle(inputRead);
            if (inputWrite != 0) ConPtyNativeMethods.CloseHandle(inputWrite);
            if (outputRead != 0) ConPtyNativeMethods.CloseHandle(outputRead);
            if (outputWrite != 0) ConPtyNativeMethods.CloseHandle(outputWrite);
            DisposeCore();
            throw;
        }
    }

    private unsafe void StartChildProcess(string commandLine, string? workingDirectory)
    {
        nint attributeListSize = 0;
        _ = ConPtyNativeMethods.InitializeProcThreadAttributeList(0, 1, 0, ref attributeListSize);
        if (attributeListSize == 0)
        {
            throw new InvalidOperationException(
                $"InitializeProcThreadAttributeList sizing failed: {Marshal.GetLastWin32Error()}");
        }

        _attributeList = Marshal.AllocHGlobal(attributeListSize);
        if (!ConPtyNativeMethods.InitializeProcThreadAttributeList(_attributeList, 1, 0, ref attributeListSize))
        {
            throw new InvalidOperationException(
                $"InitializeProcThreadAttributeList failed: {Marshal.GetLastWin32Error()}");
        }

        nint pseudoConsoleValue = _pseudoConsole;
        if (!ConPtyNativeMethods.UpdateProcThreadAttribute(
                _attributeList,
                0,
                ConPtyNativeMethods.ProcThreadAttributePseudoConsole,
                (nint)(&pseudoConsoleValue),
                (nint)IntPtr.Size,
                0,
                0))
        {
            throw new InvalidOperationException(
                $"UpdateProcThreadAttribute failed: {Marshal.GetLastWin32Error()}");
        }

        var startupInfo = new ConPtyNativeMethods.StartupInfoEx
        {
            StartupInfo = new ConPtyNativeMethods.StartupInfo
            {
                cb = sizeof(ConPtyNativeMethods.StartupInfoEx),
                dwFlags = ConPtyNativeMethods.StartfUseStdHandles,
                hStdInput = 0,
                hStdOutput = 0,
                hStdError = 0
            },
            lpAttributeList = _attributeList
        };

        nint commandLineBuffer = Marshal.StringToHGlobalUni(commandLine);
        nint workingDirectoryBuffer = string.IsNullOrWhiteSpace(workingDirectory)
            ? 0
            : Marshal.StringToHGlobalUni(workingDirectory);
        try
        {
            if (!ConPtyNativeMethods.CreateProcess(
                    null,
                    (char*)commandLineBuffer,
                    null,
                    null,
                    false,
                    ConPtyNativeMethods.ExtendedStartupInfoPresent,
                    null,
                    (char*)workingDirectoryBuffer,
                    ref startupInfo,
                    out ConPtyNativeMethods.ProcessInformation processInformation))
            {
                throw new InvalidOperationException(
                    $"CreateProcess('{commandLine}') failed: {Marshal.GetLastWin32Error()}");
            }

            _processHandle = processInformation.hProcess;
            _threadHandle = processInformation.hThread;
        }
        finally
        {
            Marshal.FreeHGlobal(commandLineBuffer);
            if (workingDirectoryBuffer != 0)
            {
                Marshal.FreeHGlobal(workingDirectoryBuffer);
            }
        }
    }

    private void PumpOutput()
    {
        FileStream? output = _outputStream;
        if (output is null)
        {
            return;
        }

        var buffer = new byte[OutputBufferSize];
        try
        {
            // Anonymous pipe handles are synchronous, so the pump is a blocking read on a
            // dedicated pool thread. Closing the console on dispose ends the read with an
            // ObjectDisposedException/IOException that terminates the loop.
            while (!_lifetime.IsCancellationRequested)
            {
                int read = output.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                OutputReceived?.Invoke(chunk);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
        catch (Exception ex)
        {
            App.Log($"[Terminal] Output pump stopped: {ex.Message}");
        }
        finally
        {
            Exited?.Invoke(ReadExitCode());
        }
    }

    private int ReadExitCode()
    {
        if (_processHandle == 0)
        {
            return -1;
        }

        try
        {
            if (ConPtyNativeMethods.WaitForSingleObject(_processHandle, 0) != WaitObject0)
            {
                return -1;
            }

            return ConPtyNativeMethods.GetExitCodeProcess(_processHandle, out uint exitCode)
                ? unchecked((int)exitCode)
                : -1;
        }
        catch
        {
            return -1;
        }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        FileStream? input = _inputStream;
        if (_disposed || input is null || data.IsEmpty)
        {
            return;
        }

        byte[] payload = data.ToArray();
        try
        {
            await Task.Run(
                () =>
                {
                    input.Write(payload, 0, payload.Length);
                    input.Flush();
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException)
        {
            App.Log($"[Terminal] Input write dropped: {ex.Message}");
        }
    }

    public void Resize(short columns, short rows)
    {
        short safeColumns = (short)Math.Clamp((int)columns, 20, 500);
        short safeRows = (short)Math.Clamp((int)rows, 5, 300);
        if (_disposed ||
            _pseudoConsole == 0 ||
            (safeColumns == _columns && safeRows == _rows))
        {
            return;
        }

        _columns = safeColumns;
        _rows = safeRows;
        int hr = ConPtyNativeMethods.ResizePseudoConsole(
            _pseudoConsole,
            new ConPtyNativeMethods.Coord(safeColumns, safeRows));
        if (hr < 0)
        {
            App.Log($"[Terminal] ResizePseudoConsole failed: 0x{hr:X8}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _lifetime.Cancel();
        }
        catch
        {
        }

        if (_outputPump is { } pump)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        DisposeCore();
    }

    private void DisposeCore()
    {
        lock (_disposeGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            _inputStream?.Dispose();
            _inputStream = null;
            _outputStream?.Dispose();
            _outputStream = null;

            // Closing the pseudo console terminates the attached child process.
            if (_pseudoConsole != 0)
            {
                ConPtyNativeMethods.ClosePseudoConsole(_pseudoConsole);
                _pseudoConsole = 0;
            }

            if (_attributeList != 0)
            {
                ConPtyNativeMethods.DeleteProcThreadAttributeList(_attributeList);
                Marshal.FreeHGlobal(_attributeList);
                _attributeList = 0;
            }

            if (_threadHandle != 0)
            {
                ConPtyNativeMethods.CloseHandle(_threadHandle);
                _threadHandle = 0;
            }

            if (_processHandle != 0)
            {
                ConPtyNativeMethods.CloseHandle(_processHandle);
                _processHandle = 0;
            }
        }
    }
}
