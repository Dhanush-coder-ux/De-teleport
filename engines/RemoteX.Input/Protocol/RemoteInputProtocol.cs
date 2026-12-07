using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using RemoteX.Contracts.Engines;

namespace RemoteX.Input.Protocol;

public enum RemoteInputMessageType : byte
{
    MouseMove = 1,
    MouseButton = 2,
    MouseScroll = 3,
    Key = 4,
    PermissionRequest = 10,
    PermissionGrant = 11,
    PermissionDeny = 12,
    PermissionRevoke = 13,
    ReleaseAllInputs = 14,
    MonitorSync = 15,
    SelectMonitor = 16,
    RequestKeyFrame = 17,
    RequestMonitorSync = 18,
    SelectStreamQuality = 19,
    ViewerTelemetry = 20
}

public sealed record RemoteInputEnvelope(
    RemoteInputMessageType Type,
    Guid SessionId,
    ulong SequenceNumber,
    long TimestampTicks,
    RemoteMouseMoveEvent? MouseMove = null,
    RemoteMouseButtonEvent? MouseButton = null,
    RemoteScrollEvent? MouseScroll = null,
    RemoteKeyEvent? Key = null,
    string? TextPayload = null,
    IReadOnlyList<MonitorDescriptor>? Monitors = null,
    string? ActiveMonitorId = null);

public enum InputRejectionReason
{
    None = 0,
    Malformed = 1,
    WrongSession = 2,
    StaleOrDuplicateSequence = 3,
    RateLimited = 4,
    Unauthorized = 5
}

/// <summary>
/// Compact, strict binary wire protocol for remote keyboard/mouse and permission messages over WebRTC DataChannels.
/// Never carries arbitrary command strings or unvalidated buffers.
/// </summary>
public static class RemoteInputProtocol
{
    public const byte ProtocolVersion = 1;
    public const int HeaderSize = 38;
    public const int MaxControlMessageBytes = 256;
    public const int MaxMonitorSyncBytes = 4096;
    private const int MaxMonitorIdUtf8Bytes = 96;
    private const int MaxReasonUtf8Bytes = 128;
    private const int MaxMonitorsInSync = 16;

    // Magic: "RXIN"
    private static readonly byte[] MagicBytes = [0x52, 0x58, 0x49, 0x4E];

    public static bool IsInputPacket(ReadOnlySpan<byte> payload)
        => payload.Length >= HeaderSize &&
           payload[0] == MagicBytes[0] &&
           payload[1] == MagicBytes[1] &&
           payload[2] == MagicBytes[2] &&
           payload[3] == MagicBytes[3];

    public static byte[] EncodeMouseMove(Guid sessionId, ulong sequence, RemoteMouseMoveEvent move, long timestampTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(move);
        byte[] monBytes = EncodeBoundedUtf8(move.MonitorId, MaxMonitorIdUtf8Bytes);
        byte[] buf = new byte[HeaderSize + 18 + monBytes.Length];
        WriteHeader(buf, RemoteInputMessageType.MouseMove, sessionId, sequence, timestampTicks);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize, 8), Math.Clamp(move.NormalizedX, 0.0, 1.0));
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize + 8, 8), Math.Clamp(move.NormalizedY, 0.0, 1.0));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(HeaderSize + 16, 2), (ushort)monBytes.Length);
        monBytes.CopyTo(buf.AsSpan(HeaderSize + 18));
        return buf;
    }

    public static byte[] EncodeMouseButton(Guid sessionId, ulong sequence, RemoteMouseButtonEvent button, long timestampTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(button);
        byte[] monBytes = EncodeBoundedUtf8(button.MonitorId, MaxMonitorIdUtf8Bytes);
        byte[] buf = new byte[HeaderSize + 20 + monBytes.Length];
        WriteHeader(buf, RemoteInputMessageType.MouseButton, sessionId, sequence, timestampTicks);
        buf[HeaderSize] = (byte)button.Button;
        buf[HeaderSize + 1] = button.IsPressed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize + 2, 8), Math.Clamp(button.NormalizedX, 0.0, 1.0));
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize + 10, 8), Math.Clamp(button.NormalizedY, 0.0, 1.0));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(HeaderSize + 18, 2), (ushort)monBytes.Length);
        monBytes.CopyTo(buf.AsSpan(HeaderSize + 20));
        return buf;
    }

    public static byte[] EncodeScroll(Guid sessionId, ulong sequence, RemoteScrollEvent scroll, long timestampTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(scroll);
        byte[] monBytes = EncodeBoundedUtf8(scroll.MonitorId, MaxMonitorIdUtf8Bytes);
        byte[] buf = new byte[HeaderSize + 34 + monBytes.Length];
        WriteHeader(buf, RemoteInputMessageType.MouseScroll, sessionId, sequence, timestampTicks);
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize, 8), Math.Clamp(scroll.DeltaX, -120_000, 120_000));
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize + 8, 8), Math.Clamp(scroll.DeltaY, -120_000, 120_000));
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize + 16, 8), Math.Clamp(scroll.NormalizedX, 0.0, 1.0));
        BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(HeaderSize + 24, 8), Math.Clamp(scroll.NormalizedY, 0.0, 1.0));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(HeaderSize + 32, 2), (ushort)monBytes.Length);
        monBytes.CopyTo(buf.AsSpan(HeaderSize + 34));
        return buf;
    }

    public static byte[] EncodeKey(Guid sessionId, ulong sequence, RemoteKeyEvent key, long timestampTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(key);
        byte[] buf = new byte[HeaderSize + 9];
        WriteHeader(buf, RemoteInputMessageType.Key, sessionId, sequence, timestampTicks);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(HeaderSize, 4), key.VirtualKeyCode);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(HeaderSize + 4, 4), key.ScanCode);
        byte flags = 0;
        if (key.IsPressed) flags |= 1 << 0;
        if (key.Shift) flags |= 1 << 1;
        if (key.Control) flags |= 1 << 2;
        if (key.Alt) flags |= 1 << 3;
        if (key.Meta) flags |= 1 << 4;
        if (key.IsExtended) flags |= 1 << 5;
        buf[HeaderSize + 8] = flags;
        return buf;
    }

    public static byte[] EncodeControlSignal(
        RemoteInputMessageType type,
        Guid sessionId,
        ulong sequence,
        string? text = null,
        long timestampTicks = 0)
    {
        if (type is not (RemoteInputMessageType.PermissionRequest or
            RemoteInputMessageType.PermissionGrant or
            RemoteInputMessageType.PermissionDeny or
            RemoteInputMessageType.PermissionRevoke or
            RemoteInputMessageType.ReleaseAllInputs or
            RemoteInputMessageType.SelectMonitor or
            RemoteInputMessageType.RequestKeyFrame or
            RemoteInputMessageType.RequestMonitorSync or
            RemoteInputMessageType.SelectStreamQuality or
            RemoteInputMessageType.ViewerTelemetry))
        {
            throw new ArgumentOutOfRangeException(nameof(type), "Unsupported control signal message type.");
        }

        byte[] textBytes = EncodeBoundedUtf8(text, MaxReasonUtf8Bytes);
        byte[] buf = new byte[HeaderSize + 2 + textBytes.Length];
        WriteHeader(buf, type, sessionId, sequence, timestampTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(HeaderSize, 2), (ushort)textBytes.Length);
        textBytes.CopyTo(buf.AsSpan(HeaderSize + 2));
        return buf;
    }

    public static byte[] EncodeMonitorSync(
        Guid sessionId,
        ulong sequence,
        IReadOnlyList<MonitorDescriptor> monitors,
        string? activeMonitorId,
        long timestampTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        using var ms = new MemoryStream();
        ms.Write(new byte[HeaderSize]);

        byte[] activeBytes = EncodeBoundedUtf8(activeMonitorId, MaxMonitorIdUtf8Bytes);
        Span<byte> u16 = stackalloc byte[2];
        Span<byte> i32 = stackalloc byte[4];
        Span<byte> f64 = stackalloc byte[8];

        BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)activeBytes.Length);
        ms.Write(u16);
        ms.Write(activeBytes);

        int count = Math.Min(monitors.Count, MaxMonitorsInSync);
        ms.WriteByte((byte)count);

        for (int i = 0; i < count; i++)
        {
            MonitorDescriptor m = monitors[i];
            byte[] idBytes = EncodeBoundedUtf8(m.MonitorId, MaxMonitorIdUtf8Bytes);
            byte[] nameBytes = EncodeBoundedUtf8(m.FriendlyName, MaxMonitorIdUtf8Bytes);

            BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)idBytes.Length);
            ms.Write(u16);
            ms.Write(idBytes);

            BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)nameBytes.Length);
            ms.Write(u16);
            ms.Write(nameBytes);

            BinaryPrimitives.WriteInt32LittleEndian(i32, m.Width);
            ms.Write(i32);
            BinaryPrimitives.WriteInt32LittleEndian(i32, m.Height);
            ms.Write(i32);
            BinaryPrimitives.WriteInt32LittleEndian(i32, m.Left);
            ms.Write(i32);
            BinaryPrimitives.WriteInt32LittleEndian(i32, m.Top);
            ms.Write(i32);
            ms.WriteByte(m.IsPrimary ? (byte)1 : (byte)0);
            BinaryPrimitives.WriteDoubleLittleEndian(f64, m.ScaleFactor);
            ms.Write(f64);
        }

        byte[] bytes = ms.ToArray();
        if (bytes.Length > MaxMonitorSyncBytes)
        {
            throw new InvalidOperationException("Monitor sync payload exceeds protocol limit.");
        }

        WriteHeader(bytes, RemoteInputMessageType.MonitorSync, sessionId, sequence, timestampTicks);
        return bytes;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> data,
        out RemoteInputEnvelope? envelope,
        out InputRejectionReason rejectionReason)
    {
        envelope = null;
        rejectionReason = InputRejectionReason.Malformed;

        if (!IsInputPacket(data) || data.Length > MaxMonitorSyncBytes)
        {
            return false;
        }

        if (data[4] != ProtocolVersion)
        {
            return false;
        }

        var type = (RemoteInputMessageType)data[5];
        int maxAllowed = type == RemoteInputMessageType.MonitorSync ? MaxMonitorSyncBytes : MaxControlMessageBytes;
        if (data.Length > maxAllowed)
        {
            return false;
        }

        var sessionId = new Guid(data.Slice(6, 16));
        if (sessionId == Guid.Empty)
        {
            rejectionReason = InputRejectionReason.WrongSession;
            return false;
        }

        ulong sequence = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(22, 8));
        long timestampTicks = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(30, 8));
        ReadOnlySpan<byte> body = data.Slice(HeaderSize);

        switch (type)
        {
            case RemoteInputMessageType.MouseMove:
                if (body.Length < 18) return false;
                double mx = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(0, 8));
                double my = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(8, 8));
                if (!IsValidNormalizedCoord(mx) || !IsValidNormalizedCoord(my)) return false;
                if (!TryReadLengthPrefixedString(body.Slice(16), MaxMonitorIdUtf8Bytes, out string moveMonitor, out int moveConsumed) ||
                    moveConsumed + 16 != body.Length)
                {
                    return false;
                }

                envelope = new RemoteInputEnvelope(
                    type, sessionId, sequence, timestampTicks,
                    MouseMove: new RemoteMouseMoveEvent(Math.Clamp(mx, 0.0, 1.0), Math.Clamp(my, 0.0, 1.0), moveMonitor));
                break;

            case RemoteInputMessageType.MouseButton:
                if (body.Length < 20) return false;
                byte btnRaw = body[0];
                if (!Enum.IsDefined(typeof(RemoteMouseButton), (int)btnRaw)) return false;
                bool btnPressed = body[1] != 0;
                double bx = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(2, 8));
                double by = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(10, 8));
                if (!IsValidNormalizedCoord(bx) || !IsValidNormalizedCoord(by)) return false;
                if (!TryReadLengthPrefixedString(body.Slice(18), MaxMonitorIdUtf8Bytes, out string btnMonitor, out int btnConsumed) ||
                    btnConsumed + 18 != body.Length)
                {
                    return false;
                }

                envelope = new RemoteInputEnvelope(
                    type, sessionId, sequence, timestampTicks,
                    MouseButton: new RemoteMouseButtonEvent(
                        (RemoteMouseButton)btnRaw, btnPressed, Math.Clamp(bx, 0.0, 1.0), Math.Clamp(by, 0.0, 1.0), btnMonitor));
                break;

            case RemoteInputMessageType.MouseScroll:
                if (body.Length < 34) return false;
                double dx = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(0, 8));
                double dy = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(8, 8));
                double sx = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(16, 8));
                double sy = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(24, 8));
                if (!double.IsFinite(dx) || !double.IsFinite(dy) ||
                    Math.Abs(dx) > 120_000 || Math.Abs(dy) > 120_000 ||
                    !IsValidNormalizedCoord(sx) || !IsValidNormalizedCoord(sy))
                {
                    return false;
                }
                if (!TryReadLengthPrefixedString(body.Slice(32), MaxMonitorIdUtf8Bytes, out string scrollMonitor, out int scrollConsumed) ||
                    scrollConsumed + 32 != body.Length)
                {
                    return false;
                }

                envelope = new RemoteInputEnvelope(
                    type, sessionId, sequence, timestampTicks,
                    MouseScroll: new RemoteScrollEvent(dx, dy, Math.Clamp(sx, 0.0, 1.0), Math.Clamp(sy, 0.0, 1.0), scrollMonitor));
                break;

            case RemoteInputMessageType.Key:
                if (body.Length != 9) return false;
                int vk = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(0, 4));
                if (vk is <= 0 or > 0xFE) return false;
                uint scan = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(4, 4));
                byte kf = body[8];
                envelope = new RemoteInputEnvelope(
                    type, sessionId, sequence, timestampTicks,
                    Key: new RemoteKeyEvent(
                        vk,
                        IsPressed: (kf & (1 << 0)) != 0,
                        Shift: (kf & (1 << 1)) != 0,
                        Control: (kf & (1 << 2)) != 0,
                        Alt: (kf & (1 << 3)) != 0,
                        Meta: (kf & (1 << 4)) != 0,
                        ScanCode: scan,
                        IsExtended: (kf & (1 << 5)) != 0));
                break;

            case RemoteInputMessageType.PermissionRequest:
            case RemoteInputMessageType.PermissionGrant:
            case RemoteInputMessageType.PermissionDeny:
            case RemoteInputMessageType.PermissionRevoke:
            case RemoteInputMessageType.ReleaseAllInputs:
            case RemoteInputMessageType.SelectMonitor:
            case RemoteInputMessageType.RequestKeyFrame:
            case RemoteInputMessageType.RequestMonitorSync:
            case RemoteInputMessageType.SelectStreamQuality:
            case RemoteInputMessageType.ViewerTelemetry:
                if (!TryReadLengthPrefixedString(body, MaxReasonUtf8Bytes, out string reasonOrMon, out int txtConsumed) ||
                    txtConsumed != body.Length)
                {
                    return false;
                }

                envelope = new RemoteInputEnvelope(type, sessionId, sequence, timestampTicks, TextPayload: reasonOrMon);
                break;

            case RemoteInputMessageType.MonitorSync:
                if (!TryDecodeMonitorSyncBody(body, out string activeMonId, out IReadOnlyList<MonitorDescriptor>? monitors))
                {
                    return false;
                }

                envelope = new RemoteInputEnvelope(type, sessionId, sequence, timestampTicks, Monitors: monitors, ActiveMonitorId: activeMonId);
                break;

            default:
                return false;
        }

        rejectionReason = InputRejectionReason.None;
        return true;
    }

    private static bool TryDecodeMonitorSyncBody(
        ReadOnlySpan<byte> body,
        out string activeMonitorId,
        out IReadOnlyList<MonitorDescriptor>? monitors)
    {
        activeMonitorId = string.Empty;
        monitors = null;

        if (!TryReadLengthPrefixedString(body, MaxMonitorIdUtf8Bytes, out activeMonitorId, out int offset))
        {
            return false;
        }

        if (offset >= body.Length)
        {
            return false;
        }

        int count = body[offset++];
        if (count > MaxMonitorsInSync)
        {
            return false;
        }

        var list = new List<MonitorDescriptor>(count);
        for (int i = 0; i < count; i++)
        {
            if (!TryReadLengthPrefixedString(body.Slice(offset), MaxMonitorIdUtf8Bytes, out string monId, out int c1)) return false;
            offset += c1;
            if (!TryReadLengthPrefixedString(body.Slice(offset), MaxMonitorIdUtf8Bytes, out string friendly, out int c2)) return false;
            offset += c2;

            if (offset + 25 > body.Length) return false;
            int width = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(offset, 4)); offset += 4;
            int height = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(offset, 4)); offset += 4;
            int left = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(offset, 4)); offset += 4;
            int top = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(offset, 4)); offset += 4;
            bool isPrimary = body[offset++] != 0;
            double scale = BinaryPrimitives.ReadDoubleLittleEndian(body.Slice(offset, 8)); offset += 8;

            if (width <= 0 || width > 32768 || height <= 0 || height > 32768 || !double.IsFinite(scale) || scale <= 0)
            {
                return false;
            }

            list.Add(new MonitorDescriptor(monId, friendly, width, height, left, top, isPrimary, scale));
        }

        if (offset != body.Length)
        {
            return false;
        }

        monitors = list;
        return true;
    }

    private static bool IsValidNormalizedCoord(double value)
        => double.IsFinite(value) && value is >= -0.05 and <= 1.05;

    private static void WriteHeader(
        byte[] buffer,
        RemoteInputMessageType type,
        Guid sessionId,
        ulong sequence,
        long timestampTicks)
    {
        MagicBytes.CopyTo(buffer, 0);
        buffer[4] = ProtocolVersion;
        buffer[5] = (byte)type;
        sessionId.TryWriteBytes(buffer.AsSpan(6, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(22, 8), sequence);
        long ticks = timestampTicks != 0 ? timestampTicks : Stopwatch.GetTimestamp();
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(30, 8), ticks);
    }

    private static byte[] EncodeBoundedUtf8(string? text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return Array.Empty<byte>();
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length <= maxBytes)
        {
            return utf8;
        }

        return utf8.AsSpan(0, maxBytes).ToArray();
    }

    private static bool TryReadLengthPrefixedString(
        ReadOnlySpan<byte> span,
        int maxBytes,
        out string value,
        out int totalBytesConsumed)
    {
        value = string.Empty;
        totalBytesConsumed = 0;

        if (span.Length < 2)
        {
            return false;
        }

        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(0, 2));
        if (len > maxBytes || 2 + len > span.Length)
        {
            return false;
        }

        value = len == 0 ? string.Empty : Encoding.UTF8.GetString(span.Slice(2, len));
        totalBytesConsumed = 2 + len;
        return true;
    }
}

/// <summary>
/// Per-session sequence and rate validator enforcing session binding, monotonic replay/ordering checks,
/// and flood protection on incoming DataChannel packets.
/// </summary>
public sealed class RemoteInputSessionValidator
{
    private readonly Lock _sync = new();
    private readonly Guid _expectedSessionId;
    private readonly int _maxMousePerSecond;
    private readonly int _maxControlPerSecond;

    private ulong _lastMouseMoveSeq;
    private ulong _lastControlSeq;
    private long _mouseWindowStartTicks = Stopwatch.GetTimestamp();
    private int _mouseWindowCount;
    private long _controlWindowStartTicks = Stopwatch.GetTimestamp();
    private int _controlWindowCount;

    public RemoteInputSessionValidator(
        Guid expectedSessionId,
        int maxMouseMovesPerSecond = 1000,
        int maxControlEventsPerSecond = 400)
    {
        _expectedSessionId = expectedSessionId;
        _maxMousePerSecond = Math.Max(10, maxMouseMovesPerSecond);
        _maxControlPerSecond = Math.Max(10, maxControlEventsPerSecond);
    }

    public InputRejectionReason Validate(RemoteInputEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (_expectedSessionId == Guid.Empty || envelope.SessionId != _expectedSessionId)
        {
            return InputRejectionReason.WrongSession;
        }

        long now = Stopwatch.GetTimestamp();

        lock (_sync)
        {
            if (envelope.Type == RemoteInputMessageType.MouseMove)
            {
                if (envelope.SequenceNumber == 0 || envelope.SequenceNumber <= _lastMouseMoveSeq)
                {
                    return InputRejectionReason.StaleOrDuplicateSequence;
                }

                if (Stopwatch.GetElapsedTime(_mouseWindowStartTicks, now).TotalSeconds >= 1.0)
                {
                    _mouseWindowStartTicks = now;
                    _mouseWindowCount = 0;
                }

                if (++_mouseWindowCount > _maxMousePerSecond)
                {
                    return InputRejectionReason.RateLimited;
                }

                _lastMouseMoveSeq = envelope.SequenceNumber;
                return InputRejectionReason.None;
            }

            if (envelope.SequenceNumber == 0 || envelope.SequenceNumber <= _lastControlSeq)
            {
                return InputRejectionReason.StaleOrDuplicateSequence;
            }

            if (Stopwatch.GetElapsedTime(_controlWindowStartTicks, now).TotalSeconds >= 1.0)
            {
                _controlWindowStartTicks = now;
                _controlWindowCount = 0;
            }

            if (++_controlWindowCount > _maxControlPerSecond)
            {
                return InputRejectionReason.RateLimited;
            }

            _lastControlSeq = envelope.SequenceNumber;
            return InputRejectionReason.None;
        }
    }
}
