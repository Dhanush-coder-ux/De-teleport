using Xunit;

namespace RemoteX.IntegrationTests;

/// <summary>
/// Serializes integration test classes that acquire live Windows Graphics Capture sessions,
/// NVENC/Media Foundation hardware encoders, or live WebRTC peers so GPU encoder limits are never exhausted.
/// </summary>
[CollectionDefinition("WebRtcLiveStreaming", DisableParallelization = true)]
public sealed class WebRtcLiveStreamingCollection
{
}
