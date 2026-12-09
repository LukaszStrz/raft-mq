using RaftMq.Messages;

namespace RaftMq.Serialization;

/// <summary>
/// The envelope fields a receiver checks before it reads the body: see
/// <see cref="IMessageSerializer.ReadHeader"/>.
/// </summary>
/// <param name="Version">The sender's protocol version.</param>
/// <param name="Cluster">The cluster name.</param>
/// <param name="From">The sender.</param>
public readonly record struct EnvelopeHeader(ProtocolVersion Version, string Cluster, NodeId From);
