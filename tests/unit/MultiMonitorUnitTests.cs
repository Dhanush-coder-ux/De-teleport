using RemoteX.Contracts.Engines;
using RemoteX.Input.Coordinates;
using RemoteX.Input.Protocol;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class MultiMonitorUnitTests
{
    [Fact]
    public void RemoteInputProtocol_MonitorSyncSelectAndRequest_RoundTripsAndRejectsStale()
    {
        Guid sid = Guid.NewGuid();
        Guid wrongSid = Guid.NewGuid();
        var validator = new RemoteInputSessionValidator(sid);

        IReadOnlyList<MonitorDescriptor> monitors =
        [
            new(@"\\.\DISPLAY1", "Primary 1080p", 1920, 1080, 0, 0, true, 1.25),
            new(@"\\.\DISPLAY2", "Side 1440p", 2560, 1440, 1920, -180, false, 1.0)
        ];

        byte[] syncPkt = RemoteInputProtocol.EncodeMonitorSync(sid, 1, monitors, @"\\.\DISPLAY2");
        Assert.True(RemoteInputProtocol.TryDecode(syncPkt, out RemoteInputEnvelope? syncEnv, out InputRejectionReason syncErr));
        Assert.NotNull(syncEnv);
        Assert.Equal(InputRejectionReason.None, syncErr);
        Assert.Equal(InputRejectionReason.None, validator.Validate(syncEnv!));
        Assert.Equal(@"\\.\DISPLAY2", syncEnv.ActiveMonitorId);
        Assert.Equal(2, syncEnv.Monitors!.Count);
        Assert.Equal(-180, syncEnv.Monitors[1].Top);

        // SelectMonitor round-trip
        byte[] selPkt = RemoteInputProtocol.EncodeControlSignal(RemoteInputMessageType.SelectMonitor, sid, 2, @"\\.\DISPLAY1");
        Assert.True(RemoteInputProtocol.TryDecode(selPkt, out RemoteInputEnvelope? selEnv, out _));
        Assert.Equal(RemoteInputMessageType.SelectMonitor, selEnv!.Type);
        Assert.Equal(@"\\.\DISPLAY1", selEnv.TextPayload);
        Assert.Equal(InputRejectionReason.None, validator.Validate(selEnv));

        // RequestMonitorSync round-trip
        byte[] reqPkt = RemoteInputProtocol.EncodeControlSignal(RemoteInputMessageType.RequestMonitorSync, sid, 3, "Refresh");
        Assert.True(RemoteInputProtocol.TryDecode(reqPkt, out RemoteInputEnvelope? reqEnv, out _));
        Assert.Equal(RemoteInputMessageType.RequestMonitorSync, reqEnv!.Type);
        Assert.Equal(InputRejectionReason.None, validator.Validate(reqEnv));

        // Stale replay rejected
        Assert.Equal(InputRejectionReason.StaleOrDuplicateSequence, validator.Validate(selEnv));

        // Wrong session rejected
        byte[] wrongPkt = RemoteInputProtocol.EncodeControlSignal(RemoteInputMessageType.SelectMonitor, wrongSid, 4, @"\\.\DISPLAY2");
        Assert.True(RemoteInputProtocol.TryDecode(wrongPkt, out RemoteInputEnvelope? wrongEnv, out _));
        Assert.Equal(InputRejectionReason.WrongSession, validator.Validate(wrongEnv!));
    }

    [Fact]
    public void DisplayCoordinateMapper_MultiMonitorNegativeAndMixedRes_MapsCorrectly()
    {
        IReadOnlyList<MonitorDescriptor> layout =
        [
            new("LEFT", "Left Vertical", 1080, 1920, -1080, -200, false, 1.0),
            new("PRIMARY", "Center 4K", 3840, 2160, 0, 0, true, 1.5),
            new("RIGHT", "Right 720p", 1280, 720, 3840, 300, false, 1.0)
        ];

        VirtualDesktopBounds bounds = DisplayCoordinateMapper.ComputeVirtualDesktopBounds(layout);
        Assert.Equal(-1080, bounds.Left);
        Assert.Equal(-200, bounds.Top);
        Assert.Equal(3840 + 1280 - (-1080), bounds.Width);
        Assert.Equal(2160 - (-200), bounds.Height);

        MonitorDescriptor left = DisplayCoordinateMapper.ResolveTargetMonitor("LEFT", layout, layout[1]);
        HostPixelPoint leftCenter = DisplayCoordinateMapper.MapNormalizedToHostPixel(0.5, 0.5, left, bounds);
        Assert.InRange(leftCenter.X, -542, -538);
        Assert.InRange(leftCenter.Y, 758, 762);

        MonitorDescriptor right = DisplayCoordinateMapper.ResolveTargetMonitor("RIGHT", layout, layout[1]);
        HostPixelPoint rightCenter = DisplayCoordinateMapper.MapNormalizedToHostPixel(0.5, 0.5, right, bounds);
        Assert.InRange(rightCenter.X, 4478, 4482);
        Assert.InRange(rightCenter.Y, 658, 662);
    }
}
