using System.Runtime.InteropServices;

namespace RaftMq.Storage;

/// <summary>
/// Forces a directory's entries (files created, renamed or deleted in it) to the disk.
/// </summary>
/// <remarks>
/// On Linux and other Unix systems a new or renamed file is only durable once its directory is
/// synced too. .NET has no API for that, so this calls <c>fsync</c> on the directory through libc.
/// Windows commits directory changes with the file system's journal and needs nothing. If libc
/// cannot be loaded, or the file system does not support syncing a directory, this does nothing.
/// </remarks>
internal static partial class DirectorySync
{
    private const int ReadOnly = 0;
    private const int InvalidArgument = 22;
    private const int NotSupported = 95;

    private static bool s_unavailable;

    /// <summary>Gets whether syncing a directory does anything here: on Unix with libc, not on Windows.</summary>
    internal static bool IsSupported => !OperatingSystem.IsWindows() && !Volatile.Read(ref s_unavailable);

    /// <summary>
    /// Syncs <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">The directory's full path.</param>
    /// <exception cref="IOException">The directory could not be opened or synced.</exception>
    public static void Flush(string directory)
    {
        if (OperatingSystem.IsWindows() || Volatile.Read(ref s_unavailable))
        {
            return;
        }

        int fd;
        try
        {
            // A null-terminated UTF-8 path, which is what open(2) takes.
            var path = System.Text.Encoding.UTF8.GetBytes(directory + "\0");
            fd = Open(path, ReadOnly);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Volatile.Write(ref s_unavailable, true);
            return;
        }

        if (fd < 0)
        {
            throw new IOException($"Could not open the directory '{directory}' to sync it (errno {Marshal.GetLastPInvokeError()}).");
        }

        try
        {
            if (FSync(fd) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is not (InvalidArgument or NotSupported))
                {
                    throw new IOException($"Could not sync the directory '{directory}' (errno {error}).");
                }
            }
        }
        finally
        {
            _ = Close(fd);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Open(byte[] path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int FSync(int fd);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Close(int fd);
}
