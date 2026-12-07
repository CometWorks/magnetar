# Grid Removal: Take Grids Out of the World for Good

A plugin that moves grids out of the world (a hangar, an impound, a sale, a cleanup into storage) closes them
and writes its own record of where they went. In a cluster, a node saves each partition about once a minute.
If the node dies after the plugin closed the grids but before that save, the partition comes back from the
older save, grids included, while the plugin's record says they are stored: the grids now exist twice.

Tombstones close that window. The plugin's own [global command](GlobalCommands.md) tombstones the grid ids on
the World Authority. Once a save holds the tombstones, every node closes a grid with one of those ids when a
load or an import brings it back.

```csharp
var cluster = PluginCluster.ForPlugin("my.plugin");

// World Authority (and plain server): the store command tombstones the grids it names, unless it is a cancel.
cluster.RegisterGlobalCommand("store", payload =>
{
    var request = StoreRequest.Parse(payload);
    if (!request.Cancel)
        cluster.TombstoneGrids(request.GridIds);
    return null;
});

// 1. The node that holds the grids, game thread, all in one frame: capture, stage, close.
Guid op = Guid.NewGuid();
Hangar.Stage(op, player, Blueprint.Capture(grids));    // durable, not listed for the player yet
if (cluster.CloseGridsForRemoval(ids) != PluginResultCode.Success)
{
    Hangar.Unstage(op);                                // nothing was closed
    return;
}

// 2. Off the game thread: record the tombstones, then wait until a save holds them.
byte[] store = StoreRequest.Store(ids);
var stored = await cluster.ExecuteGlobalAsync("store", store, op, TimeSpan.FromSeconds(10));
if (stored.Code == PluginResultCode.Invalid)           // the command failed (a cap): nothing was tombstoned
{
    Restore(op);
    return;
}
var saved = await cluster.UntilGlobalCommandSavedAsync("store", op, TimeSpan.FromSeconds(30));
if (saved.Code == PluginResultCode.Success)
    Hangar.Commit(op);                                 // 3. list the ship for the player
// Anything else: send the same "store" again with the same id, then wait again. Or give up (below).
```

To give up while the process that closed the grids still runs (the World Authority stays unreachable), cancel
the operation: the same command and id with another payload.

```csharp
var cancel = await cluster.ExecuteGlobalAsync("store", StoreRequest.Cancel(), op, TimeSpan.FromSeconds(10));
if (cancel.Code == PluginResultCode.Success)
    Restore(op);    // the cancel holds the id: the store can never land. Paste the capture back.
else if (cancel.Code == PluginResultCode.Conflict)
    { /* the store landed first: wait for its save and commit */ }
```

## What the plugin is promised

- **Close first.** Capture, stage and close in the same game-thread frame, so nothing changes the grids
  between the capture and the close. The tombstones come after.
- **`CloseGridsForRemoval`** closes the grids only if every one is `Local` on this node (see
  [ClusterViews.md](ClusterViews.md)), and closes none otherwise (`Fenced`). Name every grid of a connected
  group (rotors, pistons, connectors), at most `PluginGridTombstones.MaxGrids` (256). `Unsupported` means
  this server can't tombstone: don't remove the grids this way there.
- **`TombstoneGrids`** works only inside this plugin's global command handler, on the World Authority. It takes
  effect when the handler returns; a handler that throws tombstones nothing. A cap refusal fails the command
  (`Invalid`), after the handler ran, so keep other world changes out of a handler that tombstones. The World
  Authority can't see grids, so it can't check the ids: tombstone only grids you closed with
  `CloseGridsForRemoval`.
- **`ExecuteGlobalAsync` answers `Success`:** the tombstones are recorded but not saved yet, and no node acts on
  them.
- **`UntilGlobalCommandSavedAsync` answers `Success`:** a recoverable global save holds the tombstones. From
  then on, a node that loads or imports a partition closes a tombstoned grid as part of the load, and a live
  one within seconds. Commit now.
- **`NotFound`, or no definitive answer:** the store may not have landed, or a World Authority crash lost it.
  Send the same command again with the same id and payload, and wait again. That rolls the removal forward.
- **Cancel** holds the id only while the World Authority's command ledger remembers it (the 4096 most recent
  global operations of the cluster). Cancel promptly, never for an old operation.
- **Restoring** is a paste of the capture with new entity ids, so anything keyed to the old ids (GPS markers,
  scripts, plugin state) doesn't follow. Something may now block the original place: have a fallback
  position. Restore only from the process that closed the grids, while it still runs. After a restart the
  grids may already be back from the partition's older save, so a paste would duplicate them.
- **After a restart:** for each staged operation, wait for its save. `Success`: commit. Otherwise send the
  command again with the same id and payload. Grids that an older save brought back close once the
  tombstones are saved.
- **Tombstones last at least a day**, and are dropped after that once the partition that held the grid has a
  recoverable save taken after the removal, with a hard maximum. Only an older save, such as an admin
  restoring a backup, can bring a grid back after that.
- **New entity ids** for a grid you bring back: a grid that returns under a tombstoned id is closed.
- **Caps** on tombstones per plugin and in total; a command over a cap answers `Invalid`.
- A node crash rolls back everything since the partition's last save except the plugin's own records. A
  capture taken after that save can hold cargo the rollback also returns elsewhere, as with any external
  record.
- New in PluginSdk contract 1.4 (Magnetar after v2.4.3.15). A plugin that must still build against an older
  Magnetar guards the calls with `#if PLUGIN_SDK_1_4` (see [Platform.md](Platform.md)).

## Plain dedicated server

`TombstoneGrids` writes the tombstones to a file next to the plugin store before the command answers, and
the first frame after a world loads closes every tombstoned grid. So a crash before the next world save does
not bring the grids back. `UntilGlobalCommandSavedAsync` answers at once. A tombstone lasts a day, then until
a world save newer than it is written (a week at most). The caps are 4096 per plugin and 16384 in total.
Without the launcher's plugin store, `CloseGridsForRemoval` answers `Unavailable`.

## For cluster providers

Tombstones are the optional `IPluginClusterGridTombstoneProvider`. Implement it on every process of a build
that supports them: `CloseGridsForRemoval` answers `Unsupported` on a node whose provider lacks it.

- **`TombstoneGrids(plugin, gridIds)`** is called on the World Authority's game thread, inside the ledger's run
  of one of that plugin's global commands: after its handler returned, before the outcome is recorded. The
  ids come sorted and distinct, 1 to 256. Add them so the global save that holds that ledger entry holds them
  too: `IPluginDurableGlobalCommandLedger.UntilSavedAsync` answers `Success` only once they are saved. All or
  none: throw when a cap per plugin or in total would be exceeded. Show the counts in the admin API.
- **Publish** tombstones to the nodes only once a recoverable save holds them.
- **Every regular node** keeps its own copy of the set. It closes a tombstoned grid when it loads or imports a
  partition, checking against that copy (no call to the World Authority), and sweeps its live grids when a
  newer set arrives. Grids frozen for a handover or an import activation are skipped and handled once they
  settle. Ship storage can share the set and the sweep inside the cluster.
- **Lifetime:** drop a tombstone once the partition that held the grid has a recoverable save taken after the
  tombstone was saved. Never drop one before 24 hours; always drop it by a hard maximum.
- **Cancel** is the command ledger's: a cancel holds the operation id only while the ledger remembers it.
