namespace RaftMq.Transport;

/// <summary>
/// A message a transport received from the broker, handed to <see cref="TransportContext.OnMessage"/>.
/// </summary>
/// <remarks>
/// The engine keeps the payload after the callback returns, so the transport must not reuse or
/// return its buffer to a pool.
/// </remarks>
/// <param name="Payload">The serialized envelope, as the sender passed it to the transport.</param>
public readonly record struct InboundMessage(ReadOnlyMemory<byte> Payload);
