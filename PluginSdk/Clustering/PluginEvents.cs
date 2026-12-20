#nullable disable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PluginSdk.Clustering
{
    public enum PluginClusterEventKind
    {
        /// <summary>A node (or the World Authority) became ready: <see cref="PluginClusterEvent.Node"/>, Incarnation, Role.</summary>
        NodeUp,

        /// <summary>A node incarnation left the ready set (stopped, restarted, draining or lost its lease).</summary>
        NodeDown,

        /// <summary>The World Authority generation changed: a new WA took over. <see cref="PluginClusterEvent.Generation"/>.</summary>
        WorldAuthorityChanged,

        /// <summary>Deprecated since contract 1.5, use <see cref="UnitAcquired"/>. This node now owns
        /// <see cref="PluginClusterEvent.Partition"/> at <see cref="PluginClusterEvent.Generation"/>. For a unit the
        /// provider raises it after <see cref="UnitAcquired"/>, with the unit id in Partition and the unit epoch in
        /// Generation, so a plugin built before 1.5 keeps working; handle one of the two.</summary>
        PartitionAcquired,

        /// <summary>Deprecated since contract 1.5, use <see cref="UnitLost"/>. This node no longer owns
        /// <see cref="PluginClusterEvent.Partition"/>; raised for a unit after <see cref="UnitLost"/>.</summary>
        PartitionLost,

        /// <summary>Contract 1.5: this node now simulates <see cref="PluginClusterEvent.Unit"/> (a connected grid group)
        /// at unit epoch <see cref="PluginClusterEvent.Generation"/>, and may change and persist its grids.</summary>
        UnitAcquired,

        /// <summary>Contract 1.5: this node no longer simulates <see cref="PluginClusterEvent.Unit"/> (it flipped to
        /// another node, was unloaded, or ended).</summary>
        UnitLost,
    }

    /// <summary>A change in the cluster, raised on the game thread (T-0256).</summary>
    public sealed class PluginClusterEvent
    {
        public PluginClusterEventKind Kind { get; set; }
        public string Node { get; set; }
        public long Incarnation { get; set; }

        /// <summary>"Regular" or "WorldAuthority" for node events.</summary>
        public string Role { get; set; }
        public ulong Partition { get; set; }

        /// <summary>Contract 1.5: the unit of a unit event, 0 otherwise.</summary>
        public long Unit { get; set; }
        public long Generation { get; set; }

        public override string ToString() =>
            Kind
            + " node="
            + Node
            + " incarnation="
            + Incarnation
            + " role="
            + Role
            + " partition="
            + Partition
            + " unit="
            + Unit
            + " generation="
            + Generation;
    }

    /// <summary>Optional provider capability: cluster events and the live node roster.</summary>
    public interface IPluginClusterEventProvider
    {
        /// <summary>Raised on the game thread.</summary>
        event Action<PluginClusterEvent> ClusterEvent;

        /// <summary>The ready nodes and the WA now, from the registry.</summary>
        Task<IReadOnlyList<PluginNodeInfo>> NodesAsync(CancellationToken cancellationToken);
    }
}
