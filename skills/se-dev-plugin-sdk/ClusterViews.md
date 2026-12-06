# Cluster Views: Players, Positions, Where an Entity Lives, and What Covers a Point

Three read-only views on `PluginClusterClient` answer the questions a plugin otherwise could only
answer for its own process: who is online anywhere, where they are, and whether this process may
change a given entity. A fourth call, [`LocatePointAsync`](#locatepointasync), says which partition
covers a point in space, so a plugin can act there on the right node. Together with
`ResolveOwnerAsync` and `Context.OwnedPartitions` ([SharedState.md](SharedState.md)) they cover
"where is it, and who may touch it".

```csharp
var cluster = PluginCluster.ForPlugin("my.plugin");

foreach (var player in cluster.OnlinePlayers() ?? Array.Empty<PluginPlayerInfo>())
    Log.Info($"{player.Name} on {player.Node}");

var placement = cluster.LocateEntity(gridId);
if (placement?.Residence == PluginEntityResidence.Local)
    Rename(gridId);                                  // this process owns it
else if (placement?.Residence == PluginEntityResidence.Absent)
{
    // Not here. Ask the node that has it, e.g. through a request to its partition owner, or
    // BroadcastAsync (Broadcast.md) when the partition is not known.
}
```

| Call | Cluster | Plain server |
|---|---|---|
| `OnlinePlayers()` | Every player on every node, with `Node`; the World Authority's merged list as this process last received it (about 1-2 s behind). | This process's players, `Node = "standalone"`. |
| `PlayerPositions()` | Every online player: the controlled entity, else the character, else the player position; same staleness. Join with `OnlinePlayers()` on `IdentityId` for the node. | Local players. |
| `LocateEntity(id)` | This process's view of the entity: see below. | `Local` when the entity exists, else `Absent`; `Partition` is 0. |

All three are **game-thread calls**. They return **null** only in a cluster process whose cluster build
offers no views: that means *unknown*, never "nobody" - an empty list is the real answer "no players".
Bots are not players; cameras that keep an area awake are not positions.

## `LocateEntity`

Pass any entity id of a grid (a block's or subgrid's resolves to the top-level grid) or a character.
`EntityId` in the answer is the top-level entity.

| `Residence` | Meaning | May the plugin change it? |
|---|---|---|
| `Local` | In a partition this node owns and simulates. | Yes. `Partition` names it; `ResolveOwnerAsync` on it gives the fence for a fenced write. |
| `Frozen` | Owned here but mid-handover (leaving, or arriving and not yet committed). | Not now: the change may be lost with the copy that loses. Retry shortly. |
| `Unowned` | Exists here but in no partition this node owns (just spawned and not yet swept into one, or a copy). | No persisted changes. |
| `Absent` | Not in this process. On a cluster it is on another node, or nowhere. | No. |

The World Authority simulates no grids, so everything is `Absent` or `Unowned` there. There is no
cluster-wide "which node has entity X" lookup: a node knows only its own partitions. For players, use
the `Node` from `OnlinePlayers()`; for a known partition, `ResolveOwnerAsync`.

## `LocatePointAsync`

To act at a point in space (create a grid, inspect an area), a plugin on a cluster must act on the
node that simulates that space. `LocatePointAsync` says which partition covers the point and who
owns it.

```csharp
var at = await cluster.LocatePointAsync(position);
if (at.Code != PluginResultCode.Success)
    return;                                  // Unsupported on an older cluster; Unavailable, Timeout: retry
switch (at.Coverage)
{
    case PluginPointCoverage.Online:         // act on the covering partition's node
        await cluster.RequestAsync(at.Target, "spawn", payload, operationId, TimeSpan.FromSeconds(10));
        break;
    case PluginPointCoverage.None:           // empty space: any node may create the grid, this one too
        MyAPIGateway.Utilities.InvokeOnGameThread(() => Spawn(position));
        break;
    case PluginPointCoverage.Offline:        // no node simulates it now: retry later or pick another point
        break;
}
```

| `Coverage` | Cluster | Plain server |
|---|---|---|
| `Online` | An online partition covers the point. `Partition` and `Node` name it and its owner; `Target` is the partition, ready for `RequestAsync`, which delivers to its owner. | Always: `Node = "standalone"`, `Partition` 0; `Target` reaches this process. |
| `Offline` | An offline partition covers the point: no node simulates that space now. `Partition` names it; `Target` is null. | Never. |
| `None` | No partition covers the point. Any node may act there: a grid created in empty space is placed in a partition by the cluster afterwards, like any new grid. | Never. |
| `Unknown` | No answer: `Code` says why. | Only for an `Invalid` position. |

What a caller can rely on:

- **"Covers"** means the point is inside the partition's envelope, the space around its grids that
  the cluster simulates together. The exact envelope rule is the cluster provider's: do not
  reimplement it. When envelopes overlap, the answer names one partition.
- **A snapshot.** The answer is the cluster's last view of its partitions; how fresh it is depends
  on the cluster provider. It can be stale by the time the plugin acts: partitions move, merge,
  split and go offline. A request to a partition that has gone fails (`Unavailable`); locate
  again. Ownership changes are fine: the request goes to whoever owns the partition when it is sent.
- **`Code` first.** Anything but `Success` means no answer, and `Coverage` is `Unknown`:
  `Unsupported` (this cluster build has no lookup), `Unavailable`, `Timeout`, or `Invalid` (a
  position with a NaN or infinite coordinate). The call never throws.
- **Any thread.** It is asynchronous, since the cluster provider may ask a remote service, and need
  not run on the game thread; but the code after the `await` may run off it: touch the world
  through a request handler (which runs on the game thread) or `InvokeOnGameThread`.
- **New in PluginSdk contract 1.4** (Magnetar after v2.4.3.15). A plugin that must still build
  against an older Magnetar guards the call with `#if PLUGIN_SDK_1_4` (see [Platform.md](Platform.md)).
