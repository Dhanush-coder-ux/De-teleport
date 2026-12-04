using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Unicode;

namespace RemoteX.Transfer.Audio;

public enum AudioMessageType : byte
{
    PermissionRequest = 1,
    PermissionGrant = 2,
    PermissionDeny = 3,
    PermissionRevoke = 4
}

public enum AudioRejectionReason
{
    None = 0,
    Malformed = 1,
    WrongSession = 2,
    StaleOrDuplicateSequence = 3,
    Unauthorized = 4
}

public sealed record AudioControlEnvelope(
    AudioMessageType Type,
    Guid SessionId,
    ulong SequenceNumber,
    long TimestampTicks,
    string? Reason = null);

/// <summary>
/// Strict binary wire framing ("RXAU") for session-bound remote system audio authorization control signals.
/// Audio media itself travels over DTLS-SRTP Opus RTP; control signals enforce explicit host consent.
/// </summary>
public static class AudioProtocol
{
    public const byte ProtocolVersion = 1;
    public const int HeaderSize = 38;
    public const int MaxControlMessageBytes = 256;
    private const int MaxReasonUtf8Bytes = 128;

    // Magic: "RXAU"
    private static readonly byte[] MagicBytes = [0x52, 0x58, 0x41, 0x55];

    public static bool IsAudioControlPacket(ReadOnlySpan<byte> payload)
        => payload.Length >= HeaderSize &&
           payload[0] == MagicBytes[0] &&
           payload[1] == MagicBytes[1] &&
           payload[2] == MagicBytes[2] &&
           payload[3] == MagicBytes[3];

    public static byte[] EncodeControl(
        AudioMessageType type,
        Guid sessionId,
        ulong sequence,
        string? reason = null)
    {
        byte[] reasonBytes = EncodeBoundedUtf8(reason, MaxReasonUtf8Bytes);
        byte[] buf = new byte[HeaderSize + 2 + reasonBytes.Length];
        MagicBytes.CopyTo(buf);
        buf[4] = ProtocolVersion;
        buf[5] = (byte)type;
        sessionId.TryWriteBytes(buf.AsSpan(6, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(22, 8), sequence);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(30, 8), Stopwatch.GetTimestamp());
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(HeaderSize, 2), (ushort)reasonBytes.Length);
        reasonBytes.CopyTo(buf.AsSpan(HeaderSize + 2));
        return buf;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> payload,
        out AudioControlEnvelope? envelope,
        out AudioRejectionReason rejectionReason)
    {
        envelope = null;
        rejectionReason = AudioRejectionReason.Malformed;

        if (!IsAudioControlPacket(payload) || payload.Length > MaxControlMessageBytes || payload.Length < HeaderSize + 2)
        {
            return false;
        }

        if (payload[4] != ProtocolVersion)
        {
            return false;
        }

        var type = (AudioMessageType)payload[5];
        if (type is not (AudioMessageType.PermissionRequest or
            AudioMessageType.PermissionGrant or
            AudioMessageType.PermissionDeny or
            AudioMessageType.PermissionRevoke))
        {
            return false;
        }

        var sessionId = new Guid(payload.Slice(6, 16));
        if (sessionId == Guid.Empty)
        {
            rejectionReason = AudioRejectionReason.WrongSession;
            return false;
        }

        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(22, 8));
        long tsTicks = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(30, 8));
        int reasonLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(HeaderSize, 2));
        if (reasonLen > MaxReasonUtf8Bytes || payload.Length != HeaderSize + 2 + reasonLen)
        {
            return false;
        }

        ReadOnlySpan<byte> reasonSpan = payload.Slice(HeaderSize + 2, reasonLen);
        if (!Utf8.IsValid(reasonSpan))
        {
            return false;
        }

        string reason = reasonLen > 0 ? Encoding.UTF8.GetString(reasonSpan) : string.Empty;
        envelope = new AudioControlEnvelope(type, sessionId, seq, tsTicks, reason);
        rejectionReason = AudioRejectionReason.None;
        return true;
    }

    private static byte[] EncodeBoundedUtf8(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            return [];
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        if (utf8.Length <= maxBytes)
        {
            return utf8;
        }

        int len = maxBytes;
        while (len > 0 && (utf8[len - 1] & 0xC0) == 0x80)
        {
            len--;
        }

        return utf8.AsSpan(0, len).ToArray();
    }
}

/// <summary>
/// Validates session ownership and monotonic sequence numbers for incoming audio control messages.
/// </summary>
public sealed class AudioSessionValidator
{
    private readonly Guid _expectedSessionId;
    private readonly Lock _sync = new();
    private ulong _highestControlSeq;

    public AudioSessionValidator(Guid expectedSessionId)
    {
        if (expectedSessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must be non-empty.", nameof(expectedSessionId));
        }

        _expectedSessionId = expectedSessionId;
    }

    public AudioRejectionReason Validate(AudioControlEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (envelope.SessionId != _expectedSessionId)
        {
            return AudioRejectionReason.WrongSession;
        }

        if (envelope.SequenceNumber == 0)
        {
            return AudioRejectionReason.StaleOrDuplicateSequence;
        }

        lock (_sync)
        {
            if (envelope.SequenceNumber <= _highestControlSeq)
            {
                return AudioRejectionReason.StaleOrDuplicateSequence;
            }

            _highestControlSeq = envelope.SequenceNumber;
        }

        return AudioRejectionReason.None;
    }
}
