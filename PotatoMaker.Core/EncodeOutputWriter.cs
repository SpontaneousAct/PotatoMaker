using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PotatoMaker.Core;

/// <summary>
/// Keeps source files and previous exports intact until all encode jobs finish successfully.
/// </summary>
internal static class EncodeOutputWriter
{
    public static async Task WriteAsync(
        IReadOnlyList<EncodeJob> jobs,
        Func<EncodeJob, int, CancellationToken, Task> encode,
        CancellationToken ct = default)
    {
        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var inputPaths = jobs.Select(job => Path.GetFullPath(job.InputPath)).ToHashSet(pathComparer);
        string[] outputPaths = jobs.Select(job => Path.GetFullPath(job.OutputPath)).ToArray();

        if (outputPaths.Any(inputPaths.Contains) || HasSourceAlias(inputPaths, outputPaths))
            throw new InvalidOperationException("The output would replace a source video. Choose a different output folder or filename prefix/suffix.");
        if (outputPaths.Distinct(pathComparer).Count() != outputPaths.Length)
            throw new InvalidOperationException("Each encoded part must have a different output path.");

        var temporaryPaths = new List<string>();
        try
        {
            for (int index = 0; index < jobs.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                string directory = Path.GetDirectoryName(outputPaths[index])!;
                Directory.CreateDirectory(directory);
                string temporaryPath = Path.Combine(directory, $".potatomaker-{Guid.NewGuid():N}.tmp");
                using (new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // Reserve a file owned by this run before passing it to FFmpeg.
                }
                temporaryPaths.Add(temporaryPath);
                await encode(jobs[index] with { OutputPath = temporaryPath }, index, ct).ConfigureAwait(false);
                if (new FileInfo(temporaryPath).Length == 0)
                    throw new IOException("The encoder did not produce an output file.");
            }

            ct.ThrowIfCancellationRequested();
            // Finish publishing without cancellation checks between parts. FFmpeg never opens
            // the final paths, and cancelling an encode cannot remove an earlier export.
            for (int index = 0; index < outputPaths.Length; index++)
                File.Move(temporaryPaths[index], outputPaths[index], overwrite: true);
        }
        finally
        {
            foreach (string path in temporaryPaths)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A locked temporary file must not hide the original encoding failure.
                }
            }
        }
    }

    private static bool HasSourceAlias(IEnumerable<string> inputPaths, IEnumerable<string> outputPaths)
    {
        string[] existingOutputs = outputPaths.Where(File.Exists).ToArray();
        if (existingOutputs.Length == 0)
            return false;

        if (OperatingSystem.IsWindows())
        {
            // Full paths can still name the same file through a junction, symbolic
            // link, hard link, or mapped drive. Ask the filesystem for its identity.
            var sources = inputPaths.Select(GetWindowsFileIdentity).ToHashSet();
            return existingOutputs.Any(path => sources.Contains(GetWindowsFileIdentity(path)));
        }

        var resolvedInputs = inputPaths.Select(path => ResolveLinkedPath(path)).ToHashSet(StringComparer.Ordinal);
        return existingOutputs.Any(path => resolvedInputs.Contains(ResolveLinkedPath(path)));
    }

    private static FileIdentity GetWindowsFileIdentity(string path)
    {
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(handle, out FileInformation information))
            throw new IOException($"Unable to verify that '{path}' is separate from the source video.",
                new Win32Exception(Marshal.GetLastWin32Error()));

        return new FileIdentity(information.VolumeSerialNumber, information.FileIndexHigh, information.FileIndexLow);
    }

    private static string ResolveLinkedPath(string path, int remainingLinks = 40)
    {
        string fullPath = Path.GetFullPath(path);
        string root = Path.GetPathRoot(fullPath)!;
        string resolved = root;
        foreach (string component in fullPath[root.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, component);
            FileSystemInfo entry = Directory.Exists(resolved)
                ? new DirectoryInfo(resolved)
                : new FileInfo(resolved);
            if (entry.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                if (remainingLinks == 0)
                    throw new IOException("Unable to verify the output path because it contains too many symbolic links.");
                resolved = ResolveLinkedPath(target.FullName, remainingLinks - 1);
            }
        }

        return resolved;
    }

    private readonly record struct FileIdentity(uint VolumeSerialNumber, uint FileIndexHigh, uint FileIndexLow);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
