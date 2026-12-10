using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;

namespace RaftMq;

/// <summary>
/// Identifies a Raft node: a random 128-bit value, written as 32 lowercase hexadecimal digits.
/// </summary>
/// <remarks>
/// <para>
/// Ids compare in the lexicographic order of their text form (and of their big-endian bytes), so
/// every node sorts a set of ids the same way, as the bootstrap handshake requires.
/// </para>
/// <para>
/// The all-zero value (<c>default</c>) is not a valid node id: <see cref="New"/> never returns it,
/// and <see cref="Parse(string)"/> rejects it.
/// </para>
/// </remarks>
[DebuggerDisplay("{ToString(),nq}")]
public readonly struct NodeId : IEquatable<NodeId>, IComparable<NodeId>, IComparable, IParsable<NodeId>
{
    /// <summary>
    /// The environment variable that <see cref="FromEnvironmentOrNew()"/> reads: <c>RAFTMQ_NODE_ID</c>.
    /// </summary>
    public const string EnvironmentVariableName = "RAFTMQ_NODE_ID";

    private readonly ulong _high;
    private readonly ulong _low;

    private NodeId(ulong high, ulong low)
    {
        _high = high;
        _low = low;
    }

    /// <summary>
    /// Creates a new random node id.
    /// </summary>
    /// <returns>A node id that is not the all-zero value.</returns>
    public static NodeId New()
    {
        Span<byte> bytes = stackalloc byte[16];
        NodeId id;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            id = FromBigEndian(bytes);
        }
        while (id.IsDefault);

        return id;
    }

    /// <summary>
    /// Reads the node id from the <c>RAFTMQ_NODE_ID</c> environment variable, or creates a new
    /// random one if the variable is not set.
    /// </summary>
    /// <returns>The configured node id, or a new one.</returns>
    /// <exception cref="FormatException">The variable is set but does not hold a valid node id.</exception>
    public static NodeId FromEnvironmentOrNew() => FromEnvironmentOrNew(EnvironmentVariableName);

    /// <summary>
    /// Reads the node id from the given environment variable, or creates a new random one if the
    /// variable is not set or is empty.
    /// </summary>
    /// <param name="variableName">The name of the environment variable to read.</param>
    /// <returns>The configured node id, or a new one.</returns>
    /// <exception cref="FormatException">The variable is set but does not hold a valid node id.</exception>
    public static NodeId FromEnvironmentOrNew(string variableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variableName);

        var value = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return New();
        }

        if (TryParse(value.Trim(), out var id))
        {
            return id;
        }

        throw new FormatException(
            $"Environment variable {variableName} must hold a non-zero 128-bit node id (32 hexadecimal digits).");
    }

    /// <summary>
    /// Parses a node id from 32 hexadecimal digits, either bare or in the dashed (<c>D</c>) or
    /// braced (<c>B</c>) GUID form, with no surrounding whitespace.
    /// </summary>
    /// <param name="s">The text to parse.</param>
    /// <returns>The parsed node id.</returns>
    /// <exception cref="FormatException"><paramref name="s"/> is not a valid, non-zero node id.</exception>
    public static NodeId Parse(string s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return TryParse(s, out var id)
            ? id
            : throw new FormatException("A node id must be a non-zero 128-bit value written as 32 hexadecimal digits.");
    }

    /// <summary>
    /// Tries to parse a node id from 32 hexadecimal digits, either bare or in the dashed
    /// (<c>D</c>) or braced (<c>B</c>) GUID form, with no surrounding whitespace.
    /// </summary>
    /// <param name="s">The text to parse.</param>
    /// <param name="result">The parsed node id, or <c>default</c> if parsing failed.</param>
    /// <returns><see langword="true"/> if <paramref name="s"/> holds a valid, non-zero node id.</returns>
    public static bool TryParse([NotNullWhen(true)] string? s, out NodeId result)
    {
        result = default;
        if (string.IsNullOrEmpty(s) || char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1]))
        {
            return false;
        }

        // Only the N, D and B forms; Guid.TryParse would also take (...) and {0x...} forms.
        if (!Guid.TryParseExact(s, "N", out var guid)
            && !Guid.TryParseExact(s, "D", out guid)
            && !Guid.TryParseExact(s, "B", out guid))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        _ = guid.TryWriteBytes(bytes, bigEndian: true, out _);
        var id = FromBigEndian(bytes);
        if (id.IsDefault)
        {
            return false;
        }

        result = id;
        return true;
    }

    /// <inheritdoc cref="Parse(string)"/>
    /// <param name="s">The text to parse.</param>
    /// <param name="provider">Ignored; node ids do not depend on culture.</param>
    static NodeId IParsable<NodeId>.Parse(string s, IFormatProvider? provider) => Parse(s);

    /// <inheritdoc cref="TryParse(string?, out NodeId)"/>
    /// <param name="s">The text to parse.</param>
    /// <param name="provider">Ignored; node ids do not depend on culture.</param>
    /// <param name="result">The parsed node id, or <c>default</c> if parsing failed.</param>
    static bool IParsable<NodeId>.TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out NodeId result) =>
        TryParse(s, out result);

    /// <summary>
    /// Returns the node id as 32 lowercase hexadecimal digits.
    /// </summary>
    /// <returns>The text form of the node id.</returns>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{_high:x16}{_low:x16}");

    /// <inheritdoc/>
    public bool Equals(NodeId other) => _high == other._high && _low == other._low;

    /// <inheritdoc/>
    public override bool Equals([NotNullWhen(true)] object? obj) => obj is NodeId other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(_high, _low);

    /// <summary>
    /// Compares two node ids in the lexicographic order of their text form.
    /// </summary>
    /// <param name="other">The node id to compare with.</param>
    /// <returns>A negative number, zero or a positive number as this id sorts before, with or after <paramref name="other"/>.</returns>
    public int CompareTo(NodeId other)
    {
        var high = _high.CompareTo(other._high);
        return high != 0 ? high : _low.CompareTo(other._low);
    }

    /// <inheritdoc/>
    public int CompareTo(object? obj) => obj switch
    {
        null => 1,
        NodeId other => CompareTo(other),
        _ => throw new ArgumentException($"Object must be of type {nameof(NodeId)}.", nameof(obj)),
    };

    /// <summary>Returns whether two node ids are equal.</summary>
    /// <param name="left">The first node id.</param>
    /// <param name="right">The second node id.</param>
    /// <returns><see langword="true"/> if the ids are equal.</returns>
    public static bool operator ==(NodeId left, NodeId right) => left.Equals(right);

    /// <summary>Returns whether two node ids differ.</summary>
    /// <param name="left">The first node id.</param>
    /// <param name="right">The second node id.</param>
    /// <returns><see langword="true"/> if the ids differ.</returns>
    public static bool operator !=(NodeId left, NodeId right) => !left.Equals(right);

    /// <summary>Returns whether one node id sorts before another.</summary>
    /// <param name="left">The first node id.</param>
    /// <param name="right">The second node id.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> sorts before <paramref name="right"/>.</returns>
    public static bool operator <(NodeId left, NodeId right) => left.CompareTo(right) < 0;

    /// <summary>Returns whether one node id sorts before or equals another.</summary>
    /// <param name="left">The first node id.</param>
    /// <param name="right">The second node id.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> sorts before or equals <paramref name="right"/>.</returns>
    public static bool operator <=(NodeId left, NodeId right) => left.CompareTo(right) <= 0;

    /// <summary>Returns whether one node id sorts after another.</summary>
    /// <param name="left">The first node id.</param>
    /// <param name="right">The second node id.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> sorts after <paramref name="right"/>.</returns>
    public static bool operator >(NodeId left, NodeId right) => left.CompareTo(right) > 0;

    /// <summary>Returns whether one node id sorts after or equals another.</summary>
    /// <param name="left">The first node id.</param>
    /// <param name="right">The second node id.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> sorts after or equals <paramref name="right"/>.</returns>
    public static bool operator >=(NodeId left, NodeId right) => left.CompareTo(right) >= 0;

    internal bool IsDefault => _high == 0 && _low == 0;

    /// <summary>Writes the id's 16 bytes, most significant first, as <see cref="FromBigEndian"/> reads them.</summary>
    /// <param name="destination">At least 16 bytes.</param>
    internal void WriteBigEndian(Span<byte> destination)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(destination, _high);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(destination[8..], _low);
    }

    /// <summary>Reads an id from 16 bytes, most significant first.</summary>
    /// <param name="bytes">At least 16 bytes.</param>
    /// <returns>The id.</returns>
    internal static NodeId FromBigEndian(ReadOnlySpan<byte> bytes) =>
        new(
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]));
}
