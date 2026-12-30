using FFMpegCore;

namespace PotatoMaker.Core;

/// <summary>
/// Lightweight probe result exposing only the metadata front-ends need.
/// Width and height describe the frame after FFmpeg's automatic rotation.
/// </summary>
public record VideoInfo(
    TimeSpan Duration,
    int      Width,
    int      Height,
    double   FrameRate,
    int?     SourceVideoBitrateKbps = null)
{
    public string? VideoCodec { get; init; }

    public string? PixelFormat { get; init; }

    public int Rotation { get; init; }

    public string[] AudioCodecs { get; init; } = [];

    /// <summary>
    /// Runs FFProbe on <paramref name="path"/> and returns a <see cref="VideoInfo"/>.
    /// </summary>
    public static async Task<VideoInfo> ProbeAsync(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(path);
        InputMediaSupport.ThrowIfInvalidPath(fullPath);
        FFmpegBinaries.EnsureConfigured();

        var analysis = await FFProbe.AnalyseAsync(fullPath);
        return FromProbeResult(analysis.Duration, analysis.PrimaryVideoStream) with
        {
            AudioCodecs = analysis.AudioStreams.Select(stream => stream.CodecName).ToArray()
        };
    }

    internal static VideoInfo FromProbeResult(TimeSpan duration, VideoStream? video)
    {
        int width = video?.Width ?? 0;
        int height = video?.Height ?? 0;
        int rotation = (video?.Rotation ?? 0) % 360;
        if (rotation is 90 or -90 or 270 or -270)
            (width, height) = (height, width);

        return new VideoInfo(
            duration,
            width,
            height,
            video?.FrameRate ?? 0,
            ParseBitrateKbps(video?.BitRate))
        {
            VideoCodec = video?.CodecName,
            PixelFormat = video?.PixelFormat,
            Rotation = rotation
        };
    }

    private static int? ParseBitrateKbps(long? bitRate)
    {
        if (bitRate is not > 0)
            return null;

        return (int)Math.Max(1, Math.Round(bitRate.Value / 1000d, MidpointRounding.AwayFromZero));
    }
}
