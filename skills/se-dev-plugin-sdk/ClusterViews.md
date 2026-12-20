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
| `Local` | In a unit (or partition) this node owns and simulates. | Yes. `Unit` (contract 1.5) names its unit, and the deprecated `Partition` gives the same id; `ResolveOwnerAsync` with a `Unit` target gives the fence for a fenced write. |
| `Frozen` | Owned here but mid-handover (leaving, or arriving and not yet committed). | Not now: the change may be lost with the copy that loses. Retry shortly. |
| `Unowned` | Exists here but in no partition this node owns (just spawned and not yet swept into one, or a copy). | No persisted changes. |
| `Absent` | Not in this process. On a cluster it is on another node, or nowhere. | No. |

The World Authority simulates no grids, so everything is `Absent` or `Unowned` there. There is no
cluster-wide "which node has entity X" lookup: a node knows only its own partitions. For players, use
the `Node` from `OnlinePlayers()`; for a known partition, `ResolveOwnerAsync`.

## `LocatePointAsync`

To act at a point in space (create a grid, inspect an area), a plugin on a cluster must act on the
node that simulates that space. `LocatePointAsync(position, radius)` says which partition covers the
sphere of `radius` around `position` and who owns it. Pass the bounding radius of the grid you will
create (0 for a point): the cluster groups grids by their spheres, so a large grid near a partition
belongs to it before its centre is inside.

```csharp
var at = await cluster.LocatePointAsync(position, gridRadius);
if (at.Code != PluginResultCode.Success)
    return;                                  // Unsupported on an older cluster; otherwise retry later
switch (at.Coverage)
{
    case PluginPointCoverage.Online:         // act on the covering partition's node
        await cluster.RequestAsync(at.Target, "spawn", payload, operationId, TimeSpan.FromSeconds(10));
        break;
    case PluginPointCoverage.None:           // no partition known there: a regular node may create the grid
        if (cluster.Context.Role != "WorldAuthority")      // the WA simulates no grids: it asks a regular node
            MyAPIGateway.Utilities.InvokeOnGameThread(() => Spawn(position));
        break;
    case PluginPointCoverage.Offline:        // no node simulates it now: retry later or pick another point
        break;
}
```

| `Coverage` | Cluster | Plain server |
|---|---|---|
| `Online` | An online unit or partition covers the point. `Unit` (contract 1.5) or `Partition` and `Node` name it and its owner; `Target` is a `Unit` target for a unit, ready for `RequestAsync`, which delivers to its owner. | Always: `Node = "standalone"`, `Partition` 0; `Target` reaches this process. |
| `Offline` | An offline partition covers the point: no node simulates that space now. `Partition` names it; `Target` is null. | Never. |
| `None` | No partition is known to cover it. A regular node may create the grid (not the World Authority, which simulates no grids); the cluster places it in a partition afterwards, like any new grid. | Never. |
| `Unknown` | No answer: `Code` says why. | Only for `Invalid` input. |

What a caller can rely on:

- **"Covers"** means the sphere touches the partition's envelope, the space around its grids that
  the cluster simulates together. The exact envelope rule is the cluster provider's: do not
  reimplement it. When envelopes overlap, the answer names one partition.
- **A snapshot.** The answer is the cluster's last view of its partitions, up to 15 s old on a
  cluster, `None` included. It can be stale by the time the plugin acts: partitions move, merge,
  split and go offline. A request to a partition that has gone fails (`Unavailable`); locate
  again. Ownership changes are fine: the request goes to whoever owns the partition when it is sent.
- **`Code` first.** Anything but `Success` means no answer, and `Coverage` is `Unknown`:
  `Unsupported` (this cluster build has no lookup), `Unavailable`, `Timeout`, `Fenced` (this node
  is not serving), `Capacity` (this plugin's call budget is spent), or `Invalid` (a non-finite
  position, or a radius that is negative or not finite). The call never throws. `Unavailable` can
  last minutes on a cluster (a registry restart, no partition report yet): retry with a back-off,
  not in a tight loop.
- **Any thread.** It is asynchronous, since the cluster provider may ask a remote service, and need
  not run on the game thread; but the code after the `await` may run off it: touch the world
  through a request handler (which runs on the game thread) or `InvokeOnGameThread`.
- **New in PluginSdk contract 1.4** (Magnetar after v2.4.3.16). A plugin that must still build
  against an older Magnetar guards the call with `#if PLUGIN_SDK_1_4` (see [Platform.md](Platform.md)).
