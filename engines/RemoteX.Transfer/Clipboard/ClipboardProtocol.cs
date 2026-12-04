using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using RemoteX.Contracts.Engines;

namespace RemoteX.Transfer.Clipboard;

public enum ClipboardMessageType : byte
{
    PermissionRequest = 1,
    PermissionGrant = 2,
    PermissionDeny = 3,
    PermissionRevoke = 4,
    TextChunk = 5
}

public enum ClipboardRejectionReason
{
    None = 0,
    Malformed = 1,
    WrongSession = 2,
    StaleOrDuplicateSequence = 3,
    Unauthorized = 4,
    PayloadTooLarge = 5,
    InvalidUtf8 = 6,
    HashMismatch = 7,
    RateLimited = 8
}

public sealed record ClipboardEnvelope(
    ClipboardMessageType Type,
    Guid SessionId,
    ulong SequenceNumber,
    long TimestampTicks,
    string? Reason = null,
    ulong TextTransferId = 0,
    int TotalUtf8Bytes = 0,
    byte[]? Sha256Digest = null,
    int ChunkOffset = 0,
    ReadOnlyMemory<byte> ChunkBytes = default);

/// <summary>
/// Strict binary wire framing ("RXCB") for session-bound clipboard permission signals and chunked UTF-8 text sync.
/// Never carries arbitrary execution payloads or exceeds configured byte caps.
/// </summary>
public static class ClipboardProtocol
{
    public const byte ProtocolVersion = 1;
    public const int HeaderSize = 38;
    public const int ChunkHeaderSize = 52; // 8 + 4 + 32 + 4 + 4
    public const int MaxChunkBytes = 16 * 1024;
    public const int HardCeilingTextBytes = 8 * 1024 * 1024;
    private const int MaxReasonUtf8Bytes = 128;

    // Magic: "RXCB"
    private static readonly byte[] MagicBytes = [0x52, 0x58, 0x43, 0x42];

    public static bool IsClipboardPacket(ReadOnlySpan<byte> payload)
        => payload.Length >= HeaderSize &&
           payload[0] == MagicBytes[0] &&
           payload[1] == MagicBytes[1] &&
           payload[2] == MagicBytes[2] &&
           payload[3] == MagicBytes[3];

    public static byte[] EncodeControlSignal(
        ClipboardMessageType type,
        Guid sessionId,
        ulong sequence,
        string? reason = null,
        long timestampTicks = 0)
    {
        if (type is not (ClipboardMessageType.PermissionRequest or
            ClipboardMessageType.PermissionGrant or
            ClipboardMessageType.PermissionDeny or
            ClipboardMessageType.PermissionRevoke))
        {
            throw new ArgumentOutOfRangeException(nameof(type), "Unsupported clipboard control signal type.");
        }

        byte[] reasonBytes = EncodeBoundedUtf8(reason, MaxReasonUtf8Bytes);
        byte[] buf = new byte[HeaderSize + 2 + reasonBytes.Length];
        WriteHeader(buf, type, sessionId, sequence, timestampTicks);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(HeaderSize, 2), (ushort)reasonBytes.Length);
        reasonBytes.CopyTo(buf.AsSpan(HeaderSize + 2));
        return buf;
    }

    public static List<byte[]> EncodeTextChunks(
        Guid sessionId,
        Func<ulong> nextSequence,
        ulong transferId,
        ReadOnlySpan<byte> utf8Bytes,
        int maxAllowedBytes,
        long timestampTicks = 0)
    {
        ArgumentNullException.ThrowIfNull(nextSequence);
        int cap = Math.Clamp(maxAllowedBytes, 1024, HardCeilingTextBytes);
        if (utf8Bytes.IsEmpty || utf8Bytes.Length > cap)
        {
            throw new ArgumentOutOfRangeException(nameof(utf8Bytes), "Clipboard UTF-8 payload length is outside allowed bounds.");
        }

        byte[] digest = SHA256.HashData(utf8Bytes);
        long ts = timestampTicks == 0 ? Stopwatch.GetTimestamp() : timestampTicks;
        var chunks = new List<byte[]>((utf8Bytes.Length + MaxChunkBytes - 1) / MaxChunkBytes);

        for (int offset = 0; offset < utf8Bytes.Length; offset += MaxChunkBytes)
        {
            int len = Math.Min(MaxChunkBytes, utf8Bytes.Length - offset);
            byte[] buf = new byte[HeaderSize + ChunkHeaderSize + len];
            WriteHeader(buf, ClipboardMessageType.TextChunk, sessionId, nextSequence(), ts);

            Span<byte> meta = buf.AsSpan(HeaderSize, ChunkHeaderSize);
            BinaryPrimitives.WriteUInt64LittleEndian(meta.Slice(0, 8), transferId);
            BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(8, 4), utf8Bytes.Length);
            digest.CopyTo(meta.Slice(12, 32));
            BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(44, 4), offset);
            BinaryPrimitives.WriteInt32LittleEndian(meta.Slice(48, 4), len);
            utf8Bytes.Slice(offset, len).CopyTo(buf.AsSpan(HeaderSize + ChunkHeaderSize, len));
            chunks.Add(buf);
        }

        return chunks;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> payload,
        int maxAllowedTextBytes,
        out ClipboardEnvelope? envelope,
        out ClipboardRejectionReason rejectionReason)
    {
        envelope = null;
        rejectionReason = ClipboardRejectionReason.Malformed;

        if (!IsClipboardPacket(payload))
        {
            return false;
        }

        byte version = payload[4];
        if (version != ProtocolVersion)
        {
            return false;
        }

        var type = (ClipboardMessageType)payload[5];
        var sessionId = new Guid(payload.Slice(6, 16));
        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(22, 8));
        long tsTicks = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(30, 8));
        ReadOnlySpan<byte> body = payload.Slice(HeaderSize);

        int cap = Math.Clamp(maxAllowedTextBytes, 1024, HardCeilingTextBytes);

        switch (type)
        {
            case ClipboardMessageType.PermissionRequest:
            case ClipboardMessageType.PermissionGrant:
            case ClipboardMessageType.PermissionDeny:
            case ClipboardMessageType.PermissionRevoke:
                if (body.Length < 2)
                {
                    return false;
                }
                int reasonLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(0, 2));
                if (reasonLen > MaxReasonUtf8Bytes || body.Length != 2 + reasonLen)
                {
                    return false;
                }
                if (!Utf8.IsValid(body.Slice(2, reasonLen)))
                {
                    rejectionReason = ClipboardRejectionReason.InvalidUtf8;
                    return false;
                }
                string reason = Encoding.UTF8.GetString(body.Slice(2, reasonLen));
                envelope = new ClipboardEnvelope(type, sessionId, seq, tsTicks, Reason: reason);
                break;

            case ClipboardMessageType.TextChunk:
                if (body.Length <= ChunkHeaderSize)
                {
                    return false;
                }
                ulong transferId = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(0, 8));
                int totalBytes = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(8, 4));
                if (totalBytes <= 0 || totalBytes > cap)
                {
                    rejectionReason = ClipboardRejectionReason.PayloadTooLarge;
                    return false;
                }

                byte[] digest = body.Slice(12, 32).ToArray();
                int chunkOffset = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(44, 4));
                int chunkLength = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(48, 4));

                if (chunkLength <= 0 ||
                    chunkLength > MaxChunkBytes ||
                    chunkOffset < 0 ||
                    (long)chunkOffset + chunkLength > totalBytes ||
                    body.Length != ChunkHeaderSize + chunkLength)
                {
                    return false;
                }

                byte[] chunkCopy = body.Slice(ChunkHeaderSize, chunkLength).ToArray();
                envelope = new ClipboardEnvelope(
                    type,
                    sessionId,
                    seq,
                    tsTicks,
                    TextTransferId: transferId,
                    TotalUtf8Bytes: totalBytes,
                    Sha256Digest: digest,
                    ChunkOffset: chunkOffset,
                    ChunkBytes: chunkCopy);
                break;

            default:
                return false;
        }

        rejectionReason = ClipboardRejectionReason.None;
        return true;
    }

    private static void WriteHeader(Span<byte> buf, ClipboardMessageType type, Guid sessionId, ulong seq, long ticks)
    {
        MagicBytes.CopyTo(buf);
        buf[4] = ProtocolVersion;
        buf[5] = (byte)type;
        sessionId.TryWriteBytes(buf.Slice(6, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(22, 8), seq);
        BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(30, 8), ticks == 0 ? Stopwatch.GetTimestamp() : ticks);
    }

    private static byte[] EncodeBoundedUtf8(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return [];
        }

        byte[] raw = Encoding.UTF8.GetBytes(value);
        if (raw.Length <= maxBytes)
        {
            return raw;
        }

        int len = maxBytes;
        while (len > 0 && (raw[len] & 0xC0) == 0x80)
        {
            len--;
        }

        return raw[..len];
    }
}

/// <summary>
/// Enforces active session binding, anti-replay sequence monotonicity, and per-transfer sliding-window rate limits.
/// </summary>
public sealed class ClipboardSessionValidator
{
    private readonly Guid _expectedSessionId;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxUpdatesPerSecond;
    private readonly Lock _sync = new();
    private ulong _highestSequence;
    private bool _hasSequence;
    private ulong _lastRateLimitedTransferId;
    private readonly Queue<DateTimeOffset> _transferWindow = new();

    public ClipboardSessionValidator(
        Guid expectedSessionId,
        int maxUpdatesPerSecond = 10,
        TimeProvider? timeProvider = null)
    {
        if (expectedSessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must be non-empty.", nameof(expectedSessionId));
        }

        _expectedSessionId = expectedSessionId;
        _maxUpdatesPerSecond = Math.Clamp(maxUpdatesPerSecond, 1, 60);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ClipboardRejectionReason Validate(ClipboardEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (envelope.SessionId != _expectedSessionId)
        {
            return ClipboardRejectionReason.WrongSession;
        }

        lock (_sync)
        {
            if (_hasSequence && envelope.SequenceNumber <= _highestSequence)
            {
                return ClipboardRejectionReason.StaleOrDuplicateSequence;
            }

            if (envelope.Type == ClipboardMessageType.TextChunk &&
                envelope.TextTransferId != _lastRateLimitedTransferId)
            {
                DateTimeOffset now = _timeProvider.GetUtcNow();
                DateTimeOffset cutoff = now.AddSeconds(-1);
                while (_transferWindow.Count > 0 && _transferWindow.Peek() < cutoff)
                {
                    _transferWindow.Dequeue();
                }

                if (_transferWindow.Count >= _maxUpdatesPerSecond)
                {
                    return ClipboardRejectionReason.RateLimited;
                }

                _transferWindow.Enqueue(now);
                _lastRateLimitedTransferId = envelope.TextTransferId;
            }

            _highestSequence = envelope.SequenceNumber;
            _hasSequence = true;
            return ClipboardRejectionReason.None;
        }
    }
}
