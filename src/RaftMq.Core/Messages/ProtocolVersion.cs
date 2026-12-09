using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace RaftMq.Messages;

/// <summary>
/// The raft-mq wire protocol version, <c>major.minor</c>: the envelope's <c>v</c> field. All nodes
/// of a cluster must run the same version; a receiver drops messages with any other version.
/// </summary>
public readonly struct ProtocolVersion : IEquatable<ProtocolVersion>
{
    /// <summary>
    /// Creates a protocol version.
    /// </summary>
    /// <param name="major">The major version.</param>
    /// <param name="minor">The minor version.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="major"/> or <paramref name="minor"/> is negative.</exception>
    public ProtocolVersion(int major, int minor)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        Major = major;
        Minor = minor;
    }

    /// <summary>
    /// Gets the version this library speaks: 1.0.
    /// </summary>
    public static ProtocolVersion Current { get; } = new(1, 0);

    /// <summary>
    /// Gets the major version.
    /// </summary>
    public int Major { get; }

    /// <summary>
    /// Gets the minor version.
    /// </summary>
    public int Minor { get; }

    /// <summary>
    /// Parses a version in <c>major.minor</c> form, such as <c>1.0</c>.
    /// </summary>
    /// <param name="text">The text to parse.</param>
    /// <returns>The parsed version.</returns>
    /// <exception cref="FormatException"><paramref name="text"/> is not in <c>major.minor</c> form.</exception>
    public static ProtocolVersion Parse(string text) =>
        TryParse(text, out var version)
            ? version
            : throw new FormatException($"'{text}' is not a protocol version in major.minor form.");

    /// <summary>
    /// Tries to parse a version in <c>major.minor</c> form, such as <c>1.0</c>. Signs, whitespace and
    /// extra components are rejected.
    /// </summary>
    /// <param name="text">The text to parse.</param>
    /// <param name="version">The parsed version, or <c>default</c> if parsing failed.</param>
    /// <returns><see langword="true"/> if <paramref name="text"/> was parsed.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out ProtocolVersion version)
    {
        version = default;
        if (text is null)
        {
            return false;
        }

        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0
            || !TryParsePart(text.AsSpan(0, dot), out var major)
            || !TryParsePart(text.AsSpan(dot + 1), out var minor))
        {
            return false;
        }

        version = new ProtocolVersion(major, minor);
        return true;
    }

    /// <inheritdoc/>
    public bool Equals(ProtocolVersion other) => Major == other.Major && Minor == other.Minor;

    /// <inheritdoc/>
    public override bool Equals([NotNullWhen(true)] object? obj) => obj is ProtocolVersion other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Major, Minor);

    /// <summary>
    /// Returns the version as <c>major.minor</c>.
    /// </summary>
    /// <returns>The text form of the version.</returns>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}");

    /// <summary>Returns whether two versions are equal.</summary>
    /// <param name="left">The first version.</param>
    /// <param name="right">The second version.</param>
    /// <returns><see langword="true"/> if the versions are equal.</returns>
    public static bool operator ==(ProtocolVersion left, ProtocolVersion right) => left.Equals(right);

    /// <summary>Returns whether two versions differ.</summary>
    /// <param name="left">The first version.</param>
    /// <param name="right">The second version.</param>
    /// <returns><see langword="true"/> if the versions differ.</returns>
    public static bool operator !=(ProtocolVersion left, ProtocolVersion right) => !left.Equals(right);

    private static bool TryParsePart(ReadOnlySpan<char> part, out int value)
    {
        value = 0;
        if (part.IsEmpty)
        {
            return false;
        }

        foreach (var c in part)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
