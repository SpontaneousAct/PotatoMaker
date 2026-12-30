using FFMpegCore.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using PotatoMaker.Core;
using System.Runtime.InteropServices;
using Xunit;

namespace PotatoMaker.Tests.Core;

public sealed class EncodeOutputWriterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"potatomaker-outputs-{Guid.NewGuid():N}");
    private readonly string _inputPath;

    public EncodeOutputWriterTests()
    {
        Directory.CreateDirectory(_directory);
        _inputPath = Path.Combine(_directory, "source.mp4");
        File.WriteAllText(_inputPath, "original source");
    }

    [Theory]
    [InlineData(EncoderChoice.SvtAv1)]
    [InlineData(EncoderChoice.Nvenc)]
    public async Task EncodeAsync_RejectsSourceCollisionBeforeStartingEncoder(EncoderChoice encoder)
    {
        string equivalentPath = Path.Combine(_directory, ".", "source.mp4");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VideoEncoder.EncodeAsync(Job(equivalentPath), encoder, 6, NullLogger.Instance));

        Assert.Contains("source video", error.Message);
        Assert.Equal("original source", File.ReadAllText(_inputPath));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task Edit_OversizedStreamCopyRetriesWithCpuWhenNvencIsUnavailable()
    {
        string output = Output("edit.mp4");
        var job = Job(output) with { SegmentSecs = 0.99 };
        var source = new VideoInfo(TimeSpan.FromSeconds(1), 640, 360, 30, 800) { VideoCodec = "h264" };
        var attempts = new List<(EncoderChoice Encoder, bool Copy, int Rate)>();
        await VideoEncoder.EncodeEditStagedAsync(job, source, 100000, EncoderChoice.Nvenc, NullLogger.Instance,
            (encoder, copy, rate) =>
            {
                attempts.Add((encoder, copy, rate));
                if (!copy && encoder == EncoderChoice.Nvenc)
                    throw new FFMpegException(FFMpegExceptionType.Conversion, "No GPU");
                return File.WriteAllBytesAsync(output, new byte[copy ? 100000 : 60000]);
            }, CancellationToken.None);

        Assert.Equal(3, attempts.Count);
        Assert.True(attempts[0].Copy);
        Assert.False(attempts[1].Copy);
        Assert.True(attempts[1].Rate < attempts[0].Rate);
        Assert.Equal((EncoderChoice.SvtAv1, false, attempts[1].Rate), attempts[2]);
        Assert.Equal(60000, new FileInfo(output).Length);
    }

    [Theory]
    [InlineData("crop=360:360:140:0")]
    [InlineData(null)]
    public async Task Edit_OversizedReencodeNeverReplacesPreviousExport(string? crop)
    {
        string output = Output("edit.mp4");
        File.WriteAllText(output, "previous export");
        var source = new VideoInfo(TimeSpan.FromSeconds(1), 640, 360, 30) { VideoCodec = "vp8" };
        int attempts = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EncodeOutputWriter.WriteAsync([Job(output) with { VideoFilter = crop }], (staged, _, ct) =>
                VideoEncoder.EncodeEditStagedAsync(staged, source, 1000, EncoderChoice.SvtAv1, NullLogger.Instance,
                    (_, copy, _) =>
                    {
                        Assert.False(copy);
                        attempts++;
                        return File.WriteAllBytesAsync(staged.OutputPath, new byte[1200], ct);
                    }, ct)));
        Assert.Contains("smaller", error.Message);
        Assert.Equal(2, attempts);
        Assert.Equal("previous export", File.ReadAllText(output));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_ValidatesEveryOutputBeforeEncodingAnyPart()
    {
        bool called = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EncodeOutputWriter.WriteAsync(
            [Job(Output("part1.mp4")), Job(_inputPath)],
            (_, _, _) => { called = true; return Task.CompletedTask; }));

        Assert.False(called);
        Assert.Equal("original source", File.ReadAllText(_inputPath));
        Assert.False(File.Exists(Output("part1.mp4")));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_RejectsWindowsHardLinkToAnySourceBeforeEncoding()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string alias = Output("source-alias.mp4");
        Assert.True(CreateHardLink(alias, _inputPath, IntPtr.Zero),
            $"Could not create the hard link: Win32 error {Marshal.GetLastWin32Error()}.");
        bool called = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EncodeOutputWriter.WriteAsync(
            [Job(Output("part1.mp4")), Job(alias)],
            (_, _, _) => { called = true; return Task.CompletedTask; }));

        Assert.Contains("source video", error.Message);
        Assert.False(called);
        Assert.Equal("original source", File.ReadAllText(_inputPath));
        Assert.False(File.Exists(Output("part1.mp4")));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_RejectsWindowsExtendedPathAlias()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string extendedInput = _inputPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + _inputPath[2..]
            : @"\\?\" + _inputPath;
        bool called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => EncodeOutputWriter.WriteAsync(
            [Job(_inputPath) with { InputPath = extendedInput }],
            (_, _, _) => { called = true; return Task.CompletedTask; }));

        Assert.False(called);
        Assert.Equal("original source", File.ReadAllText(_inputPath));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_RejectsUnixDirectorySymlinkAlias()
    {
        if (OperatingSystem.IsWindows())
            return;

        string target = Output("source-folder");
        Directory.CreateDirectory(target);
        string source = Path.Combine(target, "video.mp4");
        File.WriteAllText(source, "original source");
        string alias = Output("linked-folder");
        Directory.CreateSymbolicLink(alias, target);
        bool called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => EncodeOutputWriter.WriteAsync(
            [Job(source) with { InputPath = Path.Combine(alias, "video.mp4") }],
            (_, _, _) => { called = true; return Task.CompletedTask; }));

        Assert.False(called);
        Assert.Equal("original source", File.ReadAllText(source));
        AssertNoTemporaryFiles();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_CancelledSplitPreservesExistingExportsAndSource(bool existingExports)
    {
        string[] outputs = [Output("part1.mp4"), Output("part2.mp4")];
        if (existingExports)
            foreach (string path in outputs)
                File.WriteAllText(path, "previous export");
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EncodeOutputWriter.WriteAsync(
            outputs.Select(Job).ToArray(),
            async (job, index, ct) =>
            {
                await File.WriteAllTextAsync(job.OutputPath, "encoded part", ct);
                if (index == 1)
                    cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }, cts.Token));

        Assert.Equal("original source", File.ReadAllText(_inputPath));
        foreach (string path in outputs)
        {
            Assert.Equal(existingExports, File.Exists(path));
            if (existingExports)
                Assert.Equal("previous export", File.ReadAllText(path));
        }
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_EncoderFailurePreservesExistingExportAndRemovesPartialFile()
    {
        string output = Output("export.mp4");
        File.WriteAllText(output, "previous export");

        await Assert.ThrowsAsync<IOException>(() => EncodeOutputWriter.WriteAsync([Job(output)],
            async (job, _, ct) =>
            {
                await File.WriteAllTextAsync(job.OutputPath, "partial export", ct);
                throw new IOException("Encoder failed");
            }));

        Assert.Equal("previous export", File.ReadAllText(output));
        Assert.Equal("original source", File.ReadAllText(_inputPath));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_PublishesAllPartsOnlyAfterSuccessfulEncoding()
    {
        string[] outputs = [Output("part1.mp4"), Output("part2.mp4")];
        foreach (string path in outputs)
            File.WriteAllText(path, "previous export");

        await EncodeOutputWriter.WriteAsync(outputs.Select(Job).ToArray(), async (job, index, ct) =>
        {
            Assert.All(outputs, path => Assert.Equal("previous export", File.ReadAllText(path)));
            Assert.DoesNotContain(job.OutputPath, outputs);
            Assert.Equal(_directory, Path.GetDirectoryName(job.OutputPath));
            Assert.False(InputMediaSupport.IsSupportedPath(job.OutputPath));
            await File.WriteAllTextAsync(job.OutputPath, $"new part {index}", ct);
        });

        Assert.Equal("new part 0", File.ReadAllText(outputs[0]));
        Assert.Equal("new part 1", File.ReadAllText(outputs[1]));
        Assert.Equal("original source", File.ReadAllText(_inputPath));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_CancellationAfterEncoderReturnsPreventsPublishing()
    {
        string output = Output("export.mp4");
        File.WriteAllText(output, "previous export");
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EncodeOutputWriter.WriteAsync([Job(output)],
            async (job, _, ct) =>
            {
                await File.WriteAllTextAsync(job.OutputPath, "completed export", ct);
                cts.Cancel();
            }, cts.Token));

        Assert.Equal("previous export", File.ReadAllText(output));
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task WriteAsync_EmptyEncodeResultDoesNotReplaceExistingExport()
    {
        string output = Output("export.mp4");
        File.WriteAllText(output, "previous export");

        await Assert.ThrowsAsync<IOException>(() => EncodeOutputWriter.WriteAsync([Job(output)],
            (_, _, _) => Task.CompletedTask));

        Assert.Equal("previous export", File.ReadAllText(output));
        AssertNoTemporaryFiles();
    }

    private string Output(string name) => Path.Combine(_directory, name);

    private EncodeJob Job(string output) => new(_inputPath, output, TimeSpan.FromSeconds(1), 500, 128, null);

    private void AssertNoTemporaryFiles() => Assert.Empty(Directory.GetFiles(_directory, ".potatomaker-*"));

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
