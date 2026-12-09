using RaftMq.Messages;

namespace RaftMq.Serialization;

/// <summary>
/// Turns an <see cref="Envelope"/> into the bytes a transport carries, and back.
/// </summary>
/// <remarks>
/// <para>
/// The default is <see cref="JsonMessageSerializer"/>. Every node of a cluster must use the same
/// serializer. Implementations must be thread-safe: the engine reads messages from many threads at once.
/// </para>
/// <para>
/// Payloads come from the broker, so they are untrusted. A malformed payload must surface as a
/// <see cref="FormatException"/>, never as another exception type.
/// </para>
/// </remarks>
public interface IMessageSerializer
{
    /// <summary>
    /// Serializes an envelope and its body.
    /// </summary>
    /// <param name="envelope">The envelope to serialize.</param>
    /// <returns>The payload to hand to the transport.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="envelope"/> is null.</exception>
    byte[] Serialize(Envelope envelope);

    /// <summary>
    /// Reads only the fields a receiver checks before it trusts the rest of the payload: the
    /// protocol version, the cluster name and the sender. It must not depend on the body's format,
    /// so it also works on a message from another protocol version.
    /// </summary>
    /// <param name="payload">A payload produced by <see cref="Serialize"/>, possibly by another version.</param>
    /// <returns>The envelope's header fields.</returns>
    /// <exception cref="FormatException">The payload does not hold a readable header.</exception>
    EnvelopeHeader ReadHeader(ReadOnlyMemory<byte> payload);

    /// <summary>
    /// Deserializes a whole envelope and its body.
    /// </summary>
    /// <param name="payload">A payload produced by <see cref="Serialize"/>.</param>
    /// <returns>The envelope.</returns>
    /// <exception cref="FormatException">The payload is not a valid envelope.</exception>
    Envelope Deserialize(ReadOnlyMemory<byte> payload);
}
