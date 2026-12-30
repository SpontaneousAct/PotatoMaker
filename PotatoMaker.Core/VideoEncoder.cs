using FFMpegCore;
using FFMpegCore.Enums;
using FFMpegCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace PotatoMaker.Core;

/// <summary>
/// Encodes video jobs with the configured FFmpeg encoder.
/// </summary>
public static class VideoEncoder
{
    public static bool CanCopyVideo(VideoInfo info, string? cropFilter) =>
        cropFilter is null && info.VideoCodec is "h264" or "hevc" or "av1" or "vp9" or "mpeg4";

    internal static Task ExportEditAsync(
        EncodeJob job,
        VideoInfo info,
        long inputSizeBytes,
        EncoderChoice encoder,
        ILogger logger,
        IProgress<EncodeProgress>? progress,
        CancellationToken ct)
    {
        FFmpegBinaries.EnsureConfigured();
        job = job with { AudioBitrateKbps = EditAudioRateKbps(job, info, inputSizeBytes) };
        return EncodeOutputWriter.WriteAsync([job], (staged, _, token) =>
            EncodeEditStagedAsync(staged, info, inputSizeBytes, encoder, logger, async (choice, copy, rate) =>
            {
                await BuildEditArguments(staged, info, choice, copy, rate)
                    .CancellableThrough(token)
                    .NotifyOnProgress(pct => progress?.Report(new EncodeProgress("[Edit]", (int)pct)), staged.TotalDuration)
                    .ProcessAsynchronously();
            }, token), ct);
    }

    internal static async Task EncodeEditStagedAsync(
        EncodeJob staged, VideoInfo info, long inputSizeBytes, EncoderChoice encoder, ILogger logger,
        Func<EncoderChoice, bool, int, Task> export, CancellationToken ct)
    {
        bool copy = CanCopyVideo(info, staged.VideoFilter);
        int maxRate = EditMaxRateKbps(staged, info, inputSizeBytes);
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogInformation("  Video     : {Mode}", copy ? "stream copy" :
                $"{(encoder == EncoderChoice.Nvenc ? "AV1 NVENC" : "H.264 CPU")}, rate target {maxRate} kbps");
            try
            {
                await export(encoder, copy, maxRate);
            }
            catch (FFMpegException) when (!copy && encoder == EncoderChoice.Nvenc && !ct.IsCancellationRequested)
            {
                logger.LogWarning("  Hardware encoding failed. Retrying with H.264 on the CPU.");
                encoder = EncoderChoice.SvtAv1;
                await export(encoder, false, maxRate);
            }

            // A stream copy can include preroll. Rate control also allows short bursts.
            // Check the completed MP4 before replacing any existing export. -fs would truncate the clip.
            if (copy && staged.SegmentSecs is null && info.AudioCodecs.All(CanCopyAudio))
                return;
            long outputBytes = new FileInfo(staged.OutputPath).Length;
            if (outputBytes < inputSizeBytes)
                return;
            if (attempt > 0)
                throw new InvalidOperationException("The edit could not be made smaller than the original. Select a shorter range or use compression.");

            logger.LogWarning("  Edit would not be smaller than the original. Retrying at a lower bitrate.");
            copy = false;
            maxRate = Math.Max(1, (int)(maxRate * EncodeSettings.EditRetryBitrateRatio * inputSizeBytes / outputBytes));
        }
    }

    private static bool CanCopyAudio(string codec) =>
        codec is "aac" or "mp3" or "alac" or "ac3" or "eac3" or "opus" or "flac";

    internal static int EditAudioRateKbps(EncodeJob job, VideoInfo info, long inputSizeBytes)
    {
        if (info.AudioCodecs.All(CanCopyAudio))
            return job.AudioBitrateKbps;

        // A fixed AAC bitrate can exceed the entire source rate on small WebM files.
        double totalKbps = inputSizeBytes * 8d / (1000 * info.Duration.TotalSeconds);
        double available = info.SourceVideoBitrateKbps is > 0 && info.SourceVideoBitrateKbps < totalKbps
            ? totalKbps - info.SourceVideoBitrateKbps.Value
            : totalKbps / 2;
        return (int)Math.Clamp(available / info.AudioCodecs.Length, 1, job.AudioBitrateKbps);
    }

    // This ceiling is independent of the upload budget, including for edits queued by older versions.
    internal static int EditMaxRateKbps(EncodeJob job, VideoInfo info, long inputSizeBytes)
    {
        double totalKbps = inputSizeBytes * 8d / (1000 * info.Duration.TotalSeconds);
        double videoKbps = info.SourceVideoBitrateKbps is > 0
            ? Math.Min(info.SourceVideoBitrateKbps.Value, totalKbps)
            : Math.Max(totalKbps / 2, totalKbps - info.AudioCodecs.Length * job.AudioBitrateKbps);
        var size = EncodePlanner.ResolveSourceFrameSizeForPlan(info.Width, info.Height, job.VideoFilter);
        double areaRatio = info.Width > 0 && info.Height > 0
            ? size.Width * (double)size.Height / (info.Width * (double)info.Height)
            : 1;
        return (int)Math.Clamp(videoKbps * areaRatio * EncodeSettings.EditVideoBitrateRatio, 1, int.MaxValue);
    }

    private static string? HardwareCrop(VideoInfo info, string? filter)
    {
        // CUVID crops in coded coordinates, before FFmpeg applies display rotation.
        if (info.VideoCodec != "av1" || info.PixelFormat != "yuv420p" || info.Rotation != 0 ||
            filter is null || CropDetector.ParseCropMatches(filter) is not [var crop] ||
            filter != $"crop={crop.Width}:{crop.Height}:{crop.X}:{crop.Y}")
            return null;

        int bottom = info.Height - crop.Height - crop.Y;
        int right = info.Width - crop.Width - crop.X;
        return bottom < 0 || right < 0 ? null : $"{crop.Y}x{bottom}x{crop.X}x{right}";
    }

    internal static FFMpegArgumentProcessor BuildEditArguments(
        EncodeJob job, VideoInfo info, EncoderChoice encoder, bool copy, int maxRate)
    {
        bool nvenc = !copy && encoder == EncoderChoice.Nvenc;
        string? hardwareCrop = nvenc ? HardwareCrop(info, job.VideoFilter) : null;
        return FFMpegArguments
            .FromFileInput(job.InputPath, false, o =>
            {
                if (hardwareCrop is not null)
                    o.WithCustomArgument($"-hwaccel cuda -hwaccel_output_format cuda -c:v av1_cuvid -crop {hardwareCrop}");
                // FFMpegCore's TimeSpan helpers truncate to milliseconds, sometimes moving a cut by a frame.
                if (job.StartOffsetSecs > 0)
                    o.WithCustomArgument(FormattableString.Invariant($"-ss {job.StartOffsetSecs:0.######}"));
            })
            .OutputToFile(job.OutputPath, overwrite: true, o =>
            {
                // Discard audio preroll only on re-encode. Output seeking on a video copy drops its initial keyframe.
                if (!copy && job.StartOffsetSecs > 0)
                    o.WithCustomArgument("-ss 0");
                if (job.SegmentSecs is double duration)
                    o.WithCustomArgument(FormattableString.Invariant($"-t {duration:0.######}"));

                o.WithCustomArgument("-map 0:V:0 -map 0:a? -abort_on empty_output_stream");
                if (copy)
                    o.WithVideoCodec("copy");
                else
                {
                    if (nvenc)
                        o.WithVideoCodec("av1_nvenc").WithCustomArgument("-preset p3 -rc vbr -cq 20 -b:v 0");
                    else
                        o.WithVideoCodec("libx264").WithCustomArgument("-preset veryfast -crf 18");

                    o.WithCustomArgument($"-maxrate {maxRate}k -bufsize {maxRate}k -fps_mode passthrough -enc_time_base:v demux");
                    if (job.VideoFilter is not null && hardwareCrop is null)
                        o.WithCustomArgument($"-vf {job.VideoFilter}");
                }

                o.WithAudioCodec("copy");
                for (int i = 0; i < info.AudioCodecs.Length; i++)
                {
                    if (!CanCopyAudio(info.AudioCodecs[i]))
                        o.WithCustomArgument($"-c:a:{i} aac -b:a:{i} {job.AudioBitrateKbps}k");
                }

                o.ForceFormat("mp4").WithFastStart();
            });
    }

    public static Task EncodeAsync(
        EncodeJob job,
        EncoderChoice encoder,
        int svtAv1Preset,
        ILogger logger,
        IProgress<EncodeProgress>? progress = null,
        string label = "",
        CancellationToken ct = default)
        => EncodeOutputWriter.WriteAsync(
            [job],
            (stagedJob, _, token) => EncodeStagedAsync(stagedJob, encoder, svtAv1Preset, logger, progress, label, token),
            ct);

    internal static async Task EncodeStagedAsync(
        EncodeJob job,
        EncoderChoice encoder,
        int svtAv1Preset,
        ILogger logger,
        IProgress<EncodeProgress>? progress = null,
        string label = "",
        CancellationToken ct = default)
    {
        FFmpegBinaries.EnsureConfigured();
        int normalizedSvtAv1Preset = EncodeSettings.NormalizeSvtAv1Preset(svtAv1Preset);

        switch (encoder)
        {
            case EncoderChoice.SvtAv1:
                logger.LogInformation("  Encoder: libsvtav1 (CPU two-pass, preset {Preset})", normalizedSvtAv1Preset);
                await EncodeSvtAv1TwoPassAsync(job, normalizedSvtAv1Preset, logger, progress, label, ct);
                logger.LogInformation(PipelineEvents.Success, "  [ok] libsvtav1 encode complete.");
                return;
            case EncoderChoice.Nvenc:
                logger.LogInformation("  Encoder: av1_nvenc (GPU)");
                await EncodeNvencAsync(job, logger, progress, label, ct);
                logger.LogInformation(PipelineEvents.Success, "  [ok] NVENC AV1 encode complete.");
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(encoder), encoder, "Unknown encoder choice.");
        }
    }

    private static async Task EncodeNvencAsync(
        EncodeJob job,
        ILogger logger,
        IProgress<EncodeProgress>? progress,
        string label,
        CancellationToken ct)
    {
        TimeSpan progressDuration = job.SegmentSecs.HasValue
            ? TimeSpan.FromSeconds(job.SegmentSecs.Value)
            : job.TotalDuration;

        try
        {
            await FFMpegArguments
                .FromFileInput(job.InputPath, false, o =>
                {
                    if (job.StartOffsetSecs > 0)
                        o.Seek(TimeSpan.FromSeconds(job.StartOffsetSecs));
                })
                .OutputToFile(job.OutputPath, overwrite: true, o =>
                {
                    o.WithVideoCodec("av1_nvenc")
                     .WithVideoBitrate(job.VideoBitrateKbps)
                     .WithAudioCodec("aac")
                     .WithAudioBitrate(job.AudioBitrateKbps)
                     .WithCustomArgument("-rc vbr")
                     .WithCustomArgument($"-maxrate {job.VideoBitrateKbps}k")
                     .WithCustomArgument($"-bufsize {job.VideoBitrateKbps * 2}k")
                     .WithCustomArgument("-preset p5")
                     .ForceFormat("mp4")
                     .WithFastStart();

                    if (job.VideoFilter is not null)
                        o.WithCustomArgument($"-vf {job.VideoFilter}");
                    if (job.SegmentSecs.HasValue)
                        o.WithDuration(TimeSpan.FromSeconds(job.SegmentSecs.Value));
                })
                .CancellableThrough(ct)
                .NotifyOnProgress(pct =>
                {
                    progress?.Report(new EncodeProgress($"  {label}[NVENC]", (int)pct));
                }, progressDuration)
                .ProcessAsynchronously();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(job.OutputPath);
            throw;
        }
    }

    private static async Task EncodeSvtAv1TwoPassAsync(
        EncodeJob job,
        int svtAv1Preset,
        ILogger logger,
        IProgress<EncodeProgress>? progress,
        string label,
        CancellationToken ct)
    {
        string statsBase = Path.Combine(Path.GetTempPath(), $"pm_{Guid.NewGuid():N}");
        string statsArg = statsBase.Replace("\\", "/", StringComparison.Ordinal);
        string statsDir = Path.GetDirectoryName(statsBase) ?? Path.GetTempPath();
        string statsName = Path.GetFileName(statsBase);

        TimeSpan progressDuration = job.SegmentSecs.HasValue
            ? TimeSpan.FromSeconds(job.SegmentSecs.Value)
            : job.TotalDuration;

        try
        {
            logger.LogInformation("  {Label}[Pass 1/2] analyzing...", label);

            await FFMpegArguments
                .FromFileInput(job.InputPath, false, o =>
                {
                    if (job.StartOffsetSecs > 0)
                        o.Seek(TimeSpan.FromSeconds(job.StartOffsetSecs));
                })
                .OutputToFile("NUL", overwrite: true, o =>
                {
                    o.WithVideoCodec("libsvtav1")
                     .WithVideoBitrate(job.VideoBitrateKbps)
                     .WithCustomArgument($"-preset {svtAv1Preset}")
                     .WithCustomArgument("-pass 1")
                     .WithCustomArgument($"-passlogfile \"{statsArg}\"")
                     .DisableChannel(Channel.Audio)
                     .ForceFormat("null");

                    if (job.VideoFilter is not null)
                        o.WithCustomArgument($"-vf {job.VideoFilter}");
                    if (job.SegmentSecs.HasValue)
                        o.WithDuration(TimeSpan.FromSeconds(job.SegmentSecs.Value));
                })
                .CancellableThrough(ct)
                .NotifyOnProgress(pct =>
                {
                    progress?.Report(new EncodeProgress($"  {label}[Pass 1/2] Analyzing", (int)pct));
                }, progressDuration)
                .ProcessAsynchronously();

            logger.LogInformation(PipelineEvents.Success, "  {Label}[Pass 1/2] done.", label);
            logger.LogInformation("  {Label}[Pass 2/2] encoding...", label);

            await FFMpegArguments
                .FromFileInput(job.InputPath, false, o =>
                {
                    if (job.StartOffsetSecs > 0)
                        o.Seek(TimeSpan.FromSeconds(job.StartOffsetSecs));
                })
                .OutputToFile(job.OutputPath, overwrite: true, o =>
                {
                    o.WithVideoCodec("libsvtav1")
                     .WithVideoBitrate(job.VideoBitrateKbps)
                     .WithCustomArgument($"-preset {svtAv1Preset}")
                     .WithCustomArgument("-pass 2")
                     .WithCustomArgument($"-passlogfile \"{statsArg}\"")
                     .WithAudioCodec("aac")
                     .WithAudioBitrate(job.AudioBitrateKbps)
                     .ForceFormat("mp4")
                     .WithFastStart();

                    if (job.VideoFilter is not null)
                        o.WithCustomArgument($"-vf {job.VideoFilter}");
                    if (job.SegmentSecs.HasValue)
                        o.WithDuration(TimeSpan.FromSeconds(job.SegmentSecs.Value));
                })
                .CancellableThrough(ct)
                .NotifyOnProgress(pct =>
                {
                    progress?.Report(new EncodeProgress($"  {label}[Pass 2/2] Encoding", (int)pct));
                }, progressDuration)
                .ProcessAsynchronously();

            logger.LogInformation(PipelineEvents.Success, "  {Label}[Pass 2/2] done.", label);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(job.OutputPath);
            throw;
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(statsDir, $"{statsName}*"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                }
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
