using Microsoft.Extensions.Logging;

namespace PotatoMaker.Core;

/// <summary>
/// Orchestrates encoding using precomputed strategy analysis.
/// Probing and strategy analysis are caller responsibilities.
/// </summary>
public class ProcessingPipeline
{
    private readonly string _inputPath;
    private readonly string _outputDir;
    private readonly string _outputBase;
    private readonly EncodeSettings _settings;
    private readonly VideoInfo _info;
    private readonly ILogger<ProcessingPipeline> _logger;
    private readonly IProgress<EncodeProgress>? _progress;
    private readonly VideoClipRange? _clipRange;

    public ProcessingPipeline(
        string inputPath, VideoInfo info, EncodeSettings settings,
        ILogger<ProcessingPipeline> logger, IProgress<EncodeProgress>? progress = null, string? outputDirectory = null,
        VideoClipRange? clipRange = null)
    {
        string fullInputPath = Path.GetFullPath(inputPath);
        InputMediaSupport.ThrowIfInvalidPath(fullInputPath);

        _inputPath = fullInputPath;
        _outputDir = string.IsNullOrWhiteSpace(outputDirectory)
            ? Path.GetDirectoryName(fullInputPath) ?? "."
            : Path.GetFullPath(outputDirectory);
        _outputBase = Path.GetFileNameWithoutExtension(fullInputPath);
        _info = info;
        _settings = settings;
        _logger = logger;
        _progress = progress;
        VideoClipRange? normalizedClipRange = clipRange?.Normalize(info.Duration);
        _clipRange = normalizedClipRange is { } range && !range.CoversFullDuration(info.Duration)
            ? range
            : null;
    }

    public async Task<ProcessingPipelineResult> RunAsync(StrategyAnalysis analysis, CancellationToken ct = default)
    {
        Directory.CreateDirectory(_outputDir);
        string ffmpegVersionSummary = await FFmpegBinaries.GetVersionSummaryAsync(ct);

        VideoClipRange effectiveRange = _clipRange ?? VideoClipRange.Full(_info.Duration);
        TimeSpan selectedDuration = effectiveRange.Duration;
        if (selectedDuration <= TimeSpan.Zero)
            throw new InvalidOperationException(EncodePlanner.InvalidDurationMessage);

        double durationSecs = selectedDuration.TotalSeconds;
        long inputSizeBytes = new FileInfo(_inputPath).Length;
        int origWidth = _info.Width;
        int origHeight = _info.Height;

        string durationFmt = selectedDuration.TotalHours >= 1
            ? selectedDuration.ToString(@"h\:mm\:ss\.f")
            : selectedDuration.ToString(@"m\:ss\.f");

        _logger.LogInformation("  Input     : {FileName}", Path.GetFileName(_inputPath));
        _logger.LogInformation("  Duration  : {Duration}  ({Seconds:F1}s)", durationFmt, durationSecs);
        if (_clipRange is not null)
        {
            _logger.LogInformation(
                "  Selection : {Start} -> {End}",
                FormatTime(effectiveRange.Start),
                FormatTime(effectiveRange.End));
        }
        _logger.LogInformation("  Size      : {Size:F1} MB", inputSizeBytes / 1_048_576.0);
        _logger.LogInformation("  Resolution: {Width}x{Height}  ({Aspect})", origWidth, origHeight, CropDetector.AspectLabel(origWidth, origHeight));
        _logger.LogInformation("  FFmpeg    : {Version}", ffmpegVersionSummary);
        _logger.LogInformation("");

        string pipelineInputPath = Path.GetFullPath(_inputPath);
        if (!string.Equals(analysis.InputPath, pipelineInputPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Strategy analysis input path does not match pipeline input path.");

        _logger.LogInformation("--- Crop Detection ----------------------------------");
        string? cropFilter = analysis.CropFilter;
        _logger.LogInformation("  Crop filter : {CropFilter}", cropFilter ?? "none");
        _logger.LogInformation("");

        _logger.LogInformation("--- Determining Encoding Strategy -------------------------------");
        var encodePlan = analysis.Plan;

        if (_settings.CropAndTrimOnly)
        {
            _logger.LogInformation("  Crop and trim only, one MP4 at {Resolution}.", encodePlan.ResolutionLabel);
            return await RunSingleAsync(0, analysis.CropFilter, effectiveRange, inputSizeBytes, ct);
        }

        if (encodePlan.VideoBitrateKbps is not int videoBitrateKbps)
            throw new InvalidOperationException("Compression requires a bitrate target.");

        _logger.LogInformation(
            "  Upload limit  : {UploadLimit} MB  (encode budget: {Budget} MB; safety threshold: {Target} MB)",
            _settings.OutputSizeLimitMb,
            _settings.EffectiveTargetMb,
            _settings.TargetSizeMb);
        _logger.LogInformation("  Audio reserve : {Audio} kbps", _settings.AudioBitrateKbps);
        _logger.LogInformation("  Resolution    : {Resolution}", encodePlan.ResolutionLabel);
        _logger.LogInformation(
            "  Bitrate       : {Bitrate} kbps{Suffix}",
            encodePlan.VideoBitrateKbps,
            encodePlan.IsBitrateCappedToSource ? "  (capped to source video bitrate)" : string.Empty);
        _logger.LogInformation("  Files         : {Parts}", encodePlan.Parts);

        if (encodePlan.VideoBitrateKbps < _settings.MinVideoBitrateKbps)
        {
            _logger.LogWarning("  Video bitrate : {Bitrate} kbps - below preferred minimum {Min} kbps to stay within size target", encodePlan.VideoBitrateKbps, _settings.MinVideoBitrateKbps);
            _logger.LogWarning("  Warning: clip is very long - output quality will be poor.");
        }
        else
        {
            string suffix = encodePlan.Parts > 1 ? "  (per part)" : "";
            _logger.LogInformation(PipelineEvents.Emphasis, "  Video bitrate : {Bitrate} kbps{Suffix}", encodePlan.VideoBitrateKbps, suffix);
        }

        _logger.LogWarning("  Resolution    : {Resolution}", encodePlan.ResolutionLabel);
        _logger.LogInformation("");

        string? videoFilter = analysis.VideoFilter;

        if (encodePlan.Parts == 1)
        {
            return await RunSingleAsync(videoBitrateKbps, videoFilter, effectiveRange, inputSizeBytes, ct);
        }
        else
        {
            return await RunSplitAsync(videoBitrateKbps, videoFilter, encodePlan.Parts, effectiveRange, ct);
        }
    }

    private async Task<ProcessingPipelineResult> RunSingleAsync(
        int videoBitrateKbps, string? videoFilter, VideoClipRange effectiveRange, long inputSizeBytes, CancellationToken ct)
    {
        _logger.LogInformation("--- Encoding ----------------------------------------");
        string outputPath = OutputFileNameBuilder.BuildOutputPath(
            _outputDir,
            _outputBase,
            _settings,
            clipRange: _clipRange is null ? null : effectiveRange,
            cropFilter: videoFilter);

        var job = new EncodeJob(
            InputPath: _inputPath,
            OutputPath: outputPath,
            TotalDuration: effectiveRange.Duration,
            VideoBitrateKbps: videoBitrateKbps,
            AudioBitrateKbps: _settings.AudioBitrateKbps,
            VideoFilter: videoFilter,
            StartOffsetSecs: effectiveRange.Start.TotalSeconds,
            SegmentSecs: _clipRange is null ? null : effectiveRange.Duration.TotalSeconds
        );

        if (_settings.CropAndTrimOnly)
            await VideoEncoder.ExportEditAsync(job, _info, inputSizeBytes, _settings.Encoder, _logger, _progress, ct);
        else
            await VideoEncoder.EncodeAsync(job, _settings.Encoder, _settings.SvtAv1Preset, _logger, _progress, ct: ct);
        var result = BuildResult([job.OutputPath]);
        PrintSummary(result.OutputPaths);
        return result;
    }

    private async Task<ProcessingPipelineResult> RunSplitAsync(int videoBitrateKbps, string? videoFilter, int parts, VideoClipRange effectiveRange, CancellationToken ct)
    {
        double totalSecs = effectiveRange.Duration.TotalSeconds;
        double segSecs = totalSecs / parts;

        _logger.LogInformation("--- Split Plan --------------------------------------");
        _logger.LogWarning("  Bitrate too low for single file at full duration.");
        _logger.LogWarning("  Splitting into {Parts} parts - {SegSecs:F1}s each  ({Bitrate} kbps per part)", parts, segSecs, videoBitrateKbps);
        _logger.LogInformation("");

        var jobs = new List<EncodeJob>();
        for (int i = 0; i < parts; i++)
        {
            string outputPath = OutputFileNameBuilder.BuildOutputPath(
                _outputDir,
                _outputBase,
                _settings,
                i + 1,
                _clipRange is null ? null : effectiveRange);

            jobs.Add(new EncodeJob(
                InputPath: _inputPath,
                OutputPath: outputPath,
                TotalDuration: TimeSpan.FromSeconds(segSecs),
                VideoBitrateKbps: videoBitrateKbps,
                AudioBitrateKbps: _settings.AudioBitrateKbps,
                VideoFilter: videoFilter,
                StartOffsetSecs: effectiveRange.Start.TotalSeconds + (i * segSecs),
                SegmentSecs: segSecs));
        }

        await EncodeOutputWriter.WriteAsync(jobs, (job, index, token) =>
        {
            _logger.LogInformation("--- Part {Part}/{Total} ------------------------------------------", index + 1, parts);
            return VideoEncoder.EncodeStagedAsync(job, _settings.Encoder, _settings.SvtAv1Preset,
                _logger, _progress, label: $"[{index + 1}/{parts}] ", ct: token);
        }, ct);

        var result = BuildResult(jobs.Select(job => job.OutputPath));
        PrintSummary(result.OutputPaths);
        return result;
    }

    private static string FormatTime(TimeSpan value) =>
        value.TotalHours >= 1
            ? value.ToString(@"h\:mm\:ss\.f")
            : value.ToString(@"m\:ss\.f");

    private static ProcessingPipelineResult BuildResult(IEnumerable<string> outputPaths)
    {
        string[] existingPaths = outputPaths
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        long totalOutputBytes = existingPaths
            .Select(path => new FileInfo(path).Length)
            .Sum();

        return new ProcessingPipelineResult(existingPaths, totalOutputBytes);
    }

    private void PrintSummary(IEnumerable<string> outputPaths)
    {
        _logger.LogInformation("");
        _logger.LogInformation("--- Output ------------------------------------------");
        foreach (string path in outputPaths)
        {
            if (!File.Exists(path)) continue;
            double outMb = new FileInfo(path).Length / 1_048_576.0;
            bool fits = _settings.CropAndTrimOnly || outMb <= _settings.TargetSizeMb;
            if (fits)
                _logger.LogInformation(PipelineEvents.Success, "  {File}  -  {Size:F2} MB  OK", Path.GetFileName(path), outMb);
            else
                _logger.LogWarning("  {File}  -  {Size:F2} MB  over safety target", Path.GetFileName(path), outMb);
        }

        _logger.LogInformation("");
    }

}
