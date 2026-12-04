using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Unicode;

namespace RemoteX.Transfer.Files;

public enum FileTransferMessageType : byte
{
    Offer = 1,
    Accept = 2,
    Reject = 3,
    Pause = 4,
    Resume = 5,
    Cancel = 6,
    Chunk = 7,
    AckWindow = 8,
    Complete = 9
}

public enum FileTransferRejectionReason
{
    None = 0,
    Malformed = 1,
    WrongSession = 2,
    StaleOrDuplicateSequence = 3,
    Unauthorized = 4,
    FileTooLarge = 5,
    InvalidFileName = 6,
    InvalidUtf8 = 7
}

public sealed record FileTransferEnvelope(
    FileTransferMessageType Type,
    Guid SessionId,
    ulong SequenceNumber,
    long TimestampTicks,
    Guid TransferId,
    string? SanitizedFileName = null,
    long TotalBytes = 0,
    int ChunkSize = 0,
    byte[]? Sha256Digest = null,
    long OffsetBytes = 0,
    string? Reason = null,
    ReadOnlyMemory<byte> ChunkBytes = default);

/// <summary>
/// Strict binary wire protocol ("RXFT") for authenticated, SHA-256-verified chunked file transfer over "remotex-file".
/// </summary>
public static class FileTransferProtocol
{
    public const byte ProtocolVersion = 1;
    public const int HeaderSize = 38;
    public const int MaxChunkBytes = 32 * 1024;
    public const long HardCeilingFileBytes = 4L * 1024 * 1024 * 1024; // 4 GB
    private const int MaxReasonUtf8Bytes = 128;
    private const int MaxFileNameUtf8Bytes = 256;

    // Magic: "RXFT"
    private static readonly byte[] MagicBytes = [0x52, 0x58, 0x46, 0x54];

    public static bool IsFileTransferPacket(ReadOnlySpan<byte> payload)
        => payload.Length >= HeaderSize + 16 &&
           payload[0] == MagicBytes[0] &&
           payload[1] == MagicBytes[1] &&
           payload[2] == MagicBytes[2] &&
           payload[3] == MagicBytes[3];

    public static byte[] EncodeOffer(
        Guid sessionId,
        ulong sequence,
        Guid transferId,
        string sanitizedFileName,
        long totalBytes,
        int chunkSize,
        ReadOnlySpan<byte> sha256Digest,
        long maxAllowedBytes)
    {
        if (!SafeFilePathPolicy.TrySanitizeFileName(sanitizedFileName, out string safeName))
        {
            throw new ArgumentException("Filename must pass SafeFilePathPolicy validation.", nameof(sanitizedFileName));
        }

        long cap = Math.Clamp(maxAllowedBytes, 1, HardCeilingFileBytes);
        if (totalBytes < 0 || totalBytes > cap)
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes), "File size is outside allowed transfer limits.");
        }

        if (sha256Digest.Length != 32)
        {
            throw new ArgumentException("SHA-256 digest must be 32 bytes.", nameof(sha256Digest));
        }

        byte[] nameBytes = Encoding.UTF8.GetBytes(safeName);
        if (nameBytes.Length > MaxFileNameUtf8Bytes)
        {
            throw new ArgumentException("Filename UTF-8 byte length exceeds limit.", nameof(sanitizedFileName));
        }

        // Body: TransferId(16) + TotalBytes(8) + ChunkSize(4) + Sha256(32) + NameLen(2) + NameBytes
        byte[] buf = new byte[HeaderSize + 62 + nameBytes.Length];
        WriteHeader(buf, FileTransferMessageType.Offer, sessionId, sequence);
        Span<byte> body = buf.AsSpan(HeaderSize);
        transferId.TryWriteBytes(body.Slice(0, 16));
        BinaryPrimitives.WriteInt64LittleEndian(body.Slice(16, 8), totalBytes);
        BinaryPrimitives.WriteInt32LittleEndian(body.Slice(24, 4), Math.Clamp(chunkSize, 1024, MaxChunkBytes));
        sha256Digest.CopyTo(body.Slice(28, 32));
        BinaryPrimitives.WriteUInt16LittleEndian(body.Slice(60, 2), (ushort)nameBytes.Length);
        nameBytes.CopyTo(body.Slice(62));
        return buf;
    }

    public static byte[] EncodeOffsetControl(
        FileTransferMessageType type,
        Guid sessionId,
        ulong sequence,
        Guid transferId,
        long offsetBytes)
    {
        if (type is not (FileTransferMessageType.Accept or FileTransferMessageType.Resume or FileTransferMessageType.AckWindow))
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        byte[] buf = new byte[HeaderSize + 24];
        WriteHeader(buf, type, sessionId, sequence);
        Span<byte> body = buf.AsSpan(HeaderSize);
        transferId.TryWriteBytes(body.Slice(0, 16));
        BinaryPrimitives.WriteInt64LittleEndian(
            body.Slice(16, 8),
            type == FileTransferMessageType.Resume ? Math.Max(-1L, offsetBytes) : Math.Max(0L, offsetBytes));
        return buf;
    }

    public static byte[] EncodeReasonControl(
        FileTransferMessageType type,
        Guid sessionId,
        ulong sequence,
        Guid transferId,
        string? reason = null)
    {
        if (type is not (FileTransferMessageType.Reject or FileTransferMessageType.Pause or FileTransferMessageType.Cancel))
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        byte[] reasonBytes = EncodeBoundedUtf8(reason, MaxReasonUtf8Bytes);
        byte[] buf = new byte[HeaderSize + 18 + reasonBytes.Length];
        WriteHeader(buf, type, sessionId, sequence);
        Span<byte> body = buf.AsSpan(HeaderSize);
        transferId.TryWriteBytes(body.Slice(0, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(body.Slice(16, 2), (ushort)reasonBytes.Length);
        reasonBytes.CopyTo(body.Slice(18));
        return buf;
    }

    public static byte[] EncodeChunk(
        Guid sessionId,
        ulong sequence,
        Guid transferId,
        long offsetBytes,
        ReadOnlySpan<byte> chunkBytes)
    {
        if (offsetBytes < 0 || chunkBytes.IsEmpty || chunkBytes.Length > MaxChunkBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkBytes));
        }

        // Body: TransferId(16) + OffsetBytes(8) + Length(4) + Bytes
        byte[] buf = new byte[HeaderSize + 28 + chunkBytes.Length];
        WriteHeader(buf, FileTransferMessageType.Chunk, sessionId, sequence);
        Span<byte> body = buf.AsSpan(HeaderSize);
        transferId.TryWriteBytes(body.Slice(0, 16));
        BinaryPrimitives.WriteInt64LittleEndian(body.Slice(16, 8), offsetBytes);
        BinaryPrimitives.WriteInt32LittleEndian(body.Slice(24, 4), chunkBytes.Length);
        chunkBytes.CopyTo(body.Slice(28));
        return buf;
    }

    public static byte[] EncodeComplete(
        Guid sessionId,
        ulong sequence,
        Guid transferId,
        ReadOnlySpan<byte> finalSha256Digest)
    {
        if (finalSha256Digest.Length != 32)
        {
            throw new ArgumentException("SHA-256 digest must be 32 bytes.", nameof(finalSha256Digest));
        }

        byte[] buf = new byte[HeaderSize + 48];
        WriteHeader(buf, FileTransferMessageType.Complete, sessionId, sequence);
        Span<byte> body = buf.AsSpan(HeaderSize);
        transferId.TryWriteBytes(body.Slice(0, 16));
        finalSha256Digest.CopyTo(body.Slice(16, 32));
        return buf;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> payload,
        long maxAllowedFileBytes,
        out FileTransferEnvelope? envelope,
        out FileTransferRejectionReason rejectionReason)
    {
        envelope = null;
        rejectionReason = FileTransferRejectionReason.Malformed;

        if (!IsFileTransferPacket(payload) || payload[4] != ProtocolVersion)
        {
            return false;
        }

        var type = (FileTransferMessageType)payload[5];
        var sessionId = new Guid(payload.Slice(6, 16));
        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(22, 8));
        long tsTicks = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(30, 8));
        ReadOnlySpan<byte> body = payload.Slice(HeaderSize);
        var transferId = new Guid(body.Slice(0, 16));
        long cap = Math.Clamp(maxAllowedFileBytes, 1, HardCeilingFileBytes);

        switch (type)
        {
            case FileTransferMessageType.Offer:
                if (body.Length < 62)
                {
                    return false;
                }
                long totalBytes = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(16, 8));
                int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(24, 4));
                if (totalBytes < 0 || totalBytes > cap)
                {
                    rejectionReason = FileTransferRejectionReason.FileTooLarge;
                    return false;
                }
                if (chunkSize < 1024 || chunkSize > MaxChunkBytes)
                {
                    return false;
                }
                byte[] offerHash = body.Slice(28, 32).ToArray();
                int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(60, 2));
                if (nameLen <= 0 || nameLen > MaxFileNameUtf8Bytes || body.Length != 62 + nameLen)
                {
                    return false;
                }
                ReadOnlySpan<byte> rawNameSpan = body.Slice(62, nameLen);
                if (!Utf8.IsValid(rawNameSpan))
                {
                    rejectionReason = FileTransferRejectionReason.InvalidUtf8;
                    return false;
                }
                string rawName = Encoding.UTF8.GetString(rawNameSpan);
                if (!SafeFilePathPolicy.TrySanitizeFileName(rawName, out string safeName))
                {
                    rejectionReason = FileTransferRejectionReason.InvalidFileName;
                    return false;
                }
                envelope = new FileTransferEnvelope(
                    type, sessionId, seq, tsTicks, transferId,
                    SanitizedFileName: safeName, TotalBytes: totalBytes, ChunkSize: chunkSize, Sha256Digest: offerHash);
                break;

            case FileTransferMessageType.Accept:
            case FileTransferMessageType.Resume:
            case FileTransferMessageType.AckWindow:
                if (body.Length != 24)
                {
                    return false;
                }
                long offset = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(16, 8));
                if (offset < -1 || (offset < 0 && type != FileTransferMessageType.Resume))
                {
                    return false;
                }
                envelope = new FileTransferEnvelope(type, sessionId, seq, tsTicks, transferId, OffsetBytes: offset);
                break;

            case FileTransferMessageType.Reject:
            case FileTransferMessageType.Pause:
            case FileTransferMessageType.Cancel:
                if (body.Length < 18)
                {
                    return false;
                }
                int reasonLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(16, 2));
                if (reasonLen > MaxReasonUtf8Bytes || body.Length != 18 + reasonLen)
                {
                    return false;
                }
                if (!Utf8.IsValid(body.Slice(18, reasonLen)))
                {
                    rejectionReason = FileTransferRejectionReason.InvalidUtf8;
                    return false;
                }
                string reason = Encoding.UTF8.GetString(body.Slice(18, reasonLen));
                envelope = new FileTransferEnvelope(type, sessionId, seq, tsTicks, transferId, Reason: reason);
                break;

            case FileTransferMessageType.Chunk:
                if (body.Length <= 28)
                {
                    return false;
                }
                long chunkOffset = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(16, 8));
                int chunkLength = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(24, 4));
                if (chunkOffset < 0 ||
                    chunkLength <= 0 ||
                    chunkLength > MaxChunkBytes ||
                    chunkOffset + chunkLength > cap ||
                    body.Length != 28 + chunkLength)
                {
                    return false;
                }
                byte[] chunkCopy = body.Slice(28, chunkLength).ToArray();
                envelope = new FileTransferEnvelope(
                    type, sessionId, seq, tsTicks, transferId, OffsetBytes: chunkOffset, ChunkBytes: chunkCopy);
                break;

            case FileTransferMessageType.Complete:
                if (body.Length != 48)
                {
                    return false;
                }
                byte[] finalHash = body.Slice(16, 32).ToArray();
                envelope = new FileTransferEnvelope(type, sessionId, seq, tsTicks, transferId, Sha256Digest: finalHash);
                break;

            default:
                return false;
        }

        rejectionReason = FileTransferRejectionReason.None;
        return true;
    }

    private static void WriteHeader(Span<byte> buf, FileTransferMessageType type, Guid sessionId, ulong seq)
    {
        MagicBytes.CopyTo(buf);
        buf[4] = ProtocolVersion;
        buf[5] = (byte)type;
        sessionId.TryWriteBytes(buf.Slice(6, 16));
        BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(22, 8), seq);
        BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(30, 8), Stopwatch.GetTimestamp());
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

public sealed class FileTransferSessionValidator
{
    private readonly Guid _expectedSessionId;
    private readonly Lock _sync = new();
    private ulong _highestSeq;
    private bool _hasSeq;

    public FileTransferSessionValidator(Guid expectedSessionId)
    {
        if (expectedSessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must be non-empty.", nameof(expectedSessionId));
        }

        _expectedSessionId = expectedSessionId;
    }

    public FileTransferRejectionReason Validate(FileTransferEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.SessionId != _expectedSessionId)
        {
            return FileTransferRejectionReason.WrongSession;
        }

        lock (_sync)
        {
            if (_hasSeq && envelope.SequenceNumber <= _highestSeq)
            {
                return FileTransferRejectionReason.StaleOrDuplicateSequence;
            }

            _highestSeq = envelope.SequenceNumber;
            _hasSeq = true;
            return FileTransferRejectionReason.None;
        }
    }
}
