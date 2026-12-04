using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Contracts.Engines;
using RemoteX.Transfer.Files;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class FileTransferUnitTests
{
    [Theory]
    [InlineData("report_2026.pdf", true, "report_2026.pdf")]
    [InlineData("  notes.txt ", true, "notes.txt")]
    [InlineData("../evil.exe", false, "")]
    [InlineData(@"folder\evil.dll", false, "")]
    [InlineData("file.txt:ads_stream", false, "")]
    [InlineData("CON", false, "")]
    [InlineData("NUL.txt", false, "")]
    [InlineData("COM1", false, "")]
    [InlineData("", false, "")]
    public void SafeFilePathPolicy_ValidatesAndRejectsUnsafeFilenames(string raw, bool expectedOk, string expectedSafe)
    {
        bool ok = SafeFilePathPolicy.TrySanitizeFileName(raw, out string safe);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedSafe, safe);
        }
    }

    [Fact]
    public void SafeFilePathPolicy_ResolvesUniqueCollisionsCleanly()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"RemoteX_PathCollision_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string p0 = SafeFilePathPolicy.ResolveUniqueDestinationPath(dir, "sample.bin");
            Assert.Equal(Path.Combine(dir, "sample.bin"), p0);
            File.WriteAllBytes(p0, [1]);

            string p1 = SafeFilePathPolicy.ResolveUniqueDestinationPath(dir, "sample.bin");
            Assert.Equal(Path.Combine(dir, "sample (1).bin"), p1);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FileTransferProtocol_RoundTripsFrames_AndRejectsOversizedOrReplay()
    {
        Guid sessionId = Guid.NewGuid();
        Guid transferId = Guid.NewGuid();
        byte[] digest = SHA256.HashData("hello"u8);

        byte[] offer = FileTransferProtocol.EncodeOffer(
            sessionId, 1, transferId, "archive.zip", 1024 * 1024, 32 * 1024, digest, 10L * 1024 * 1024);
        Assert.True(FileTransferProtocol.TryDecode(offer, 10L * 1024 * 1024, out FileTransferEnvelope? env, out FileTransferRejectionReason err));
        Assert.Equal(FileTransferRejectionReason.None, err);
        Assert.Equal("archive.zip", env!.SanitizedFileName);
        Assert.Equal(1024 * 1024, env.TotalBytes);

        // Enforce receiver max file limit
        Assert.False(FileTransferProtocol.TryDecode(offer, 512 * 1024, out _, out FileTransferRejectionReason tooBigErr));
        Assert.Equal(FileTransferRejectionReason.FileTooLarge, tooBigErr);

        var validator = new FileTransferSessionValidator(sessionId);
        Assert.Equal(FileTransferRejectionReason.None, validator.Validate(env));
        Assert.Equal(FileTransferRejectionReason.StaleOrDuplicateSequence, validator.Validate(env));

        byte[] wrongSess = FileTransferProtocol.EncodeOffsetControl(FileTransferMessageType.Accept, Guid.NewGuid(), 2, transferId, 0);
        Assert.True(FileTransferProtocol.TryDecode(wrongSess, 10L * 1024 * 1024, out FileTransferEnvelope? wrongEnv, out _));
        Assert.Equal(FileTransferRejectionReason.WrongSession, validator.Validate(wrongSess is not null ? wrongEnv! : wrongEnv!));
    }

    [Fact]
    public async Task FileTransferManager_SupportsPauseResume_AndDeletesStagingOnCancel()
    {
        string root = Path.Combine(Path.GetTempPath(), $"RemoteX_FtUnit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string srcFile = Path.Combine(root, "payload_source.bin");
            string destFile = Path.Combine(root, "dest", "payload_received.bin");
            byte[] data = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 333); // ~2 MB
            await File.WriteAllBytesAsync(srcFile, data);
            string expectedHash = Convert.ToHexString(SHA256.HashData(data));

            await using var sender = new FileTransferManager(NullLogger<FileTransferManager>.Instance);
            await using var receiver = new FileTransferManager(NullLogger<FileTransferManager>.Instance);

            Guid sessionId = Guid.NewGuid();
            var completedTcs = new TaskCompletionSource<FileTransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
            var offerTcs = new TaskCompletionSource<IncomingFileOfferEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var midpointReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            long observedPauseBytes = 0;

            receiver.IncomingFileOfferReceived += (_, o) => offerTcs.TrySetResult(o);
            receiver.TransferProgressChanged += (_, p) =>
            {
                if (p.State == FileTransferState.Paused)
                {
                    Volatile.Write(ref observedPauseBytes, p.BytesTransferred);
                }
                else if (p.State == FileTransferState.Completed)
                {
                    completedTcs.TrySetResult(p);
                }
            };

            long sentChunks = 0;
            sender.BindSession(sessionId, Path.Combine(root, "s_stage"), 50L * 1024 * 1024,
                (pkt, ct) =>
                {
                    if (Interlocked.Increment(ref sentChunks) == 10)
                    {
                        midpointReached.TrySetResult(true);
                    }
                    return receiver.HandleIncomingPacketAsync(pkt.ToArray(), ct) is Task t ? new ValueTask(t) : ValueTask.CompletedTask;
                },
                async (_, ct) =>
                {
                    if (Volatile.Read(ref sentChunks) >= 10 && !resumeGate.Task.IsCompleted)
                    {
                        await resumeGate.Task.WaitAsync(ct);
                    }
                });

            receiver.BindSession(sessionId, Path.Combine(root, "r_stage"), 50L * 1024 * 1024,
                (pkt, ct) => sender.HandleIncomingPacketAsync(pkt.ToArray(), ct) is Task t ? new ValueTask(t) : ValueTask.CompletedTask,
                (_, _) => Task.CompletedTask);

            Guid tid = await sender.OfferFileAsync(srcFile);
            IncomingFileOfferEventArgs offer = await offerTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("payload_source.bin", offer.SanitizedFileName);
            Assert.Equal(expectedHash, offer.ExpectedSha256Hex);

            await receiver.AcceptFileAsync(tid, destFile, overwriteSelectedFile: true);
            await midpointReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await sender.PauseTransferAsync(tid);

            await Task.Delay(50);
            Assert.InRange(Volatile.Read(ref observedPauseBytes), 1, data.Length - 1);

            // Release gate and trigger sender-initiated resume from receiver's exact .part offset
            resumeGate.TrySetResult(true);
            await sender.ResumeTransferAsync(tid);
            FileTransferProgress done = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(FileTransferState.Completed, done.State);
            Assert.Equal(data.Length, done.BytesTransferred);
            byte[] receivedBytes = await File.ReadAllBytesAsync(destFile);
            Assert.Equal(expectedHash, Convert.ToHexString(SHA256.HashData(receivedBytes)));

            // Cancel test: verify staging .part is deleted cleanly
            string src2 = Path.Combine(root, "cancel_src.bin");
            await File.WriteAllBytesAsync(src2, RandomNumberGenerator.GetBytes(256 * 1024));
            var offer2Tcs = new TaskCompletionSource<IncomingFileOfferEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            receiver.IncomingFileOfferReceived += (_, o) => offer2Tcs.TrySetResult(o);
            Guid tid2 = await sender.OfferFileAsync(src2);
            await offer2Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await receiver.AcceptFileAsync(tid2, Path.Combine(root, "dest", "cancelled.bin"));
            await sender.CancelTransferAsync(tid2);
            await Task.Delay(50);

            Assert.Empty(Directory.GetFiles(Path.Combine(root, "r_stage"), "*.part", SearchOption.AllDirectories));
            Assert.False(File.Exists(Path.Combine(root, "dest", "cancelled.bin")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
