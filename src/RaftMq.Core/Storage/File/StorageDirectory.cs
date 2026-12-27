namespace RaftMq.Storage;

/// <summary>
/// Creates the directory that holds a node's files.
/// </summary>
internal static class StorageDirectory
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates <paramref name="directory"/> if it does not exist. On Unix only its owner can access it
    /// (mode 0700), which protects every file in it: the files hold the application's data. Missing
    /// parent directories get the default mode, and a directory that already exists keeps its own.
    /// </summary>
    /// <param name="directory">The directory's full path.</param>
    public static void Create(string directory)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        // With a trailing separator, GetDirectoryName would return the directory itself, not its parent.
        directory = Path.TrimEndingDirectorySeparator(directory);
        var parent = Path.GetDirectoryName(directory);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            // The overload with a mode would apply it to missing parents too.
            if (parent is not null)
            {
                Directory.CreateDirectory(parent);
            }

            Directory.CreateDirectory(directory, OwnerOnly);
        }

        if (parent is not null)
        {
            DirectorySync.Flush(parent);
        }
    }
}
