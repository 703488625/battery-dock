using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BatteryDock.Services;

/// <summary>
/// Minimal shared-access HID transport. Vendor control collections are often
/// opened with FILE_SHARE_READ/WRITE by vendor software, which some general HID
/// libraries do not do. Feature reports go through hid.dll; interrupt
/// input/output reports use native overlapped ReadFile/WriteFile so a timeout
/// can cancel the operation and then WAIT for the cancellation to finish.
/// A timed-out overlapped read that is left pending can otherwise complete
/// after the handle is reused or disposed, failing the next read or crashing
/// the process.
/// </summary>
internal sealed class HidNativeDevice : IDisposable
{
    private readonly string _path;
    private SafeFileHandle? _featureHandle;
    private SafeFileHandle? _readHandle;
    private SafeFileHandle? _writeHandle;

    public HidNativeDevice(string path) => _path = path;

    public bool OpenFeature()
    {
        if (_featureHandle is { IsInvalid: false }) return true;
        try
        {
            // Some vendor collections deny read access while allowing writes
            // (HidD_GetFeature works on a write-only handle too). Try the
            // permissive mode first, then the conventional read/write one.
            _featureHandle = CreateFile(
                _path,
                GenericWrite,
                FileShare.Read | FileShare.Write,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            if (!_featureHandle.IsInvalid) return true;

            _featureHandle.Dispose();
            _featureHandle = CreateFile(
                _path,
                GenericRead | GenericWrite,
                FileShare.Read | FileShare.Write,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            if (!_featureHandle.IsInvalid) return true;

            // Some vendor collections reject read/write access but still allow
            // a zero-access handle to be used with HidD_GetFeature.
            _featureHandle.Dispose();
            _featureHandle = CreateFile(
                _path,
                0,
                FileShare.Read | FileShare.Write,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);
            if (!_featureHandle.IsInvalid) return true;

            Logger.Info($"打开 HID Feature 失败：{_path}，Win32 错误 {Marshal.GetLastWin32Error()}");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Info($"打开 HID Feature 异常：{ex.Message}");
            return false;
        }
    }

    public bool SetFeature(byte[] buffer)
    {
        return OpenFeature() && HidD_SetFeature(_featureHandle!, buffer, buffer.Length);
    }

    public bool GetFeature(byte[] buffer)
    {
        return OpenFeature() && HidD_GetFeature(_featureHandle!, buffer, buffer.Length);
    }

    /// <summary>
    /// Reads the most recent input report without waiting for new data. Some
    /// receivers (e.g. Rapoo) answer commands only through this path rather
    /// than queuing an interrupt report.
    /// </summary>
    public bool GetInputReport(byte[] buffer)
    {
        return OpenReadHandle() &&
               HidD_GetInputReport(_readHandle!, buffer, buffer.Length);
    }

    private bool OpenReadHandle()
    {
        if (_readHandle is { IsInvalid: false }) return true;

        _readHandle = OpenOverlapped(GenericRead);
        if (_readHandle is { IsInvalid: false }) return true;

        // Some devices require a read/write handle even for input.
        _readHandle?.Dispose();
        _readHandle = OpenOverlapped(GenericRead | GenericWrite);
        if (_readHandle is { IsInvalid: false }) return true;

        Logger.Info($"打开 HID 读取句柄失败：{_path}");
        return false;
    }

    private bool OpenWriteHandle()
    {
        if (_writeHandle is { IsInvalid: false }) return true;

        _writeHandle = OpenOverlapped(GenericRead | GenericWrite);
        if (_writeHandle is { IsInvalid: false }) return true;

        _writeHandle?.Dispose();
        _writeHandle = OpenOverlapped(GenericWrite);
        if (_writeHandle is { IsInvalid: false }) return true;

        Logger.Info($"打开 HID 写入句柄失败：{_path}");
        return false;
    }

    private SafeFileHandle? OpenOverlapped(uint access)
    {
        try
        {
            return CreateFile(
                _path,
                access,
                FileShare.Read | FileShare.Write,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOverlapped,
                IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Logger.Info($"打开 HID 句柄异常：{ex.Message}");
            return null;
        }
    }

    public Task<bool> WriteAsync(byte[] data, CancellationToken cancellationToken)
    {
        if (!OpenWriteHandle()) return Task.FromResult(false);
        return Task.Run(
            () => WriteOverlapped(data, TimeSpan.FromSeconds(1), cancellationToken),
            CancellationToken.None);
    }

    public Task<byte[]?> ReadAsync(
        int length, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!OpenReadHandle()) return Task.FromResult<byte[]?>(null);
        return Task.Run(
            () => ReadOverlapped(length, timeout, cancellationToken),
            CancellationToken.None);
    }

    private byte[]? ReadOverlapped(
        int length, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var bufferGc = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        using var completeEvent = new ManualResetEvent(false);
        var overlapped = new NativeOverlapped
        {
            hEvent = completeEvent.SafeWaitHandle.DangerousGetHandle()
        };
        var overlappedGc = GCHandle.Alloc(overlapped, GCHandleType.Pinned);
        try
        {
            var handle = _readHandle!;
            var pOverlapped = overlappedGc.AddrOfPinnedObject();
            var pBuffer = bufferGc.AddrOfPinnedObject();

            int read;
            if (ReadFile(handle, pBuffer, length, out read, pOverlapped))
            {
                // Completed synchronously; `read` is already populated.
            }
            else
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorIoPending)
                {
                    Logger.Info($"HID 读取失败：Win32 错误 {error}");
                    return null;
                }

                var waitResult = WaitHandle.WaitAny(
                    new[] { completeEvent, cancellationToken.WaitHandle }, timeout);
                if (waitResult != 0)
                {
                    // Timeout or cancellation: cancel the pending read and wait
                    // for the cancellation to actually finish so the handle is
                    // not left with a pending overlapped operation.
                    CancelIoEx(handle, pOverlapped);
                    GetOverlappedResult(handle, pOverlapped, out _, true);
                    cancellationToken.ThrowIfCancellationRequested();
                    return null;
                }

                if (!GetOverlappedResult(handle, pOverlapped, out read, false))
                {
                    return null;
                }
            }

            if (read <= 0) return null;
            return read == length ? buffer : buffer[..read];
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Info($"HID 读取异常：{ex.Message}");
            return null;
        }
        finally
        {
            overlappedGc.Free();
            bufferGc.Free();
        }
    }

    private bool WriteOverlapped(
        byte[] data, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var bufferGc = GCHandle.Alloc(data, GCHandleType.Pinned);
        using var completeEvent = new ManualResetEvent(false);
        var overlapped = new NativeOverlapped
        {
            hEvent = completeEvent.SafeWaitHandle.DangerousGetHandle()
        };
        var overlappedGc = GCHandle.Alloc(overlapped, GCHandleType.Pinned);
        try
        {
            var handle = _writeHandle!;
            var pOverlapped = overlappedGc.AddrOfPinnedObject();
            var pBuffer = bufferGc.AddrOfPinnedObject();

            int written;
            if (WriteFile(handle, pBuffer, data.Length, out written, pOverlapped))
            {
                // Completed synchronously.
            }
            else
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorIoPending)
                {
                    Logger.Info($"HID 写入失败：Win32 错误 {error}");
                    return false;
                }

                var waitResult = WaitHandle.WaitAny(
                    new[] { completeEvent, cancellationToken.WaitHandle }, timeout);
                if (waitResult != 0)
                {
                    CancelIoEx(handle, pOverlapped);
                    GetOverlappedResult(handle, pOverlapped, out _, true);
                    cancellationToken.ThrowIfCancellationRequested();
                    Logger.Info("HID 写入超时。");
                    return false;
                }

                if (!GetOverlappedResult(handle, pOverlapped, out written, false))
                {
                    return false;
                }
            }

            return written == data.Length;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Info($"HID 写入异常：{ex.Message}");
            return false;
        }
        finally
        {
            overlappedGc.Free();
            bufferGc.Free();
        }
    }

    public void Dispose()
    {
        try
        {
            _readHandle?.Dispose();
        }
        catch
        {
            // Ignore.
        }
        _readHandle = null;

        try
        {
            _writeHandle?.Dispose();
        }
        catch
        {
            // Ignore.
        }
        _writeHandle = null;

        try
        {
            _featureHandle?.Dispose();
        }
        catch
        {
            // Ignore.
        }
        _featureHandle = null;
    }

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int ErrorIoPending = 997;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr hEvent;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle handle,
        IntPtr buffer,
        int numberOfBytesToRead,
        out int numberOfBytesRead,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle handle,
        IntPtr buffer,
        int numberOfBytesToWrite,
        out int numberOfBytesWritten,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(
        SafeFileHandle handle,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(
        SafeFileHandle handle,
        IntPtr overlapped,
        out int numberOfBytesTransferred,
        bool wait);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_SetFeature(
        SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetFeature(
        SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetInputReport(
        SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);
}
