namespace RaftMq.Storage;

/// <summary>
/// One log segment file of <see cref="FileStorage"/>: its open file and where each record starts.
/// </summary>
/// <remarks>
/// Only the storage's single writer changes a segment, and only while it holds the storage's lock
/// for anything readers can see. The file may hold bytes past <see cref="Length"/> while a write is
/// in progress; readers never look there.
/// </remarks>
internal sealed class LogSegment : IDisposable
{
    public LogSegment(string path, long firstIndex, FileStream stream)
    {
        Path = path;
        FirstIndex = firstIndex;
        Stream = stream;
        Length = FileStorageFormat.SegmentMagic.Length;
    }

    /// <summary>Gets the file's full path.</summary>
    public string Path { get; }

    /// <summary>Gets the index of the first record, also in the file's name.</summary>
    public long FirstIndex { get; }

    /// <summary>Gets the open file, without a buffer: reads and writes go through its handle.</summary>
    public FileStream Stream { get; }

    /// <summary>Gets where each record starts, in index order.</summary>
    public List<long> Offsets { get; } = [];

    /// <summary>Gets or sets the end of the last record.</summary>
    public long Length { get; set; }

    /// <summary>Gets or sets the term of the last record, or 0 if there is none.</summary>
    public long LastTerm { get; set; }

    /// <summary>Gets the number of records.</summary>
    public int Count => Offsets.Count;

    /// <summary>Gets the index of the last record, or one before <see cref="FirstIndex"/> if there is none.</summary>
    public long LastIndex => FirstIndex + Count - 1;

    /// <summary>Gets where the record at position <paramref name="position"/> ends.</summary>
    /// <param name="position">The record's position in this segment, from 0.</param>
    /// <returns>The offset just past the record.</returns>
    public long EndOf(int position) => position + 1 < Offsets.Count ? Offsets[position + 1] : Length;

    /// <summary>Forces the file's contents to the disk.</summary>
    public void Flush() => Stream.Flush(flushToDisk: true);

    /// <inheritdoc/>
    public void Dispose() => Stream.Dispose();
}
