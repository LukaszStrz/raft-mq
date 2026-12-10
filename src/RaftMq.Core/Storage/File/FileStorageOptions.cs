namespace RaftMq.Storage;

/// <summary>
/// Options for <see cref="FileStorage"/>.
/// </summary>
public sealed class FileStorageOptions
{
    /// <summary>
    /// The smallest allowed <see cref="SegmentSize"/>: 4 KiB.
    /// </summary>
    public const long MinSegmentSize = 4 * 1024;

    /// <summary>
    /// Gets or sets when log writes are forced to the disk. The default is <see cref="FlushMode.Always"/>.
    /// </summary>
    public FlushMode FlushMode { get; set; } = FlushMode.Always;

    /// <summary>
    /// Gets or sets the size in bytes at which the log moves on to a new segment file. A single entry
    /// larger than this gets a segment of its own. The default is 64 MiB; the smallest allowed value is
    /// <see cref="MinSegmentSize"/>.
    /// </summary>
    public long SegmentSize { get; set; } = 64 * 1024 * 1024;

    /// <summary>
    /// Checks the options.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="FlushMode"/> is not a defined value, or <see cref="SegmentSize"/> is less than
    /// <see cref="MinSegmentSize"/>.
    /// </exception>
    public void Validate()
    {
        if (!Enum.IsDefined(FlushMode))
        {
            throw new ArgumentOutOfRangeException(nameof(FlushMode), FlushMode, "Unknown flush mode.");
        }

        if (SegmentSize < MinSegmentSize)
        {
            throw new ArgumentOutOfRangeException(nameof(SegmentSize), SegmentSize, $"The segment size must be at least {MinSegmentSize} bytes.");
        }
    }
}
