# Cluster Events: Nodes, the World Authority and Unit Ownership

`PluginClusterClient.ClusterEvent` reports changes in the cluster around the plugin, and
`NodesAsync()` lists the processes that make it up right now.

```csharp
var cluster = PluginCluster.ForPlugin("my.plugin");
cluster.ClusterEvent += change =>
{
    switch (change.Kind)
    {
        case PluginClusterEventKind.NodeDown: Forget(change.Node, change.Incarnation); break;
        case PluginClusterEventKind.UnitLost: StopWorkIn(change.Unit); break;
    }
};
IReadOnlyList<PluginNodeInfo> nodes = await cluster.NodesAsync();   // node, incarnation, role
```

| Kind | Raised on | Carries | Source and latency |
|---|---|---|---|
| `NodeUp` | every subscribed process | `Node`, `Incarnation`, `Role` | Registry roster, polled every 5 s while someone subscribes. |
| `NodeDown` | every subscribed process | the incarnation that left | Same poll. A node leaves the ready set when it stops, drains, restarts or loses its lease, so a crash shows once its lease expires. |
| `WorldAuthorityChanged` | every process | `Generation` | The node's registry heartbeat (sub-second to a few seconds). |
| `UnitAcquired` (contract 1.5) | the node that now simulates it | `Unit`, `Generation` (the unit epoch) | This node's units, checked every 250 ms. A flip to this node, a load and a regroup that makes a new unit all acquire. |
| `UnitLost` (contract 1.5) | the node that simulated it | `Unit`, the last `Generation` | Same: a flip away, an unload or the unit's end. |
| `PartitionAcquired` (deprecated) | the node that now owns it | `Partition`, `Generation` | Partition ownership, and every unit again with the unit id in `Partition`, right after its `UnitAcquired`, for plugins built before 1.5. |
| `PartitionLost` (deprecated) | the node that owned it | `Partition`, the last `Generation` | Same, after `UnitLost`. |

- **Game thread.** Every event is raised on the game thread; an observer that throws is skipped without
  affecting other plugins.
- **Changes only.** The first roster after subscribing is taken silently, so a subscriber does not get a
  `NodeUp` for every node already there: read `NodesAsync()` for the starting state.
- **A restart is two events:** `NodeDown` for the old incarnation and `NodeUp` for the new one. Key state
  by (node, incarnation).
- **One of the two.** A plugin built against 1.5 handles `UnitAcquired`/`UnitLost` and ignores the
  partition events, which repeat them for older plugins. `Context.OwnedUnits` lists the units this node
  simulates (unit id to epoch); the deprecated `Context.OwnedPartitions` lists them too.
- **Events are hints, not fences.** Before writing on behalf of a unit, resolve its owner fence with a
  `PluginTargetKind.Unit` target (`Unit` set); the deprecated `Partition` kind with the unit id in
  `Partition` resolves the same owner ([SharedState.md](SharedState.md)). An event can arrive after the fact it reports has changed again.
- `ContextChanged` still fires on any change of this node's context; the events say what changed.

## Plain dedicated server

No event is ever raised. `NodesAsync()` returns the one process, `"standalone"`. In a cluster process
whose cluster build has no event support, or while the registry cannot be reached, `NodesAsync()`
returns null (unknown), never an empty list.
