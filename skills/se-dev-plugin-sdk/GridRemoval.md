# Grid Removal: Take Grids Out of the World for Good

A plugin that moves grids out of the world (a hangar, an impound, a sale, a cleanup into storage) closes them
and writes its own record of where they went. In a cluster, a node saves each partition about once a minute.
If the node dies after the plugin closed the grids but before that save, the partition comes back from the
older save, grids included, while the plugin's record says they are stored: the grids now exist twice.

`RecordGridRemovalAsync` closes that window. It records the removal on the World Authority and tombstones the
grid ids before the plugin closes anything. From then on, any node that brings one of those grids back from
an older save closes it again.

```csharp
var cluster = PluginCluster.ForPlugin("my.plugin");

// 1. Capture what the plugin needs to restore the grids, staged under the operation id (not listed yet).
Guid op = Guid.NewGuid();
Hangar.Stage(op, player, Blueprint.Capture(grids));

// 2. Record the removal: every grid that goes, subgrids included, and a small record of the plugin's own.
long[] ids = grids.Select(grid => grid.EntityId).ToArray();
PluginResult result;
for (int attempt = 1; ; attempt++)
{
    result = await cluster.RecordGridRemovalAsync(ids, BitConverter.GetBytes(player), op, TimeSpan.FromSeconds(30));
    if (result.Code is not (PluginResultCode.Timeout or PluginResultCode.Unavailable
            or PluginResultCode.Fenced or PluginResultCode.Capacity)
        || attempt == 5)
        break;
    await Task.Delay(TimeSpan.FromSeconds(5));          // then again with the SAME id
}
switch (result.Code)
{
    case PluginResultCode.Success:
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        MyAPIGateway.Utilities.InvokeOnGameThread(() => { try { Close(grids); } finally { closed.SetResult(true); } });
        await closed.Task;                              // 3. closed, on the game thread
        Hangar.Commit(op);                              // 4. list the grids for the player
        await cluster.ConfirmGridRemovalAsync(op);      // 5. done
        break;
    case PluginResultCode.Conflict:                     // the id was used with other grids or another record
    case PluginResultCode.Invalid:                      // outside the limits
    case PluginResultCode.Unsupported:                  // nothing was recorded
        Hangar.Unstage(op);
        break;
    default:                                            // still unknown: keep the staged data (recovery below)
        break;
}

// At start and now and then: finish what a crash interrupted. Null is unknown: try again later.
var unconfirmed = await cluster.UnconfirmedGridRemovalsAsync();
foreach (var removal in unconfirmed ?? Array.Empty<PluginGridRemoval>())
{
    Hangar.Commit(removal.OperationId);                 // idempotent; removal.Record names the player
    await cluster.ConfirmGridRemovalAsync(removal.OperationId);
}
// A staged operation that is still unknown: send its RecordGridRemovalAsync again, with the same id.
```

Resending settles an unknown removal, but with the capture taken before it. If the process died between
staging and sending, the grids lived on and may have changed since (a player ground blocks off): the
resend closes what is left, and the commit restores the older capture. Keep the window from capture to
send short, with nothing awaited in between.

## What the plugin is promised

- **Success** means a recoverable global save on the World Authority holds the removal and its tombstones.
  From then on, for at least a day, no node keeps a grid with one of those ids: a node that loads or
  imports a partition closes its tombstoned grids before `LocateEntity` reports them `Local`, and closes
  any that is still live within seconds of learning a newer tombstone. A Success cannot be undone.
- **Order:** capture, record, close, commit, confirm. Before the call nothing is promised. Once the call is
  sent, the grids may close at any moment, even before the answer, because the World Authority may already
  hold the removal. So capture everything first.
- **The node dies after the answer, before or after it closes the grids:** the partition comes back from its
  last save with the grids, and the node that loads it closes them. The removal stays unconfirmed.
- **The plugin dies after the answer, before its own record is written:** `UnconfirmedGridRemovalsAsync`
  lists the removal with its record until the plugin confirms it. Finish it from there.
- **The answer is lost** (`Timeout`, `Unavailable`, `Fenced`): the removal may or may not be recorded, and
  the grids may close at any moment. Retry with the same id until it answers `Success` or `Conflict`. There
  is no cancel. `Capacity` means nothing was recorded (the World Authority is busy, or the plugin holds too
  many unconfirmed removals): finish those, then retry.
- **Once per operation id:** a repeat with the same grid ids (in any order, duplicates ignored) and the same
  record answers `Success` and records nothing new; other ids or another record is `Conflict`. The id is
  remembered at least as long as its tombstones.
- **Tombstones last at least a day** after the answer. A save from before the removal that loads later than
  that brings the grids back: a partition that stays unloaded for over a day after a node crash, or an admin
  restoring an old backup.
- **Restore with new entity ids.** Pasting a blueprint gives new ids by default. A grid that comes back under
  a tombstoned id is closed.
- **Every grid of a connected group, each listed** (rotors, pistons, connectors). A subgrid left out is
  not tombstoned. The call does not check that the grids exist or live on this node.
- **Limits:** at most `PluginGridRemoval.MaxGrids` (256) grids and `MaxRecordBytes` (4096) of record. The
  record is a reference to the plugin's data, not the data.
- **The list holds only saved removals:** those a recoverable global save holds, so a listed removal is
  safe to finish. Every process of the plugin sees the same list, so the process that recorded a removal
  may be finishing it at the same time. Finish idempotently.
- **Confirm is not durable.** A World Authority crash can list a confirmed removal again.
- **Unsupported** in a cluster build without grid removal, and `UnconfirmedGridRemovalsAsync` returns null
  there or when the World Authority can't be reached. Null means unknown, not "none".
- The calls are new in PluginSdk contract 1.4 (Magnetar after v2.4.3.15). A plugin that must still build
  against an older Magnetar guards them with `#if PLUGIN_SDK_1_4` (see [Platform.md](Platform.md)).

## Plain dedicated server

No other process can bring a grid back, so the call answers at once. Removals are kept in memory until
confirmed, and a confirmed id is forgotten. There are no tombstones and no sweep. It is not crash-safe: a
crash before the next world save reloads the grids while the plugin's own record stays, as without this
call.

## For cluster providers

Grid removal is the optional `IPluginClusterGridRemovalProvider`. The SDK checks the arguments and passes
the ids sorted and distinct (1 to 256) and the record copied, never null (at most 4096 bytes).

- **`RecordGridRemovalAsync`** runs on the World Authority under (plugin, operation id). If that id is
  known, answer `Success` when the ids and record are equal and `Conflict` otherwise, changing nothing.
  Otherwise record the removal (plugin, ids, record, time) and add the ids to the tombstone set. Answer
  only once a recoverable global save holds both, as `IPluginDurableGlobalCommandLedger.UntilSavedAsync`
  waits for a global command ([GlobalCommands.md](GlobalCommands.md#durability)): ask for the save, let
  concurrent removals share it, and fail (`Unavailable`) when this World Authority can no longer get it. Remember the id at least as long
  as its tombstones, apart from the global command ledger's window. Answer `Conflict`, `Invalid`,
  `Unsupported` or `Capacity` only when nothing was recorded; `Capacity` fits a plugin that holds too many
  unconfirmed removals.
- **Tombstones** are one cluster-wide set of entity ids. The same id from several removals or plugins is
  kept until the latest expiry. Keep each at least 24 hours after its `Success`, in the global save.
- **Every regular node** holds the World Authority's set before it activates a partition after it starts
  or reconnects. It closes a tombstoned grid when it loads or imports a partition, before `LocateEntity`
  reports the grid `Local`, and sweeps its live grids within seconds of receiving a newer set. Grids frozen
  for a handover or an import activation are skipped and handled once they settle, on whichever node keeps
  them.
- **`UnconfirmedGridRemovalsAsync`** answers from the World Authority's own state (not a replica): only that
  plugin's removals a recoverable global save holds (those that would answer `Success`), oldest first.
  **`ConfirmGridRemovalAsync`** drops one from that list (`Success` when it is not there) and needs no
  save. Neither touches tombstones.
- Don't implement the interface where a removal cannot survive the loss of the World Authority, or where
  nodes cannot close tombstoned grids.
