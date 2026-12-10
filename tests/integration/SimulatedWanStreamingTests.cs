using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using RemoteX.Application;
using RemoteX.Capture;
using RemoteX.Codec;
using RemoteX.Contracts.Engines;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.Infrastructure;
using RemoteX.Input;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;
using Xunit;
using Xunit.Abstractions;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class SimulatedWanStreamingTests(ITestOutputHelper output)
{
    private static readonly MonitorDescriptor Monitor = new("simulation", "Moving desktop fixture", 1920, 1080, 0, 0, true);

    [Theory]
    [InlineData(PreferredResolution.Hd720p, 1280, 720, false, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced)]
    [InlineData(PreferredResolution.Fhd1080p, 1920, 1080, false, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced)]
    [InlineData(PreferredResolution.Hd720p, 1280, 720, true, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced)]
    [InlineData(PreferredResolution.Fhd1080p, 1920, 1080, false, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality)]
    [InlineData(PreferredResolution.Fhd1080p, 1920, 1080, false, PreferredFrameRate.Fps30, VideoQualityPreset.HighQuality)]
    public async Task SimulatedWan_MovingDesktop_LogsBothPeers(
        PreferredResolution resolution, int width, int height, bool checkIdleResume, PreferredFrameRate targetFps,
        VideoQualityPreset quality)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string outputRoot = Environment.GetEnvironmentVariable("REMOTEX_WAN_LOG_DIR") ?? Path.Combine(Path.GetTempPath(), "RemoteX_WanLab");
        string run = Path.Combine(outputRoot, $"{resolution}-{Guid.NewGuid():N}");
        output.WriteLine($"Host and viewer logs under {run}");
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var address = IPAddress.Parse(LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback());
        var fixtureClock = new FixtureClock();
        await using ServiceProvider hostServices = BuildNode(Path.Combine(run, "host"), fixtureClock);
        await using ServiceProvider viewerServices = BuildNode(Path.Combine(run, "viewer"), fixtureClock);
        await using var host = hostServices.GetRequiredService<StreamingSessionCoordinator>();
        await using var viewer = viewerServices.GetRequiredService<StreamingSessionCoordinator>();
        await using var link = new UdpTestLink(address);
        Guid id = Guid.NewGuid();
        DeviceId hostId = DeviceId.GenerateRandom();
        DeviceId viewerId = DeviceId.GenerateRandom();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var approval = new ConnectionApproval(id, hostId, now);
        var hostSession = new ConnectionSession(id, id, hostId, viewerId, ConnectionDirection.Incoming, approval, now, now.AddMinutes(10));
        var viewerSession = new ConnectionSession(id, id, viewerId, hostId, ConnectionDirection.Outgoing, approval, now, now.AddMinutes(10));
        await using var hostSignaling = new TestSignaling(id, (line) => link.RewriteCandidate(line, fromHost: true));
        await using var viewerSignaling = new TestSignaling(id, (line) => link.RewriteCandidate(line, fromHost: false));
        hostSignaling.Peer = viewerSignaling;
        viewerSignaling.Peer = hostSignaling;

        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decodedTimes = new ConcurrentQueue<(long Received, double? AgeMs)>();
        int decoded = 0;
        int unexpectedSize = 0;
        double phaseMaxGapMs = 0;
        long lastTick = 0;
        long capStartedTicks = 0;
        long firstFallbackTicks = 0;
        bool firstFallbackMatchesDesktop = false;
        viewer.RemoteFrameDecoded += (_, frame) =>
        {
            if (frame.Width != width || frame.Height != height)
                Interlocked.Increment(ref unexpectedSize);
            long received = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref lastTick, received);
            bool matchesDesktop = fixtureClock.TryRead(frame, out long captured) && captured <= received;
            decodedTimes.Enqueue((received, matchesDesktop ? Stopwatch.GetElapsedTime(captured, received).TotalMilliseconds : null));
            if (Interlocked.Read(ref capStartedTicks) > 0 && frame.Width < width &&
                Interlocked.CompareExchange(ref firstFallbackTicks, received, 0) == 0)
            {
                Volatile.Write(ref firstFallbackMatchesDesktop, matchesDesktop);
            }
            Interlocked.Increment(ref decoded);
            firstFrame.TrySetResult();
        };

        await viewer.StartViewerStreamingAsync(viewerSession, viewerSignaling, [], ct.Token);
        await host.StartHostStreamingAsync(hostSession, hostSignaling, Monitor, resolution, targetFps,
            quality, [], cancellationToken: ct.Token);
        await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(15), ct.Token);
        await Task.Delay(2500, ct.Token);
        Assert.Equal(width, viewer.LatestTelemetry!.Width);
        Assert.Equal(height, viewer.LatestTelemetry.Height);

        if (checkIdleResume)
        {
            fixtureClock.PauseCapture = true;
            await Task.Delay(8500, ct.Token);
            int beforeSingleUpdate = Volatile.Read(ref decoded);
            Assert.False(viewer.LatestTelemetry!.HasRtpJitter);
            fixtureClock.RequestCapture();
            await Task.Delay(1800, ct.Token);
            Assert.Equal(beforeSingleUpdate + 1, Volatile.Read(ref decoded));
            double jitter = viewer.LatestTelemetry!.JitterMs;
            output.WriteLine(FormattableString.Invariant($"RTP jitter after one update following idle: {jitter:F1} ms."));
            Assert.InRange(jitter, 0, 45);
            fixtureClock.PauseCapture = false;
            await Task.Delay(1300, ct.Token);
            Assert.True(Volatile.Read(ref decoded) > beforeSingleUpdate + 10);
            return;
        }

        if (targetFps == PreferredFrameRate.Fps60)
        {
            double decodedFps = await SampleAsync("high-quality", 10);
            Assert.Equal(width, viewer.LatestTelemetry!.Width);
            Assert.Equal(height, viewer.LatestTelemetry.Height);
            Assert.Equal(0, link.QueueDrops);
            Assert.Equal(0, viewer.LatestTelemetry.PacketGaps);
            Assert.True(decodedFps >= 45, $"1080p High Quality averaged {decodedFps:F1} decoded FPS.");
            return;
        }

        await SampleAsync("baseline", 6);
        Interlocked.Exchange(ref capStartedTicks, Stopwatch.GetTimestamp());
        output.WriteLine($"750 kbps cap applied at {DateTimeOffset.UtcNow:O}");
        link.Slow = true;
        double constrainedFps = await SampleAsync("constrained", 25);
        link.Slow = false;
        if (quality == VideoQualityPreset.HighQuality)
        {
            Assert.Equal(0, Volatile.Read(ref unexpectedSize));
            Assert.True(constrainedFps >= 2.0, $"1080p under the cap averaged {constrainedFps:F1} decoded FPS.");
            Assert.True(Stopwatch.GetElapsedTime(Interlocked.Read(ref lastTick)).TotalSeconds < 1.5);
            Assert.True(link.ShapedDatagrams > 0);
            return;
        }
        Assert.True(firstFallbackTicks > capStartedTicks, "Viewer must decode a lower-resolution frame under the cap.");
        Assert.True(Volatile.Read(ref firstFallbackMatchesDesktop), "The first fallback frame must contain the live desktop fixture.");
        TimeSpan fallbackTime = Stopwatch.GetElapsedTime(capStartedTicks, firstFallbackTicks);
        TimeSpan largestGap = TimeSpan.FromMilliseconds(phaseMaxGapMs);
        output.WriteLine(FormattableString.Invariant(
            $"First decoded fallback frame: {fallbackTime.TotalMilliseconds:F0} ms after cap."));
        Assert.True(fallbackTime <= TimeSpan.FromMilliseconds(2250), $"First fallback frame took {fallbackTime.TotalMilliseconds:F0} ms.");
        Assert.True(largestGap < TimeSpan.FromMilliseconds(500), $"Largest gap under the cap was {largestGap.TotalMilliseconds:F0} ms.");
        output.WriteLine($"750 kbps cap removed at {DateTimeOffset.UtcNow:O}");
        await SampleAsync("restored", 12);
        Assert.True(link.ForwardedVideo > 0, "Video must traverse the UDP relay.");
        Assert.True(link.ShapedDatagrams > 0, "Traffic must traverse the rate-limited direction.");
        Assert.Equal(WebRtcConnectionState.Connected, viewer.LatestTelemetry!.ConnectionState);

        async Task<double> SampleAsync(string phase, int seconds)
        {
            int initialFrames = Volatile.Read(ref decoded);
            long initialDrops = link.QueueDrops;

            decodedTimes.Clear();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < seconds; i++)
            {
                await Task.Delay(1000, ct.Token);
                StreamingTelemetrySnapshot h = host.LatestTelemetry!;
                StreamingTelemetrySnapshot v = viewer.LatestTelemetry!;
                output.WriteLine(FormattableString.Invariant(
                    $"{phase} {i + 1,2}s Host {h.Width}x{h.Height} cap/enc/send {h.CaptureFps:F1}/{h.EncoderFps:F1}/{h.RtpSendFps:F1} enc {h.EncodeMs:F1}ms kbps {h.EncoderTargetKbps}/{h.EncoderConfiguredKbps}/{h.BitrateKbps} | Viewer {v.Width}x{v.Height} RTP/dec {v.RtpReceiveFps:F1}/{v.DecoderFps:F1} kbps {v.BitrateKbps} control RTT {v.RoundTripTimeMs:F0}ms RTCP RTT(host) {h.RtcpRoundTripTimeMs:F1}ms RTCP jitter(viewer) {v.RtcpJitterMs:F1}ms gaps {v.PacketGaps} lost {v.PacketLossPercent:F1}% q {v.QueueDepth} drop {v.DecoderDropped} receive/decode {v.ReceiveToDecodeMs:F1}ms | Relay drops {link.QueueDrops}"));
            }
            long end = Stopwatch.GetTimestamp();
            var frames = decodedTimes.Where(frame => frame.Received >= start && frame.Received <= end).ToArray();
            long previous = start;
            long maxGap = 0;
            foreach (var frame in frames)
            {
                maxGap = Math.Max(maxGap, frame.Received - previous);
                previous = frame.Received;
            }
            phaseMaxGapMs = Math.Max(maxGap, end - previous) * 1000.0 / Stopwatch.Frequency;
            double[] ages = frames.Where(frame => frame.AgeMs.HasValue).Select(frame => frame.AgeMs!.Value).ToArray();
            Array.Sort(ages);
            if (ages.Length > 0)
            {
                output.WriteLine(FormattableString.Invariant(
                    $"{phase} capture-to-decoder p50 {ages[ages.Length / 2]:F0} ms, p95 {ages[(int)((ages.Length - 1) * 0.95)]:F0} ms, {ages.Length} identified frames."));
            }
            double decodedFps = (Volatile.Read(ref decoded) - initialFrames) / Stopwatch.GetElapsedTime(start).TotalSeconds;
            output.WriteLine(FormattableString.Invariant(
                $"{phase} average: {decodedFps:F1} decoded FPS; largest decoded-frame gap {phaseMaxGapMs:F0} ms; relay dropped {link.QueueDrops - initialDrops} datagrams."));
            return decodedFps;
        }
    }

    private static ServiceProvider BuildNode(string dir, FixtureClock clock)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRemoteXInfrastructure(o => o.DataDirectory = dir, enableFileLogging: true)
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXWebRtcModule();
        var fixture = new FixtureCapture(clock);
        services.AddSingleton<IScreenCaptureService>(fixture);
        services.AddSingleton<IMonitorProvider>(fixture);
        return services.BuildServiceProvider();
    }

    private sealed class FixtureCapture(FixtureClock clock) : IScreenCaptureService, IMonitorProvider
    {
        public string AdapterName => "Moving desktop fixture";
        public bool IsSupportedOnCurrentPlatform => true;
        public Task<IReadOnlyList<MonitorDescriptor>> GetMonitorsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MonitorDescriptor>>([Monitor]);
        public Task<IScreenCaptureSession> CreateSessionAsync(CaptureSessionOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<IScreenCaptureSession>(new FixtureSession(options.TargetFps, clock));
    }

    private sealed class FixtureSession(int fps, FixtureClock clock) : IScreenCaptureSession
    {
        private readonly CancellationTokenSource _stop = new();
        private Task? _worker;
        private long _frames;
        private long _start;
        public MonitorDescriptor Monitor => SimulatedWanStreamingTests.Monitor;
        public bool IsRunning => _worker is { IsCompleted: false };
        public CaptureMetrics Metrics => new(_frames / Math.Max(0.1, Stopwatch.GetElapsedTime(_start).TotalSeconds), _frames, 0, TimeSpan.Zero);
        public event EventHandler<ICapturedFrame>? FrameArrived;
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            _start = Stopwatch.GetTimestamp();
            _worker = Task.Run(() => RunAsync(_stop.Token), _stop.Token);
            return Task.CompletedTask;
        }

        private async Task RunAsync(CancellationToken ct)
        {
            byte[] buffer = new byte[Monitor.Width * Monitor.Height * 4];
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / fps));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!clock.ShouldCapture())
                {
                    continue;
                }
                long frame = Interlocked.Increment(ref _frames);
                Draw(buffer, (int)frame);
                long captureTicks = clock.Mark(buffer, (int)frame);
                FrameArrived?.Invoke(this, new FixtureFrame(buffer, captureTicks));
            }
        }

        // Deterministic desktop with a status bar, a scrolling high-detail document and an animated graph.
        private void Draw(byte[] buffer, int frame)
        {
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan());
            pixels.Fill(0xff20354d);
            for (int y = 0; y < Monitor.Height; y++)
            {
                Span<uint> row = pixels.Slice(y * Monitor.Width, Monitor.Width);
                if (y < 72 || y > 1010)
                {
                    row.Fill(0xff1c222e);
                    row.Slice(65, 245).Fill(0xff3f5781);
                }
                else if (y >= 145 && y < 925)
                {
                    row.Slice(125, 1000).Fill(0xffe1e5ee);
                    int pageY = y + frame * 6;
                    if (pageY % 24 >= 7 && pageY % 24 <= 12)
                    {
                        int line = pageY / 24;
                        for (int x = 166; x < 1080; x += 49)
                        {
                            int length = 13 + (line * 17 + x * 11) % 27;
                            row.Slice(x, length).Fill(0xff303c58);
                        }
                    }
                    row.Slice(1190, 590).Fill(0xff182941);
                    int graphX = (y * 2 + frame * 11) % 510;
                    row.Slice(1220 + graphX, 14).Fill(0xff67cb95);
                }
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await _stop.CancelAsync();
            if (_worker is not null)
            {
                try { await _worker; } catch (OperationCanceledException) { }
            }
        }
        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _stop.Dispose();
        }
    }

    // Both peers share the local monotonic clock. A small barcode survives downscaling
    // and lets the decoder callback identify the exact source frame despite drops.
    private sealed class FixtureClock
    {
        private const int FrameMask = 4095;
        private readonly long[] _captureTicks = new long[FrameMask + 1];
        private int _captureRequested;
        public volatile bool PauseCapture;

        public void RequestCapture() => Interlocked.Exchange(ref _captureRequested, 1);
        public bool ShouldCapture() => !PauseCapture || Interlocked.Exchange(ref _captureRequested, 0) == 1;

        public long Mark(byte[] buffer, int frame)
        {
            int frameId = frame & FrameMask;
            Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan());
            for (int bit = 0; bit < 14; bit++)
            {
                uint color = bit == 12 || (bit < 12 && (frameId & (1 << bit)) != 0) ? 0xffffffff : 0xff000000;
                for (int y = 16; y < 48; y++)
                {
                    pixels.Slice(y * Monitor.Width + 320 + bit * 30, 30).Fill(color);
                }
            }

            long now = Stopwatch.GetTimestamp();
            Volatile.Write(ref _captureTicks[frameId], now);
            return now;
        }

        public bool TryRead(ICapturedFrame frame, out long captureTicks)
        {
            ReadOnlySpan<byte> bytes = frame.PlaneData.Span;
            int y = 32 * frame.Height / Monitor.Height;
            int frameId = 0;
            for (int bit = 0; bit < 14; bit++)
            {
                int x = (335 + bit * 30) * frame.Width / Monitor.Width;
                bool white = bytes[y * frame.Stride + x * 4 + 1] >= 128;
                if ((bit == 12 && !white) || (bit == 13 && white))
                {
                    captureTicks = 0;
                    return false;
                }
                if (bit < 12 && white)
                {
                    frameId |= 1 << bit;
                }
            }

            captureTicks = Volatile.Read(ref _captureTicks[frameId]);
            return captureTicks > 0;
        }
    }

    private sealed class FixtureFrame(byte[] bytes, long timestamp) : ICapturedFrame
    {
        public int Width => Monitor.Width;
        public int Height => Monitor.Height;
        public int Stride => Width * 4;
        public FramePixelFormat PixelFormat => FramePixelFormat.Bgra32;
        public DateTimeOffset CapturedAtUtc { get; } = DateTimeOffset.UtcNow;
        public long CaptureTimestampTicks => timestamp;
        public ReadOnlyMemory<byte> PlaneData => bytes;
        public void Dispose() { }
    }

    private sealed class TestSignaling(Guid sessionId, Func<string, string?> rewrite) : ISignalingChannel
    {
        public TestSignaling Peer { get; set; } = null!;
        public Guid SessionId => sessionId;
        public event EventHandler<string>? OfferSdpReceived;
        public event EventHandler<string>? AnswerSdpReceived;
        public event EventHandler<IceCandidateInfo>? IceCandidateReceived;
        public event EventHandler<string>? RemoteDisconnected;
        public void ReplayPendingSignals() { }
        public Task SendOfferAsync(string sdp, CancellationToken ct = default)
        {
            Peer.OfferSdpReceived?.Invoke(Peer, RewriteSdp(sdp));
            return Task.CompletedTask;
        }
        public Task SendAnswerAsync(string sdp, CancellationToken ct = default)
        {
            Peer.AnswerSdpReceived?.Invoke(Peer, RewriteSdp(sdp));
            return Task.CompletedTask;
        }
        public Task SendIceCandidateAsync(IceCandidateInfo candidate, CancellationToken ct = default)
        {
            if (rewrite(candidate.Candidate) is { } changed)
            {
                Peer.IceCandidateReceived?.Invoke(Peer, candidate with { Candidate = changed });
            }
            return Task.CompletedTask;
        }
        public Task SendSessionEndAsync(string reason, CancellationToken ct = default)
        {
            Peer.RemoteDisconnected?.Invoke(Peer, reason);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private string RewriteSdp(string sdp) => string.Join("\r\n", sdp.Split("\r\n")
            .Select(line => line.StartsWith("a=candidate:", StringComparison.Ordinal) ? rewrite(line) : line)
            .Where(line => line is not null));
    }

    private sealed class UdpTestLink : IAsyncDisposable
    {
        private readonly IPAddress _address;
        private readonly UdpClient _hostSide;
        private readonly UdpClient _viewerSide;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task[] _loops;
        private IPEndPoint? _actualHost;
        private IPEndPoint? _actualViewer;
        private long _queueDrops;
        private long _forwardedVideo;
        private long _shapedDatagrams;
        private volatile bool _slow;
        public bool Slow { get => _slow; set => _slow = value; }
        public long QueueDrops => Interlocked.Read(ref _queueDrops);
        public long ForwardedVideo => Interlocked.Read(ref _forwardedVideo);
        public long ShapedDatagrams => Interlocked.Read(ref _shapedDatagrams);

        public UdpTestLink(IPAddress address)
        {
            _address = address;
            _hostSide = new UdpClient(new IPEndPoint(address, 0));
            _viewerSide = new UdpClient(new IPEndPoint(address, 0));
            _loops = [
                RunDirectionAsync(_viewerSide, _hostSide, () => Volatile.Read(ref _actualHost), () => Volatile.Read(ref _actualViewer), true),
                RunDirectionAsync(_hostSide, _viewerSide, () => Volatile.Read(ref _actualViewer), () => Volatile.Read(ref _actualHost), false)
            ];
        }

        public string? RewriteCandidate(string candidate, bool fromHost)
        {
            string[] parts = candidate.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 8 || parts[1] != "1" || !parts[2].Equals("udp", StringComparison.OrdinalIgnoreCase)
                || parts[4] != _address.ToString() || parts[7] != "host"
                || !int.TryParse(parts[5], CultureInfo.InvariantCulture, out int port))
            {
                return null;
            }
            var endpoint = new IPEndPoint(_address, port);
            if (fromHost)
            {
                Volatile.Write(ref _actualHost, endpoint);
            }
            else
            {
                Volatile.Write(ref _actualViewer, endpoint);
            }
            parts[5] = ((IPEndPoint)(fromHost ? _hostSide.Client.LocalEndPoint! : _viewerSide.Client.LocalEndPoint!)).Port
                .ToString(CultureInfo.InvariantCulture);
            return string.Join(' ', parts);
        }

        private async Task RunDirectionAsync(UdpClient ingress, UdpClient egress, Func<IPEndPoint?> source,
            Func<IPEndPoint?> destination, bool videoDirection)
        {
            var pending = Channel.CreateUnbounded<(byte[] Bytes, long Due)>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            CancellationToken ct = _stop.Token;
            Task send = SendAsync();
            long serviceUntil = 0;
            long lastDue = 0;
            var random = new Random(videoDirection ? 915 : 106);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    UdpReceiveResult packet = await ingress.ReceiveAsync(ct);
                    if (!packet.RemoteEndPoint.Equals(source()) || destination() is null)
                    {
                        continue;
                    }

                    long now = Stopwatch.GetTimestamp();
                    bool limited = _slow && videoDirection;
                    if (limited && serviceUntil - now > Stopwatch.Frequency * 150 / 1000)
                    {
                        Interlocked.Increment(ref _queueDrops);
                        continue;
                    }
                    if (limited)
                    {
                        Interlocked.Increment(ref _shapedDatagrams);
                    }
                    // The capped forward path charges IP/UDP overhead. The reverse path also gets propagation delay.
                    long busyTicks = limited ? ((packet.Buffer.Length + 28) * 8L * Stopwatch.Frequency) / 750_000 : 0;
                    serviceUntil = limited ? Math.Max(now, serviceUntil) + busyTicks : now;
                    int delayMs = _slow ? 45 + random.Next(0, 11) : 3;
                    long due = Math.Max(lastDue, serviceUntil + delayMs * Stopwatch.Frequency / 1000);
                    lastDue = due;
                    pending.Writer.TryWrite((packet.Buffer, due));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                pending.Writer.TryComplete();
                try { await send; } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }

            async Task SendAsync()
            {
                await foreach (var entry in pending.Reader.ReadAllAsync(ct))
                {
                    long delay = entry.Due - Stopwatch.GetTimestamp();
                    if (delay > 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delay / (double)Stopwatch.Frequency), ct);
                    }
                    if (destination() is { } endpoint)
                    {
                        await egress.SendAsync(entry.Bytes, endpoint, ct);
                        if (videoDirection && entry.Bytes.Length >= 12 && (entry.Bytes[0] & 0xc0) == 0x80 && (entry.Bytes[1] & 0x7f) == 96)
                        {
                            Interlocked.Increment(ref _forwardedVideo);
                        }
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await Task.WhenAll(_loops); }
            finally
            {
                _hostSide.Dispose();
                _viewerSide.Dispose();
                _stop.Dispose();
            }
        }
    }
}

