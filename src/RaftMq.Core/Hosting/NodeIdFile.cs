using System.Text;
using RaftMq.Storage;

namespace RaftMq.Hosting;

/// <summary>
/// The file in which the host keeps the id of a node whose storage outlives the process
/// (<c>UseFileStorage</c>), so that a restarted process finds the id its storage belongs to, even
/// after the host replaced a node that gave up its identity with one under a new id.
/// </summary>
/// <remarks>
/// The file holds the id as 32 lowercase hex characters. It is replaced atomically: written to a
/// temporary file, forced to the disk, and renamed over the old one, so a crash leaves either the
/// old or the new id.
/// </remarks>
internal static class NodeIdFile
{
    /// <summary>
    /// The file's name in the storage directory.
    /// </summary>
    public const string FileName = "node-id";

    /// <summary>
    /// Reads the id stored in <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <returns>The id, or <see langword="null"/> if the file does not exist.</returns>
    /// <exception cref="InvalidDataException">The file does not hold a node id.</exception>
    public static NodeId? Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path, Encoding.UTF8).Trim();
        if (!NodeId.TryParse(text, out var id))
        {
            throw new InvalidDataException($"The node id file '{path}' does not hold a node id.");
        }

        return id;
    }

    /// <summary>
    /// Stores <paramref name="id"/> in <paramref name="path"/>, creating its directory if needed (see <see cref="StorageDirectory"/>).
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="id">The id.</param>
    public static void Write(string path, NodeId id)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        StorageDirectory.Create(directory);
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1))
        {
            file.Write(Encoding.UTF8.GetBytes(id.ToString()));
            file.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
        DirectorySync.Flush(directory);
    }
}
