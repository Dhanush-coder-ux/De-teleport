using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;

namespace RemoteX.Transfer.Clipboard;

/// <summary>
/// Event-driven Windows clipboard watcher backed by Win32 <c>AddClipboardFormatListener</c> inside <c>RemoteX.Native.dll</c>.
/// Strictly avoids logging clipboard contents.
/// </summary>
public sealed class WindowsClipboardMonitor : IClipboardMonitor
{
    private readonly ILogger<WindowsClipboardMonitor> _logger;
    private readonly Lock _sync = new();
    private NativeClipboardInterop.NativeClipboardTextCallback? _callbackDelegate;
    private IntPtr _nativeHandle;
    private int _maxTextBytes = 256 * 1024;
    private bool _disposed;

    public WindowsClipboardMonitor(ILogger<WindowsClipboardMonitor> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string AdapterName => "Win32 AddClipboardFormatListener (CF_UNICODETEXT)";
    public bool IsSupportedOnCurrentPlatform => OperatingSystem.IsWindows();
    public bool IsMonitoring { get; private set; }

    public event EventHandler<ClipboardTextCapturedEventArgs>? LocalClipboardTextChanged;

    public Task StartMonitoringAsync(int maxTextBytes, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Native Win32 clipboard monitoring is only supported on Windows.");
        }

        int boundedMax = Math.Clamp(maxTextBytes, 1024, 8 * 1024 * 1024);

        lock (_sync)
        {
            if (IsMonitoring)
            {
                return Task.CompletedTask;
            }

            NativeClipboardInterop.EnsureLoaded();

            if (_nativeHandle == IntPtr.Zero || _maxTextBytes != boundedMax)
            {
                DestroyNativeHandleLocked();
                _maxTextBytes = boundedMax;
                _callbackDelegate = OnNativeClipboardText;

                int createStatus = NativeClipboardInterop.remotex_clipboard_create(
                    _maxTextBytes,
                    _callbackDelegate,
                    IntPtr.Zero,
                    out IntPtr handle);

                if (createStatus != 0 || handle == IntPtr.Zero)
                {
                    string err = NativeClipboardInterop.GetLastErrorMessage();
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(err)
                            ? $"Failed to create native clipboard monitor (status={createStatus})."
                            : err);
                }

                _nativeHandle = handle;
            }

            int startStatus = NativeClipboardInterop.remotex_clipboard_start(_nativeHandle);
            if (startStatus != 0)
            {
                string err = NativeClipboardInterop.GetLastErrorMessage();
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(err)
                        ? $"Failed to start native clipboard listener (status={startStatus})."
                        : err);
            }

            IsMonitoring = true;
            _logger.LogInformation("Started Win32 clipboard monitor (MaxBytes={MaxBytes}).", _maxTextBytes);
        }

        return Task.CompletedTask;
    }

    public Task StopMonitoringAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            IsMonitoring = false;
            if (_nativeHandle != IntPtr.Zero)
            {
                NativeClipboardInterop.remotex_clipboard_stop(_nativeHandle);
                _logger.LogInformation("Stopped Win32 clipboard monitor.");
            }
        }

        return Task.CompletedTask;
    }

    public Task<bool> TrySetClipboardTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed || !OperatingSystem.IsWindows())
        {
            return Task.FromResult(false);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        lock (_sync)
        {
            if (_disposed || utf8.Length > _maxTextBytes)
            {
                return Task.FromResult(false);
            }

            if (_nativeHandle == IntPtr.Zero)
            {
                NativeClipboardInterop.EnsureLoaded();
                _callbackDelegate ??= OnNativeClipboardText;
                int createStatus = NativeClipboardInterop.remotex_clipboard_create(
                    _maxTextBytes,
                    _callbackDelegate,
                    IntPtr.Zero,
                    out IntPtr handle);
                if (createStatus != 0 || handle == IntPtr.Zero)
                {
                    return Task.FromResult(false);
                }
                _nativeHandle = handle;
            }

            int status = NativeClipboardInterop.remotex_clipboard_set_text(
                _nativeHandle,
                utf8,
                utf8.Length,
                out _);
            return Task.FromResult(status == 0);
        }
    }

    public uint GetSequenceNumber()
    {
        if (!OperatingSystem.IsWindows() || _disposed)
        {
            return 0;
        }

        try
        {
            NativeClipboardInterop.EnsureLoaded();
            return NativeClipboardInterop.remotex_clipboard_get_sequence_number();
        }
        catch
        {
            return 0;
        }
    }

    private void OnNativeClipboardText(IntPtr utf8Data, int utf8ByteLength, uint sequenceNumber, IntPtr userData)
    {
        if (_disposed || !IsMonitoring || utf8Data == IntPtr.Zero || utf8ByteLength <= 0 || utf8ByteLength > _maxTextBytes)
        {
            return;
        }

        byte[] bytes = new byte[utf8ByteLength];
        Marshal.Copy(utf8Data, bytes, 0, utf8ByteLength);

        string shaHex = Convert.ToHexString(SHA256.HashData(bytes));
        string text = Encoding.UTF8.GetString(bytes);

        LocalClipboardTextChanged?.Invoke(
            this,
            new ClipboardTextCapturedEventArgs(text, shaHex, sequenceNumber, DateTimeOffset.UtcNow));
    }

    private void DestroyNativeHandleLocked()
    {
        if (_nativeHandle != IntPtr.Zero)
        {
            NativeClipboardInterop.remotex_clipboard_stop(_nativeHandle);
            NativeClipboardInterop.remotex_clipboard_destroy(_nativeHandle);
            _nativeHandle = IntPtr.Zero;
        }
        _callbackDelegate = null;
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            IsMonitoring = false;
            DestroyNativeHandleLocked();
        }

        return ValueTask.CompletedTask;
    }
}
