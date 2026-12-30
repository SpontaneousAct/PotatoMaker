using System.Globalization;
using Microsoft.Extensions.Logging;
using PotatoMaker.Cli;
using PotatoMaker.Core;

class Program
{
    static async Task<int> Main(string[] args)
    {
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(new PipelineConsoleLoggerProvider());
        });

        var logger   = loggerFactory.CreateLogger<ProcessingPipeline>();
        var progress = new ConsoleProgressHandler();

        if (!TryParseArguments(args, out CliOptions options, out string? argumentError))
        {
            logger.LogError("Error: {Message}", argumentError);
            PrintUsage();
            return 1;
        }

        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        FfmpegRuntimeValidationResult runtime = await FfmpegRuntimeLocator.FindAndConfigureAsync();
        if (!runtime.IsValid)
        {
            logger.LogError("A compatible FFmpeg installation is required: {Message}", runtime.Message);
            logger.LogError("Install a full GPL FFmpeg build on PATH, set POTATOMAKER_FFMPEG_DIR, or run the PotatoMaker desktop app to download one.");
            return 2;
        }

        logger.LogInformation("{Message}", runtime.Message);

        string ffmpegVersionSummary = await FFmpegBinaries.GetVersionSummaryAsync();
        logger.LogInformation("FFmpeg runtime: {Version}", ffmpegVersionSummary);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.WriteLine("+------------------------------------------+");
        Console.WriteLine("|          PotatoMaker  v0.1               |");
        Console.WriteLine("+------------------------------------------+");
        Console.WriteLine();

        EncodeSettings settings = new EncodeSettings
        {
            Encoder = options.UseCpu ? EncoderChoice.SvtAv1 : EncoderChoice.Nvenc,
            CropAndTrimOnly = options.CropAndTrimOnly
        }.WithOutputSizeLimit(options.OutputSizeLimitMb);

        string inputPath = Path.GetFullPath(options.InputPath!);
        if (!InputMediaSupport.TryValidatePath(inputPath, out string validationError))
        {
            logger.LogError("Error: {Message}", validationError);
            return 1;
        }

        if (!options.CropAndTrimOnly && !options.UseCpu)
        {
            logger.LogInformation("Checking AV1 NVENC support...");
            bool nvencSupported = await Av1NvencSupportProbe.IsSupportedAsync(cts.Token);
            if (!nvencSupported)
            {
                logger.LogError("AV1 NVENC is not available on this machine. Re-run with --cpu to use the libsvtav1 CPU encoder.");
                return 1;
            }

            logger.LogInformation(PipelineEvents.Success, "AV1 NVENC is available.");
        }

        try
        {
            logger.LogInformation("Probing file...");
            var info = await VideoInfo.ProbeAsync(inputPath, cts.Token);
            logger.LogInformation(PipelineEvents.Success, "Probe complete.");

            VideoClipRange? clipRange = null;
            StrategyAnalysis analysis;
            if (options.CropAndTrimOnly)
            {
                var range = new VideoClipRange(options.Start ?? TimeSpan.Zero, options.End ?? info.Duration);
                if (range.End > info.Duration || range.Duration <= TimeSpan.Zero)
                {
                    logger.LogError("Start must precede end, and both must be within the video duration of {Duration} seconds.", info.Duration.TotalSeconds);
                    return 1;
                }

                string? crop = null;
                if (options.Aspect is { } aspect)
                {
                    crop = EncodePlanner.BuildCenteredCropFilterForAspectRatio(info.Width, info.Height, aspect.Width, aspect.Height);
                    if (crop is null && (long)info.Width * aspect.Height != (long)info.Height * aspect.Width)
                    {
                        logger.LogError("The requested aspect ratio does not fit the source video.");
                        return 1;
                    }
                }

                if (!options.UseCpu && !VideoEncoder.CanCopyVideo(info, crop))
                {
                    logger.LogInformation("Checking AV1 NVENC support...");
                    if (!await Av1NvencSupportProbe.IsSupportedAsync(cts.Token))
                    {
                        logger.LogInformation("AV1 NVENC is unavailable. Using H.264 on the CPU for this edit.");
                        settings = settings with { Encoder = EncoderChoice.SvtAv1 };
                    }
                }

                clipRange = range;
                analysis = StrategyAnalyzer.BuildAnalysis(inputPath, info, settings, crop, clipRange);
            }
            else
            {
                logger.LogInformation("Analyzing crop + strategy...");
                analysis = await StrategyAnalyzer.AnalyzeAsync(inputPath, info, settings, logger, ct: cts.Token);
            }
            logger.LogInformation(PipelineEvents.Success, "Strategy ready.");

            var pipeline = new ProcessingPipeline(inputPath, info, settings, logger, progress, clipRange: clipRange);
            _ = await pipeline.RunAsync(analysis, cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine();
            logger.LogWarning("Cancelled by user.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.WriteLine();
            logger.LogError("Fatal error: {Message}", ex.Message);
            return 1;
        }
    }

    private static bool TryParseArguments(string[] args, out CliOptions options, out string? error)
    {
        bool useCpu = false;
        bool showHelp = false;
        bool parseOptions = true;
        bool cropAndTrimOnly = false;
        bool hasSizeLimit = false;
        TimeSpan? start = null;
        TimeSpan? end = null;
        (int Width, int Height)? aspect = null;
        double outputSizeLimitMb = EncodeSettings.DefaultOutputSizeLimitMb;
        string? inputPath = null;
        options = new CliOptions();
        error = null;

        for (int index = 0; index < args.Length; index++)
        {
            string argument = args[index];
            if (parseOptions && argument == "--")
            {
                parseOptions = false;
                continue;
            }

            if (parseOptions &&
                (string.Equals(argument, "--help", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(argument, "-h", StringComparison.OrdinalIgnoreCase)))
            {
                showHelp = true;
                continue;
            }

            if (parseOptions && string.Equals(argument, "--cpu", StringComparison.OrdinalIgnoreCase))
            {
                useCpu = true;
                continue;
            }

            if (parseOptions && string.Equals(argument, "--crop-and-trim", StringComparison.OrdinalIgnoreCase))
            {
                cropAndTrimOnly = true;
                continue;
            }

            bool isStart = string.Equals(argument, "--start", StringComparison.OrdinalIgnoreCase);
            if (parseOptions && (isStart || string.Equals(argument, "--end", StringComparison.OrdinalIgnoreCase)))
            {
                if (++index >= args.Length ||
                    !double.TryParse(args[index], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
                    !double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
                {
                    error = $"{argument} requires a non-negative number of seconds.";
                    return false;
                }

                if (isStart)
                    start = TimeSpan.FromSeconds(seconds);
                else
                    end = TimeSpan.FromSeconds(seconds);
                continue;
            }

            if (parseOptions && string.Equals(argument, "--aspect", StringComparison.OrdinalIgnoreCase))
            {
                if (++index >= args.Length || args[index].Split(':') is not [var w, var h] ||
                    !int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out int width) || width <= 0 ||
                    !int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out int height) || height <= 0)
                {
                    error = "--aspect requires a ratio of two positive integers, such as 9:16.";
                    return false;
                }

                aspect = (width, height);
                continue;
            }

            if (parseOptions && string.Equals(argument, "--target-size-mb", StringComparison.OrdinalIgnoreCase))
            {
                if (++index >= args.Length ||
                    !double.TryParse(args[index], NumberStyles.Float, CultureInfo.InvariantCulture, out outputSizeLimitMb) ||
                    !outputSizeLimitMb.Equals(EncodeSettings.NormalizeOutputSizeLimitMb(outputSizeLimitMb)))
                {
                    error = $"--target-size-mb must be between {EncodeSettings.MinOutputSizeLimitMb:0.##} and {EncodeSettings.MaxOutputSizeLimitMb:0.##}.";
                    return false;
                }

                hasSizeLimit = true;
                continue;
            }

            if (parseOptions && argument.StartsWith('-'))
            {
                error = $"Unknown option: {argument}";
                return false;
            }

            if (inputPath is not null)
            {
                error = "Only one input file can be specified.";
                return false;
            }

            inputPath = argument.Trim('"');
        }

        if (!showHelp && string.IsNullOrWhiteSpace(inputPath))
        {
            error = "No input file specified.";
            return false;
        }

        if (!cropAndTrimOnly && (start.HasValue || end.HasValue || aspect.HasValue))
        {
            error = "--start, --end and --aspect require --crop-and-trim.";
            return false;
        }

        if (cropAndTrimOnly && hasSizeLimit)
        {
            error = "--target-size-mb cannot be combined with --crop-and-trim.";
            return false;
        }

        options = new CliOptions(useCpu, showHelp, outputSizeLimitMb, inputPath, cropAndTrimOnly, start, end, aspect);
        return true;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage:  potatomaker [--cpu] [--target-size-mb <MB>] <video_file>");
        Console.WriteLine("        potatomaker --crop-and-trim [--cpu] [--start <seconds>] [--end <seconds>] [--aspect <W:H>] <video_file>");
        Console.WriteLine("        potatomaker \"C:\\clips\\gameplay.mp4\"");
        Console.WriteLine("        potatomaker --cpu --target-size-mb 20 \"C:\\clips\\gameplay.mp4\"");
        Console.WriteLine("        potatomaker --crop-and-trim --start 5.5 --end 18 --aspect 9:16 \"C:\\clips\\gameplay.mp4\"");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --cpu                  Use libsvtav1 for compression or libx264 when edits need encoding");
        Console.WriteLine(
            $"  --target-size-mb <MB>  Set the per-file upload limit (default: {EncodeSettings.DefaultOutputSizeLimitMb:0.##} MB)");
        Console.WriteLine("  --crop-and-trim        Export one MP4 at the original frame rate without the upload limit or splitting");
        Console.WriteLine("  --start <seconds>      Start of the selection (default 0)");
        Console.WriteLine("  --end <seconds>        End of the selection (default end of video)");
        Console.WriteLine("  --aspect <W:H>         Center crop to this aspect ratio (default no crop)");
        Console.WriteLine("  -h, --help             Show this help");
        Console.WriteLine();
        Console.WriteLine("With --crop-and-trim, compatible uncropped video uses fast stream copy.");
        Console.WriteLine("Cuts depend on keyframes and can retain hidden frames around the selection.");
        Console.WriteLine("For crops and incompatible video, PotatoMaker uses a bitrate based on the source.");
        Console.WriteLine("It encodes with AV1 NVENC when available and falls back to H.264 on the CPU.");
    }

    private sealed record CliOptions(
        bool UseCpu = false,
        bool ShowHelp = false,
        double OutputSizeLimitMb = EncodeSettings.DefaultOutputSizeLimitMb,
        string? InputPath = null,
        bool CropAndTrimOnly = false,
        TimeSpan? Start = null,
        TimeSpan? End = null,
        (int Width, int Height)? Aspect = null);
}
