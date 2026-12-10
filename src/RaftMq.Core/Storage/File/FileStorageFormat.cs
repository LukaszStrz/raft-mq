using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;

namespace RaftMq.Storage;

/// <summary>
/// The state <see cref="FileStorage"/> keeps in its metadata file. Everything but the log lives here.
/// </summary>
/// <param name="Epoch">
/// Grows by one on every wipe. Log segments of another epoch are left over from before a wipe and
/// are deleted when the storage opens.
/// </param>
/// <param name="CurrentTerm">The current term.</param>
/// <param name="VotedFor">The vote in <paramref name="CurrentTerm"/>.</param>
/// <param name="SnapshotFileId">The id in the current snapshot file's name, or 0 if there is no snapshot.</param>
/// <param name="Snapshot">What the current snapshot covers, or <see langword="null"/>.</param>
/// <param name="Configuration">The stored configuration, or <see langword="null"/>.</param>
/// <param name="BootstrapLock">The locked bootstrap set, or <see langword="null"/>.</param>
internal sealed record FileMetadata(
    long Epoch,
    long CurrentTerm,
    NodeId? VotedFor,
    long SnapshotFileId,
    SnapshotMetadata? Snapshot,
    PersistedConfiguration? Configuration,
    ImmutableSortedSet<NodeId>? BootstrapLock)
{
    public static FileMetadata Empty { get; } = new(0, 0, null, 0, null, null, null);
}

/// <summary>
/// The on-disk formats of <see cref="FileStorage"/>. All numbers are little-endian.
/// </summary>
/// <remarks>
/// <para>
/// A log segment starts with <see cref="SegmentMagic"/> and holds records back to back. A record is a
/// header (body length as <see cref="uint"/>, CRC-32C of the body as <see cref="uint"/>) and a body:
/// index (<see cref="long"/>), term (<see cref="long"/>), kind (<see cref="byte"/>), timestamp in UTC
/// ticks (<see cref="long"/>), its offset in minutes (<see cref="short"/>) and the payload.
/// </para>
/// <para>
/// The metadata file is <see cref="MetadataMagic"/>, the body length, its CRC-32C and the body,
/// written to a temporary file and renamed over the old one, so it is always either old or new.
/// </para>
/// </remarks>
internal static class FileStorageFormat
{
    public const int RecordHeaderSize = 8;
    public const int RecordFixedBodySize = 8 + 8 + 1 + 8 + 2;
    public const int MetadataHeaderSize = 16;
    private const int MetadataVersion = 1;
    private const int MaxOffsetMinutes = 14 * 60;

    public static ReadOnlySpan<byte> SegmentMagic => "RMQLOG01"u8;

    public static ReadOnlySpan<byte> MetadataMagic => "RMQMETA1"u8;

    /// <summary>Gets the size of <paramref name="entry"/>'s record, header included.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The size in bytes.</returns>
    public static int RecordSize(LogEntry entry) => RecordHeaderSize + RecordFixedBodySize + entry.Payload.Length;

    /// <summary>Writes <paramref name="entry"/>'s record.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="destination">At least <see cref="RecordSize"/> bytes.</param>
    public static void WriteRecord(LogEntry entry, Span<byte> destination)
    {
        var bodyLength = RecordFixedBodySize + entry.Payload.Length;
        var body = destination.Slice(RecordHeaderSize, bodyLength);
        BinaryPrimitives.WriteInt64LittleEndian(body, entry.Index);
        BinaryPrimitives.WriteInt64LittleEndian(body[8..], entry.Term);
        body[16] = (byte)entry.Kind;
        BinaryPrimitives.WriteInt64LittleEndian(body[17..], entry.Timestamp.UtcTicks);
        BinaryPrimitives.WriteInt16LittleEndian(body[25..], (short)entry.Timestamp.TotalOffsetMinutes);
        entry.Payload.Span.CopyTo(body[RecordFixedBodySize..]);
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)bodyLength);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], Crc32C.Compute(body));
    }

    /// <summary>Reads a record header.</summary>
    /// <param name="header"><see cref="RecordHeaderSize"/> bytes.</param>
    /// <returns>The body length and checksum.</returns>
    public static (uint BodyLength, uint Checksum) ReadRecordHeader(ReadOnlySpan<byte> header) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(header), BinaryPrimitives.ReadUInt32LittleEndian(header[4..]));

    /// <summary>Reads the index and term from a record body without checking it.</summary>
    /// <param name="body">At least the first 16 bytes of the body.</param>
    /// <returns>The index and term.</returns>
    public static (long Index, long Term) ReadIndexAndTerm(ReadOnlySpan<byte> body) =>
        (BinaryPrimitives.ReadInt64LittleEndian(body), BinaryPrimitives.ReadInt64LittleEndian(body[8..]));

    /// <summary>Checks a record body: its checksum and that every field holds a valid value.</summary>
    /// <param name="body">The body.</param>
    /// <param name="checksum">The checksum from the header.</param>
    /// <param name="index">The entry's index.</param>
    /// <param name="term">The entry's term.</param>
    /// <returns><see langword="true"/> if the body is intact and valid.</returns>
    public static bool TryCheckRecordBody(ReadOnlySpan<byte> body, uint checksum, out long index, out long term)
    {
        index = 0;
        term = 0;
        if (body.Length < RecordFixedBodySize || Crc32C.Compute(body) != checksum)
        {
            return false;
        }

        (index, term) = ReadIndexAndTerm(body);
        var ticks = BinaryPrimitives.ReadInt64LittleEndian(body[17..]);
        var offsetMinutes = BinaryPrimitives.ReadInt16LittleEndian(body[25..]);
        return index >= 1 && term >= 1 && Enum.IsDefined((LogEntryKind)body[16])
            && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks
            && Math.Abs((int)offsetMinutes) <= MaxOffsetMinutes
            && IsInDateTimeRange(ticks + (offsetMinutes * TimeSpan.TicksPerMinute));
    }

    private static bool IsInDateTimeRange(long ticks) => ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks;

    /// <summary>Decodes a record body that <see cref="TryCheckRecordBody"/> accepted.</summary>
    /// <param name="body">The body.</param>
    /// <returns>The entry, with a copy of the payload.</returns>
    public static LogEntry ReadRecordBody(ReadOnlySpan<byte> body)
    {
        var (index, term) = ReadIndexAndTerm(body);
        var ticks = BinaryPrimitives.ReadInt64LittleEndian(body[17..]);
        var offset = TimeSpan.FromMinutes(BinaryPrimitives.ReadInt16LittleEndian(body[25..]));
        var timestamp = new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
        return new LogEntry(index, term, (LogEntryKind)body[16], timestamp, body[RecordFixedBodySize..].ToArray());
    }

    /// <summary>Encodes the metadata file.</summary>
    /// <param name="metadata">The metadata.</param>
    /// <returns>The file's bytes.</returns>
    public static byte[] EncodeMetadata(FileMetadata metadata)
    {
        using var buffer = new MemoryStream();
        buffer.Write(MetadataMagic);
        buffer.Write(stackalloc byte[8]);
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(MetadataVersion);
            writer.Write(metadata.Epoch);
            writer.Write(metadata.CurrentTerm);
            WriteOptionalNodeId(writer, metadata.VotedFor);
            writer.Write(metadata.SnapshotFileId);
            writer.Write(metadata.Snapshot is not null);
            if (metadata.Snapshot is { } snapshot)
            {
                writer.Write(snapshot.LastIncludedIndex);
                writer.Write(snapshot.LastIncludedTerm);
                WriteConfiguration(writer, snapshot.Configuration);
            }

            writer.Write(metadata.Configuration is not null);
            if (metadata.Configuration is { } configuration)
            {
                writer.Write(configuration.Incarnation);
                WriteConfiguration(writer, configuration.Configuration);
            }

            writer.Write(metadata.BootstrapLock is not null);
            if (metadata.BootstrapLock is { } locked)
            {
                WriteNodeIds(writer, locked);
            }
        }

        var bytes = buffer.ToArray();
        var body = bytes.AsSpan(MetadataHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), Crc32C.Compute(body));
        return bytes;
    }

    /// <summary>Decodes the metadata file.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <returns>The metadata.</returns>
    /// <exception cref="InvalidDataException">The file is damaged or not a metadata file.</exception>
    public static FileMetadata DecodeMetadata(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < MetadataHeaderSize || !bytes[..8].SequenceEqual(MetadataMagic))
        {
            throw new InvalidDataException("The metadata file is not a raft-mq metadata file.");
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        var body = bytes[MetadataHeaderSize..];
        if (length != body.Length || Crc32C.Compute(body) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]))
        {
            throw new InvalidDataException("The metadata file is damaged: its checksum does not match.");
        }

        try
        {
            using var reader = new BinaryReader(new MemoryStream(body.ToArray(), writable: false), Encoding.UTF8);
            var version = reader.ReadInt32();
            if (version != MetadataVersion)
            {
                throw new InvalidDataException($"The metadata file has format version {version}; this version of raft-mq reads only {MetadataVersion}.");
            }

            var epoch = reader.ReadInt64();
            var term = reader.ReadInt64();
            var votedFor = ReadOptionalNodeId(reader);
            var snapshotFileId = reader.ReadInt64();
            SnapshotMetadata? snapshot = null;
            if (reader.ReadBoolean())
            {
                var index = reader.ReadInt64();
                var snapshotTerm = reader.ReadInt64();
                snapshot = new SnapshotMetadata(index, snapshotTerm, ReadConfiguration(reader));
            }

            PersistedConfiguration? configuration = null;
            if (reader.ReadBoolean())
            {
                var incarnation = reader.ReadString();
                configuration = new PersistedConfiguration(incarnation, ReadConfiguration(reader));
            }

            var locked = reader.ReadBoolean() ? ReadNodeIds(reader).ToImmutableSortedSet() : null;
            if (reader.BaseStream.Position != reader.BaseStream.Length || epoch < 0 || term < 0
                || (snapshot is null) != (snapshotFileId == 0) || snapshotFileId < 0)
            {
                throw new InvalidDataException("The metadata file holds invalid values.");
            }

            return new FileMetadata(epoch, term, votedFor, snapshotFileId, snapshot, configuration, locked);
        }
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or FormatException)
        {
            throw new InvalidDataException("The metadata file holds invalid values.", e);
        }
    }

    private static void WriteOptionalNodeId(BinaryWriter writer, NodeId? id)
    {
        writer.Write(id.HasValue);
        if (id is { } value)
        {
            WriteNodeId(writer, value);
        }
    }

    private static NodeId? ReadOptionalNodeId(BinaryReader reader) => reader.ReadBoolean() ? ReadNodeId(reader) : null;

    private static void WriteNodeId(BinaryWriter writer, NodeId id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.WriteBigEndian(bytes);
        writer.Write(bytes);
    }

    private static NodeId ReadNodeId(BinaryReader reader)
    {
        Span<byte> bytes = stackalloc byte[16];
        reader.BaseStream.ReadExactly(bytes);
        var id = NodeId.FromBigEndian(bytes);
        return id.IsDefault ? throw new InvalidDataException("The metadata file holds the all-zero node id.") : id;
    }

    private static void WriteNodeIds(BinaryWriter writer, ImmutableSortedSet<NodeId> ids)
    {
        writer.Write(ids.Count);
        foreach (var id in ids)
        {
            WriteNodeId(writer, id);
        }
    }

    private static List<NodeId> ReadNodeIds(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > (reader.BaseStream.Length - reader.BaseStream.Position) / 16)
        {
            throw new InvalidDataException("The metadata file holds an invalid node count.");
        }

        var ids = new List<NodeId>(count);
        for (var i = 0; i < count; i++)
        {
            ids.Add(ReadNodeId(reader));
        }

        return ids;
    }

    private static void WriteConfiguration(BinaryWriter writer, ClusterConfiguration configuration)
    {
        WriteNodeIds(writer, configuration.Voters);
        WriteNodeIds(writer, configuration.Learners);
        WriteNodeIds(writer, configuration.Tombstones);
    }

    private static ClusterConfiguration ReadConfiguration(BinaryReader reader)
    {
        var voters = ReadNodeIds(reader);
        var learners = ReadNodeIds(reader);
        var tombstones = ReadNodeIds(reader);
        return new ClusterConfiguration(voters, learners, tombstones);
    }
}
