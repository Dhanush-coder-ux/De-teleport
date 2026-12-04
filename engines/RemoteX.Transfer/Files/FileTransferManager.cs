using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;

namespace RemoteX.Transfer.Files;

/// <summary>
/// Manages authenticated bidirectional WebRTC file transfers over a dedicated ordered DataChannel ("remotex-file").
/// Enforces explicit receiver acceptance, configurable size caps, backpressure pacing, pause/resume from
/// verified byte offsets, incremental SHA-256 verification, quarantined staging, and clean cancellation/teardown.
/// Never auto-executes received files.
/// </summary>
public sealed class FileTransferManager : IAsyncDisposable
{
    private const long HighWatermarkBufferedBytes = 512 * 1024;
    private const long CheckpointAckIntervalBytes = 512 * 1024;

    private readonly ILogger<FileTransferManager> _logger;
    private readonly ConcurrentDictionary<Guid, TransferEntry> _transfers = new();
    private readonly SemaphoreSlim _sendSlotGate = new(1, 1);
    private readonly Lock _sync = new();

    private Guid _sessionId;
    private string _stagingDir = string.Empty;
    private long _maxFileBytes = 500L * 1024 * 1024;
    private Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? _sendPacketAsync;
    private Func<long, CancellationToken, Task>? _waitForBufferLowAsync;
    private FileTransferSessionValidator? _validator;
    private ulong _outboundSequence;
    private bool _disposed;

    private long _transfersOffered;
    private long _transfersCompleted;
    private long _transfersRejectedOrCancelled;
    private long _transfersFailedHashOrSize;
    private long _totalBytesTransferred;
    private long _rejectedUnauthorized;

    private sealed class TransferEntry
    {
        public readonly Lock Sync = new();
        public required Guid TransferId { get; init; }
        public required FileTransferDirection Direction { get; init; }
        public required string SanitizedFileName { get; init; }
        public required long TotalBytes { get; init; }
        public required int ChunkSize { get; init; }
        public required byte[] ExpectedSha256 { get; init; }
        public required string ExpectedSha256Hex { get; init; }
        public string? SourcePath { get; init; }
        public string? DestinationPath { get; set; }
        public bool AllowOverwriteDestination { get; set; }
        public string? StagingPartPath { get; set; }
        public FileStream? PartStream { get; set; }
        public IncrementalHash? Hash { get; set; }
        public FileTransferState State { get; set; }
        public bool AwaitingResumeSync { get; set; }
        public long BytesTransferred { get; set; }
        public long ConfirmedBytes { get; set; }
        public long NextAckThreshold { get; set; } = CheckpointAckIntervalBytes;
        public string? ErrorMessage { get; set; }
        public long StartedTicks { get; set; }
        public long LastProgressNotifyTicks { get; set; }
        public CancellationTokenSource? LoopCts { get; set; }
        public Task? ActiveSendTask { get; set; }
    }

    public FileTransferManager(ILogger<FileTransferManager> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event EventHandler<IncomingFileOfferEventArgs>? IncomingFileOfferReceived;
    public event EventHandler<FileTransferProgress>? TransferProgressChanged;

    public void BindSession(
        Guid sessionId,
        string storageRoot,
        long maxFileBytes,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendFilePacketAsync,
        Func<long, CancellationToken, Task> waitForBufferLowAsync)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must be non-empty.", nameof(sessionId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(storageRoot);
        ArgumentNullException.ThrowIfNull(sendFilePacketAsync);
        ArgumentNullException.ThrowIfNull(waitForBufferLowAsync);
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            _sessionId = sessionId;
            _stagingDir = SafeFilePathPolicy.GetSessionStagingDirectory(storageRoot, sessionId);
            _maxFileBytes = Math.Clamp(maxFileBytes, 1024, FileTransferProtocol.HardCeilingFileBytes);
            _sendPacketAsync = sendFilePacketAsync;
            _waitForBufferLowAsync = waitForBufferLowAsync;
            _validator = new FileTransferSessionValidator(sessionId);
        }
    }

    public async Task<Guid> OfferFileAsync(string localFilePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localFilePath);
        ObjectDisposedException.ThrowIf(_disposed, this);

        Guid sessionId;
        long maxBytes;
        lock (_sync)
        {
            sessionId = _sessionId;
            maxBytes = _maxFileBytes;
            if (sessionId == Guid.Empty || _sendPacketAsync is null)
            {
                throw new InvalidOperationException("No active WebRTC session bound for file transfer.");
            }
        }

        var info = new FileInfo(localFilePath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("Selected source file was not found.", localFilePath);
        }

        if (info.Length > maxBytes)
        {
            Interlocked.Increment(ref _transfersFailedHashOrSize);
            throw new InvalidOperationException(
                $"File size ({info.Length / (1024.0 * 1024.0):F1} MB) exceeds limit ({maxBytes / (1024.0 * 1024.0):F0} MB).");
        }

        if (!SafeFilePathPolicy.TrySanitizeFileName(info.Name, out string safeName))
        {
            throw new InvalidOperationException($"Filename '{info.Name}' contains unsafe characters.");
        }

        byte[] sha256;
        await using (FileStream hashStream = new(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        {
            sha256 = await SHA256.HashDataAsync(hashStream, cancellationToken).ConfigureAwait(false);
        }

        Guid transferId = Guid.NewGuid();
        var entry = new TransferEntry
        {
            TransferId = transferId,
            Direction = FileTransferDirection.Outgoing,
            SanitizedFileName = safeName,
            TotalBytes = info.Length,
            ChunkSize = FileTransferProtocol.MaxChunkBytes,
            ExpectedSha256 = sha256,
            ExpectedSha256Hex = Convert.ToHexString(sha256),
            SourcePath = info.FullName,
            State = FileTransferState.Offered,
            StartedTicks = Stopwatch.GetTimestamp()
        };

        _transfers[transferId] = entry;
        Interlocked.Increment(ref _transfersOffered);
        EmitProgress(entry, 0);

        byte[] pkt = FileTransferProtocol.EncodeOffer(
            sessionId,
            NextSeq(),
            transferId,
            safeName,
            info.Length,
            FileTransferProtocol.MaxChunkBytes,
            sha256,
            maxBytes);

        await SendPacketAsync(pkt, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Offered outgoing file transfer {TransferId} ({Name}, {Bytes} bytes).", transferId, safeName, info.Length);
        return transferId;
    }

    public async Task AcceptFileAsync(
        Guid transferId,
        string destinationPath,
        bool overwriteSelectedFile = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_transfers.TryGetValue(transferId, out TransferEntry? entry))
        {
            throw new KeyNotFoundException($"File transfer {transferId} was not found.");
        }

        string? partPath;
        Guid sessionId;
        lock (entry.Sync)
        {
            if (entry.Direction != FileTransferDirection.Incoming || entry.State != FileTransferState.AwaitingAcceptance)
            {
                throw new InvalidOperationException("Transfer is not awaiting acceptance.");
            }

            string fullDest = Path.GetFullPath(destinationPath);
            string fileNameOnly = Path.GetFileName(fullDest);
            if (!SafeFilePathPolicy.TrySanitizeFileName(fileNameOnly, out string safeDestName))
            {
                throw new InvalidOperationException("Destination filename is invalid or unsafe.");
            }

            string destDir = Path.GetDirectoryName(fullDest)
                             ?? throw new InvalidOperationException("Invalid destination directory.");
            entry.DestinationPath = overwriteSelectedFile
                ? Path.Combine(destDir, safeDestName)
                : SafeFilePathPolicy.ResolveUniqueDestinationPath(destDir, safeDestName);
            entry.AllowOverwriteDestination = overwriteSelectedFile;

            Directory.CreateDirectory(_stagingDir);
            partPath = SafeFilePathPolicy.GetStagingPartPath(_stagingDir, transferId);
            entry.StagingPartPath = partPath;
            entry.PartStream = new FileStream(partPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, useAsync: true);
            entry.Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            entry.BytesTransferred = 0;
            entry.ConfirmedBytes = 0;
            entry.State = FileTransferState.Transferring;
            entry.StartedTicks = Stopwatch.GetTimestamp();
            sessionId = _sessionId;
        }

        EmitProgress(entry, 0);
        byte[] acceptPkt = FileTransferProtocol.EncodeOffsetControl(FileTransferMessageType.Accept, sessionId, NextSeq(), transferId, 0);
        await SendPacketAsync(acceptPkt, cancellationToken).ConfigureAwait(false);
    }

    public async Task RejectFileAsync(Guid transferId, string reason = "Rejected by recipient.", CancellationToken cancellationToken = default)
    {
        if (!_transfers.TryGetValue(transferId, out TransferEntry? entry))
        {
            return;
        }

        Guid sessionId;
        lock (entry.Sync)
        {
            if (entry.Direction != FileTransferDirection.Incoming || entry.State != FileTransferState.AwaitingAcceptance)
            {
                return;
            }

            entry.State = FileTransferState.Rejected;
            entry.ErrorMessage = reason;
            CleanupStagingLocked(entry);
            sessionId = _sessionId;
        }

        Interlocked.Increment(ref _transfersRejectedOrCancelled);
        EmitProgress(entry, 0);

        byte[] rejectPkt = FileTransferProtocol.EncodeReasonControl(FileTransferMessageType.Reject, sessionId, NextSeq(), transferId, reason);
        await SendPacketAsync(rejectPkt, cancellationToken).ConfigureAwait(false);
    }

    public async Task PauseTransferAsync(Guid transferId, CancellationToken cancellationToken = default)
    {
        if (!_transfers.TryGetValue(transferId, out TransferEntry? entry))
        {
            return;
        }

        CancellationTokenSource? ctsToCancel = null;
        Task? activeTask = null;
        Guid sessionId;

        lock (entry.Sync)
        {
            if (entry.State != FileTransferState.Transferring)
            {
                return;
            }

            entry.State = FileTransferState.Paused;
            entry.AwaitingResumeSync = false;
            entry.PartStream?.Flush();
            ctsToCancel = entry.LoopCts;
            activeTask = entry.ActiveSendTask;
            sessionId = _sessionId;
        }

        if (ctsToCancel is not null)
        {
            ctsToCancel.Cancel();
        }
        if (activeTask is not null)
        {
            try { await activeTask.ConfigureAwait(false); } catch { /* expected pause */ }
        }

        EmitProgress(entry, 0);
        byte[] pkt = FileTransferProtocol.EncodeReasonControl(FileTransferMessageType.Pause, sessionId, NextSeq(), transferId, "Paused");
        await SendPacketAsync(pkt, cancellationToken).ConfigureAwait(false);
    }

    public async Task ResumeTransferAsync(Guid transferId, CancellationToken cancellationToken = default)
    {
        if (!_transfers.TryGetValue(transferId, out TransferEntry? entry))
        {
            return;
        }

        Guid sessionId;
        long resumeOffset;
        lock (entry.Sync)
        {
            if (entry.State != FileTransferState.Paused)
            {
                return;
            }

            sessionId = _sessionId;
            if (entry.Direction == FileTransferDirection.Incoming)
            {
                resumeOffset = entry.BytesTransferred;
                entry.AwaitingResumeSync = true;
                entry.State = FileTransferState.Transferring;
                entry.StartedTicks = Stopwatch.GetTimestamp();
            }
            else
            {
                // Ask receiver for its authoritative confirmed .part byte offset so zero bytes are lost or duplicated
                resumeOffset = -1;
            }
        }

        EmitProgress(entry, 0);
        byte[] pkt = FileTransferProtocol.EncodeOffsetControl(FileTransferMessageType.Resume, sessionId, NextSeq(), transferId, resumeOffset);
        await SendPacketAsync(pkt, cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelTransferAsync(Guid transferId, string reason = "Cancelled by user.", CancellationToken cancellationToken = default)
    {
        if (!_transfers.TryGetValue(transferId, out TransferEntry? entry))
        {
            return;
        }

        CancellationTokenSource? ctsToCancel;
        Task? activeTask;
        Guid sessionId;

        lock (entry.Sync)
        {
            if (entry.State is FileTransferState.Completed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Failed)
            {
                return;
            }

            entry.State = FileTransferState.Cancelled;
            entry.ErrorMessage = reason;
            ctsToCancel = entry.LoopCts;
            activeTask = entry.ActiveSendTask;
            sessionId = _sessionId;
        }

        if (ctsToCancel is not null)
        {
            ctsToCancel.Cancel();
        }
        if (activeTask is not null)
        {
            try { await activeTask.ConfigureAwait(false); } catch { /* expected cancel */ }
        }

        lock (entry.Sync)
        {
            CleanupStagingLocked(entry);
        }

        Interlocked.Increment(ref _transfersRejectedOrCancelled);
        EmitProgress(entry, 0);

        try
        {
            byte[] pkt = FileTransferProtocol.EncodeReasonControl(FileTransferMessageType.Cancel, sessionId, NextSeq(), transferId, reason);
            await SendPacketAsync(pkt, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Ignore send failure when closing
        }
    }

    public IReadOnlyList<FileTransferProgress> GetTransfersSnapshot()
    {
        var list = new List<FileTransferProgress>(_transfers.Count);
        foreach (TransferEntry entry in _transfers.Values)
        {
            lock (entry.Sync)
            {
                list.Add(BuildProgressLocked(entry, 0));
            }
        }
        return list;
    }

    public FileTransferMetrics GetMetrics() => new(
        Interlocked.Read(ref _transfersOffered),
        Interlocked.Read(ref _transfersCompleted),
        Interlocked.Read(ref _transfersRejectedOrCancelled),
        Interlocked.Read(ref _transfersFailedHashOrSize),
        Interlocked.Read(ref _totalBytesTransferred),
        Interlocked.Read(ref _rejectedUnauthorized));

    public async Task HandleIncomingPacketAsync(ReadOnlyMemory<byte> rawPayload, CancellationToken cancellationToken = default)
    {
        if (_disposed || !FileTransferProtocol.IsFileTransferPacket(rawPayload.Span))
        {
            return;
        }

        long maxBytes;
        FileTransferSessionValidator? validator;
        lock (_sync)
        {
            maxBytes = _maxFileBytes;
            validator = _validator;
        }

        if (!FileTransferProtocol.TryDecode(rawPayload.Span, maxBytes, out FileTransferEnvelope? env, out FileTransferRejectionReason err) ||
            env is null)
        {
            if (err is FileTransferRejectionReason.FileTooLarge or FileTransferRejectionReason.InvalidFileName)
            {
                Interlocked.Increment(ref _transfersFailedHashOrSize);
            }
            return;
        }

        if (validator is null || validator.Validate(env) != FileTransferRejectionReason.None)
        {
            Interlocked.Increment(ref _rejectedUnauthorized);
            return;
        }

        switch (env.Type)
        {
            case FileTransferMessageType.Offer:
                HandleIncomingOffer(env, maxBytes);
                break;

            case FileTransferMessageType.Accept:
                HandleIncomingAccept(env);
                break;

            case FileTransferMessageType.Reject:
                HandleIncomingRejectOrCancel(env, isReject: true);
                break;

            case FileTransferMessageType.Pause:
                await HandleIncomingPauseAsync(env).ConfigureAwait(false);
                break;

            case FileTransferMessageType.Resume:
                await HandleIncomingResumeAsync(env).ConfigureAwait(false);
                break;

            case FileTransferMessageType.Cancel:
                HandleIncomingRejectOrCancel(env, isReject: false);
                break;

            case FileTransferMessageType.Chunk:
                await HandleIncomingChunkAsync(env, cancellationToken).ConfigureAwait(false);
                break;

            case FileTransferMessageType.AckWindow:
                if (_transfers.TryGetValue(env.TransferId, out TransferEntry? ackEntry))
                {
                    lock (ackEntry.Sync)
                    {
                        ackEntry.ConfirmedBytes = Math.Max(ackEntry.ConfirmedBytes, env.OffsetBytes);
                    }
                }
                break;

            case FileTransferMessageType.Complete:
                await HandleIncomingCompleteAsync(env).ConfigureAwait(false);
                break;
        }
    }

    public void RevokeAllAndCleanup(string reason)
    {
        foreach (TransferEntry entry in _transfers.Values)
        {
            lock (entry.Sync)
            {
                if (entry.State is FileTransferState.Offered or FileTransferState.AwaitingAcceptance or FileTransferState.Transferring or FileTransferState.Paused)
                {
                    entry.State = FileTransferState.Cancelled;
                    entry.ErrorMessage = reason;
                }

                try { entry.LoopCts?.Cancel(); } catch { /* ignore */ }
                CleanupStagingLocked(entry);
            }
            EmitProgress(entry, 0);
        }

        TryDeleteStagingDirectory();
    }

    private void HandleIncomingOffer(FileTransferEnvelope env, long maxBytes)
    {
        if (env.TotalBytes < 0 || env.TotalBytes > maxBytes ||
            string.IsNullOrWhiteSpace(env.SanitizedFileName) ||
            env.Sha256Digest is not { Length: 32 })
        {
            Interlocked.Increment(ref _transfersFailedHashOrSize);
            return;
        }

        var entry = new TransferEntry
        {
            TransferId = env.TransferId,
            Direction = FileTransferDirection.Incoming,
            SanitizedFileName = env.SanitizedFileName,
            TotalBytes = env.TotalBytes,
            ChunkSize = env.ChunkSize,
            ExpectedSha256 = env.Sha256Digest,
            ExpectedSha256Hex = Convert.ToHexString(env.Sha256Digest),
            State = FileTransferState.AwaitingAcceptance
        };

        if (_transfers.TryAdd(env.TransferId, entry))
        {
            Interlocked.Increment(ref _transfersOffered);
            EmitProgress(entry, 0);
            IncomingFileOfferReceived?.Invoke(this, new IncomingFileOfferEventArgs(
                env.TransferId,
                env.SessionId,
                env.SanitizedFileName,
                env.TotalBytes,
                entry.ExpectedSha256Hex));
        }
    }

    private void HandleIncomingAccept(FileTransferEnvelope env)
    {
        if (!_transfers.TryGetValue(env.TransferId, out TransferEntry? entry))
        {
            return;
        }

        lock (entry.Sync)
        {
            if (entry.Direction != FileTransferDirection.Outgoing || entry.State != FileTransferState.Offered)
            {
                return;
            }

            long startOffset = Math.Clamp(env.OffsetBytes, 0, entry.TotalBytes);
            entry.State = FileTransferState.Transferring;
            entry.BytesTransferred = startOffset;
            entry.ConfirmedBytes = startOffset;
            entry.StartedTicks = Stopwatch.GetTimestamp();
            StartOutgoingSendLoopLocked(entry, startOffset);
        }

        EmitProgress(entry, 0);
    }

    private async Task HandleIncomingPauseAsync(FileTransferEnvelope env)
    {
        if (!_transfers.TryGetValue(env.TransferId, out TransferEntry? entry))
        {
            return;
        }

        CancellationTokenSource? cts = null;
        Task? task = null;
        lock (entry.Sync)
        {
            if (entry.State != FileTransferState.Transferring)
            {
                return;
            }

            entry.State = FileTransferState.Paused;
            entry.AwaitingResumeSync = false;
            entry.PartStream?.Flush();
            cts = entry.LoopCts;
            task = entry.ActiveSendTask;
        }

        cts?.Cancel();
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { /* expected pause */ }
        }
        EmitProgress(entry, 0);
    }

    private async Task HandleIncomingResumeAsync(FileTransferEnvelope env)
    {
        if (!_transfers.TryGetValue(env.TransferId, out TransferEntry? entry))
        {
            return;
        }

        bool sendControlPacket = false;
        long controlOffset = 0;
        bool startSendLoop = false;
        bool failMismatch = false;
        bool emit = false;
        Guid sessionId;

        lock (entry.Sync)
        {
            sessionId = _sessionId;
            if (entry.Direction == FileTransferDirection.Outgoing)
            {
                if (entry.State != FileTransferState.Paused)
                {
                    return;
                }

                long offset = env.OffsetBytes < 0
                    ? entry.ConfirmedBytes
                    : Math.Clamp(env.OffsetBytes, 0, entry.TotalBytes);
                entry.BytesTransferred = offset;
                entry.ConfirmedBytes = offset;
                entry.State = FileTransferState.Transferring;
                entry.StartedTicks = Stopwatch.GetTimestamp();
                controlOffset = offset;
                sendControlPacket = true;
                startSendLoop = true;
                emit = true;
            }
            else if (env.OffsetBytes < 0)
            {
                if (entry.State != FileTransferState.Paused && !entry.AwaitingResumeSync)
                {
                    return;
                }

                entry.AwaitingResumeSync = true;
                entry.State = FileTransferState.Transferring;
                entry.StartedTicks = Stopwatch.GetTimestamp();
                controlOffset = entry.BytesTransferred;
                sendControlPacket = true;
                emit = true;
            }
            else if (entry.AwaitingResumeSync || entry.State == FileTransferState.Paused)
            {
                if (env.OffsetBytes != entry.BytesTransferred)
                {
                    entry.State = FileTransferState.Failed;
                    entry.AwaitingResumeSync = false;
                    entry.ErrorMessage = "Resume offset did not match staged partial file offset.";
                    CleanupStagingLocked(entry);
                    Interlocked.Increment(ref _transfersFailedHashOrSize);
                    failMismatch = true;
                    emit = true;
                }
                else
                {
                    entry.AwaitingResumeSync = false;
                    entry.State = FileTransferState.Transferring;
                    entry.StartedTicks = Stopwatch.GetTimestamp();
                    emit = true;
                }
            }
        }

        if (emit)
        {
            EmitProgress(entry, 0);
        }

        if (failMismatch)
        {
            return;
        }

        if (sendControlPacket)
        {
            byte[] reply = FileTransferProtocol.EncodeOffsetControl(
                FileTransferMessageType.Resume, sessionId, NextSeq(), entry.TransferId, controlOffset);
            await SendPacketAsync(reply, CancellationToken.None).ConfigureAwait(false);
        }

        if (startSendLoop)
        {
            lock (entry.Sync)
            {
                if (entry.State == FileTransferState.Transferring && !_disposed)
                {
                    StartOutgoingSendLoopLocked(entry, controlOffset);
                }
            }
        }
    }

    private void HandleIncomingRejectOrCancel(FileTransferEnvelope env, bool isReject)
    {
        if (!_transfers.TryGetValue(env.TransferId, out TransferEntry? entry))
        {
            return;
        }

        lock (entry.Sync)
        {
            if (entry.State is FileTransferState.Completed or FileTransferState.Cancelled or FileTransferState.Rejected or FileTransferState.Failed)
            {
                return;
            }

            entry.State = isReject ? FileTransferState.Rejected : FileTransferState.Cancelled;
            entry.ErrorMessage = env.Reason;
            try { entry.LoopCts?.Cancel(); } catch { /* ignore */ }
            CleanupStagingLocked(entry);
        }

        Interlocked.Increment(ref _transfersRejectedOrCancelled);
        EmitProgress(entry, 0);
    }

    private async Task HandleIncomingChunkAsync(FileTransferEnvelope env, CancellationToken ct)
    {
        if (!_transfers.TryGetValue(env.TransferId, out TransferEntry? entry))
        {
            Interlocked.Increment(ref _rejectedUnauthorized);
            return;
        }

        bool sendAck = false;
        long ackOffset = 0;
        double speedBps = 0;
        bool shouldEmit = false;

        lock (entry.Sync)
        {
            if (entry.Direction != FileTransferDirection.Incoming)
            {
                Interlocked.Increment(ref _rejectedUnauthorized);
                return;
            }

            if (entry.State == FileTransferState.Paused || entry.AwaitingResumeSync)
            {
                return;
            }

            if (entry.State != FileTransferState.Transferring)
            {
                Interlocked.Increment(ref _rejectedUnauthorized);
                return;
            }

            if (entry.PartStream is null || entry.Hash is null)
            {
                return;
            }

            if (env.OffsetBytes != entry.BytesTransferred ||
                env.OffsetBytes + env.ChunkBytes.Length > entry.TotalBytes)
            {
                // Out-of-order or size-inflating chunk: fail closed & purge staging
                entry.State = FileTransferState.Failed;
                entry.ErrorMessage = "Received out-of-range or size-exceeding file chunk.";
                CleanupStagingLocked(entry);
                Interlocked.Increment(ref _transfersFailedHashOrSize);
                shouldEmit = true;
                goto DoneLock;
            }

            entry.PartStream.Write(env.ChunkBytes.Span);
            entry.Hash.AppendData(env.ChunkBytes.Span);
            entry.BytesTransferred += env.ChunkBytes.Length;
            entry.ConfirmedBytes = entry.BytesTransferred;
            Interlocked.Add(ref _totalBytesTransferred, env.ChunkBytes.Length);

            if (entry.BytesTransferred >= entry.NextAckThreshold)
            {
                entry.PartStream.Flush();
                entry.NextAckThreshold += CheckpointAckIntervalBytes;
                sendAck = true;
                ackOffset = entry.BytesTransferred;
            }

            long nowTicks = Stopwatch.GetTimestamp();
            if (entry.LastProgressNotifyTicks == 0 ||
                Stopwatch.GetElapsedTime(entry.LastProgressNotifyTicks, nowTicks).TotalMilliseconds >= 100 ||
                entry.BytesTransferred == entry.TotalBytes)
            {
                entry.LastProgressNotifyTicks = nowTicks;
                double elapsedSec = Math.Max(0.05, Stopwatch.GetElapsedTime(entry.StartedTicks, nowTicks).TotalSeconds);
                speedBps = entry.BytesTransferred / elapsedSec;
                shouldEmit = true;
            }
        }

    DoneLock:
        if (shouldEmit)
        {
            EmitProgress(entry, speedBps);
        }

        if (sendAck && !ct.IsCancellationRequested)
        {
            byte[] ack = FileTransferProtocol.EncodeOffsetControl(FileTransferMessageType.AckWindow, _sessionId, NextSeq(), entry.TransferId, ackOffset);
            await SendPacketAsync(ack, ct).ConfigureAwait(false);
        }
    }

    private Task HandleIncomingCompleteAsync(FileTransferEnvelope env)
    {
        if (!_transfers.TryGetValue(env.TransferId, out TransferEntry? entry))
        {
            return Task.CompletedTask;
        }

        lock (entry.Sync)
        {
            if (entry.Direction != FileTransferDirection.Incoming || entry.State != FileTransferState.Transferring)
            {
                return Task.CompletedTask;
            }

            if (entry.BytesTransferred != entry.TotalBytes ||
                entry.PartStream is null ||
                entry.Hash is null ||
                string.IsNullOrWhiteSpace(entry.DestinationPath) ||
                string.IsNullOrWhiteSpace(entry.StagingPartPath))
            {
                entry.State = FileTransferState.Failed;
                entry.ErrorMessage = "Incomplete file transfer payload.";
                CleanupStagingLocked(entry);
                Interlocked.Increment(ref _transfersFailedHashOrSize);
                goto Emit;
            }

            entry.State = FileTransferState.VerifyingHash;
            entry.PartStream.Flush();
            byte[] actualHash = entry.Hash.GetHashAndReset();
            entry.Hash.Dispose();
            entry.Hash = null;
            entry.PartStream.Dispose();
            entry.PartStream = null;

            bool hashValid = CryptographicOperations.FixedTimeEquals(actualHash, entry.ExpectedSha256) &&
                             env.Sha256Digest is { Length: 32 } &&
                             CryptographicOperations.FixedTimeEquals(actualHash, env.Sha256Digest);

            if (!hashValid)
            {
                entry.State = FileTransferState.Failed;
                entry.ErrorMessage = "SHA-256 integrity verification failed; file discarded.";
                CleanupStagingLocked(entry);
                Interlocked.Increment(ref _transfersFailedHashOrSize);
                _logger.LogWarning("Rejected incoming file transfer {TransferId} due to SHA-256 mismatch.", entry.TransferId);
                goto Emit;
            }

            string? dir = Path.GetDirectoryName(entry.DestinationPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.Move(entry.StagingPartPath, entry.DestinationPath, overwrite: entry.AllowOverwriteDestination);
            entry.StagingPartPath = null;
            entry.State = FileTransferState.Completed;
            Interlocked.Increment(ref _transfersCompleted);
            _logger.LogInformation("Completed verified incoming file transfer {TransferId} ({Bytes} bytes).", entry.TransferId, entry.TotalBytes);
        }

    Emit:
        EmitProgress(entry, 0);
        return Task.CompletedTask;
    }

    private void StartOutgoingSendLoopLocked(TransferEntry entry, long startOffset)
    {
        entry.LoopCts?.Dispose();
        entry.LoopCts = new CancellationTokenSource();
        CancellationToken loopToken = entry.LoopCts.Token;
        entry.ActiveSendTask = Task.Run(() => RunOutgoingSendLoopAsync(entry, startOffset, loopToken), CancellationToken.None);
    }

    private async Task RunOutgoingSendLoopAsync(TransferEntry entry, long startOffset, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entry.SourcePath) || _waitForBufferLowAsync is null)
        {
            return;
        }

        await _sendSlotGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var fs = new FileStream(entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            fs.Seek(startOffset, SeekOrigin.Begin);

            byte[] buffer = new byte[entry.ChunkSize];
            long offset = startOffset;

            while (offset < entry.TotalBytes && !ct.IsCancellationRequested)
            {
                await _waitForBufferLowAsync(HighWatermarkBufferedBytes, ct).ConfigureAwait(false);

                int read = await fs.ReadAsync(buffer.AsMemory(0, entry.ChunkSize), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                byte[] chunkPkt = FileTransferProtocol.EncodeChunk(_sessionId, NextSeq(), entry.TransferId, offset, buffer.AsSpan(0, read));
                await SendPacketAsync(chunkPkt, ct).ConfigureAwait(false);

                offset += read;
                Interlocked.Add(ref _totalBytesTransferred, read);

                bool notify = false;
                double speedBps = 0;
                lock (entry.Sync)
                {
                    if (entry.State != FileTransferState.Transferring)
                    {
                        return;
                    }

                    entry.BytesTransferred = offset;
                    long nowTicks = Stopwatch.GetTimestamp();
                    if (entry.LastProgressNotifyTicks == 0 ||
                        Stopwatch.GetElapsedTime(entry.LastProgressNotifyTicks, nowTicks).TotalMilliseconds >= 100 ||
                        offset >= entry.TotalBytes)
                    {
                        entry.LastProgressNotifyTicks = nowTicks;
                        double elapsedSec = Math.Max(0.05, Stopwatch.GetElapsedTime(entry.StartedTicks, nowTicks).TotalSeconds);
                        speedBps = (offset - startOffset) / elapsedSec;
                        notify = true;
                    }
                }

                if (notify)
                {
                    EmitProgress(entry, speedBps);
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            byte[] completePkt = FileTransferProtocol.EncodeComplete(_sessionId, NextSeq(), entry.TransferId, entry.ExpectedSha256);
            await SendPacketAsync(completePkt, ct).ConfigureAwait(false);

            lock (entry.Sync)
            {
                if (entry.State == FileTransferState.Transferring)
                {
                    entry.State = FileTransferState.Completed;
                    Interlocked.Increment(ref _transfersCompleted);
                }
            }
            EmitProgress(entry, 0);
        }
        catch (OperationCanceledException)
        {
            // Paused or cancelled cleanly
        }
        catch (Exception ex)
        {
            lock (entry.Sync)
            {
                entry.State = FileTransferState.Failed;
                entry.ErrorMessage = ex.Message;
            }
            Interlocked.Increment(ref _transfersFailedHashOrSize);
            EmitProgress(entry, 0);
        }
        finally
        {
            _sendSlotGate.Release();
        }
    }

    private ValueTask SendPacketAsync(byte[] packet, CancellationToken ct)
    {
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? sender = _sendPacketAsync;
        return sender is null || _disposed ? ValueTask.CompletedTask : sender(packet, ct);
    }

    private ulong NextSeq() => Interlocked.Increment(ref _outboundSequence);

    private void EmitProgress(TransferEntry entry, double speedBps)
    {
        FileTransferProgress snap;
        lock (entry.Sync)
        {
            snap = BuildProgressLocked(entry, speedBps);
        }
        TransferProgressChanged?.Invoke(this, snap);
    }

    private static FileTransferProgress BuildProgressLocked(TransferEntry e, double speedBps) => new(
        e.TransferId,
        e.SanitizedFileName,
        e.Direction,
        e.State,
        e.BytesTransferred,
        e.TotalBytes,
        speedBps,
        e.ExpectedSha256Hex,
        e.DestinationPath,
        e.ErrorMessage);

    private static void CleanupStagingLocked(TransferEntry entry)
    {
        try { entry.Hash?.Dispose(); } catch { /* ignore */ }
        entry.Hash = null;

        try { entry.PartStream?.Dispose(); } catch { /* ignore */ }
        entry.PartStream = null;

        if (!string.IsNullOrWhiteSpace(entry.StagingPartPath))
        {
            try
            {
                if (File.Exists(entry.StagingPartPath))
                {
                    File.Delete(entry.StagingPartPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup
            }
            entry.StagingPartPath = null;
        }
    }

    private void TryDeleteStagingDirectory()
    {
        if (string.IsNullOrWhiteSpace(_stagingDir))
        {
            return;
        }

        try
        {
            if (Directory.Exists(_stagingDir))
            {
                Directory.Delete(_stagingDir, recursive: true);
            }
        }
        catch
        {
            // Ignore locked directory cleanup on shutdown
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        RevokeAllAndCleanup("File transfer manager disposing.");

        foreach (TransferEntry entry in _transfers.Values)
        {
            Task? t = entry.ActiveSendTask;
            if (t is not null)
            {
                try { await t.ConfigureAwait(false); } catch { /* ignore */ }
            }
            entry.LoopCts?.Dispose();
        }

        _sendSlotGate.Dispose();
    }
}
