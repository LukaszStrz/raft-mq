namespace RaftMq.Transport.InMemory;

/// <summary>
/// Addresses one node's inbox on a hub. Like a broker queue name, it includes the cluster, so
/// the same node id may be live in two different clusters.
/// </summary>
internal readonly record struct InboxKey(string Cluster, NodeId Node);
