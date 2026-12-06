# Global Commands: Run Once, Cluster-Wide

`ExecuteGlobalAsync` runs a plugin command on the World Authority **once per operation id**. A caller that
times out, loses its node or is retried by a player can send the same command again with the same id and
get the first outcome back, without the command running twice. Use it for grants, payouts, unique
names, one-off world events: anything where twice is a bug.

```csharp
var cluster = PluginCluster.ForPlugin("my.plugin");

// On the World Authority (and on a plain server): serve the command.
cluster.RegisterGlobalCommand("reward", payload =>
{
    var claim = Claim.Parse(payload);
    Bank.Credit(claim.Player, claim.Amount);        // runs once per operation id (see Durability)
    return Encoding.UTF8.GetBytes("ok");
});

// Anywhere: ask for it. Keep the id with the thing it is for, so a retry reuses it.
var result = await cluster.ExecuteGlobalAsync("reward", claimBytes, claim.OperationId, TimeSpan.FromSeconds(10));
switch (result.Code)
{
    case PluginResultCode.Success:  /* result.Payload - now or from an earlier run */ break;
    case PluginResultCode.Invalid:  /* the command threw: result.Error; retrying replays it */ break;
    case PluginResultCode.Conflict: /* this id was already used with a different payload */ break;
    default:                        /* not reached (Timeout, Unavailable...): retry with the SAME id */ break;
}
```

## Semantics

- **Where it runs:** on the World Authority's game thread, whichever node asked. The plugin must be loaded
  on the WA and have registered the command there; otherwise the answer is `Unsupported`. A registration
  on a regular node is harmless and never called.
- **Once per id:** the outcome - result or exception message - is recorded under (plugin, command,
  operation id) with a fingerprint of the payload. A repeat with the same payload gets the record; a
  repeat with another payload is `Conflict`.
- **How long it remembers:** the most recent 4096 global operations of the whole cluster (all plugins
  share the ledger with the cluster's own commands), saved in the World Authority's checkpoint, so it
  survives a WA restart that restores that checkpoint. A retry after that window runs again.
- **Right after a node starts** (the first seconds after it begins serving) the registry does not yet count
  it as ready: calls from it answer `Unavailable` or `Fenced`, and broadcasts from others leave it out. Retry.
- **Results are acknowledgements:** at most 4096 bytes (`MaxResultBytes`); a larger result fails the
  command. Put bulk data in [SharedState.md](SharedState.md) records.
- **Payload** up to 64 KB, as for requests. Topics that start with `global/` are reserved.

## Durability

The World Authority keeps the ledger, and the world changes a handler made (anything saved with the world),
in memory until its next periodic global save (the WA checkpoint). A handler's changes, such as a bank
balance, are not journaled on the way. A command registered the plain way answers as soon as its handler
returns. If the WA crashes before the save, its replacement starts from the last one: the outcome and the
handler's changes are gone, but the caller already has its answer. A retry with the same id runs the command
again; a caller that acted on the first answer (took the player's items, paid out elsewhere) acted on an
outcome that no longer exists.

Register with `durable: true` when the caller acts on the answer:

```csharp
var reward = cluster.RegisterGlobalCommand("reward", Reward, durable: true);
if (reward == null)
    Log.Warning("This cluster build has no durable global commands; not serving \"reward\".");
```

- The handler still runs at once. Its answer, and any replay of it, waits until a global save that holds the
  outcome is recoverable. The WA asks for that save straight away and concurrent durable commands can share
  it, so the wait is about one save (seconds), not the save interval. Give `ExecuteGlobalAsync` a timeout to
  match.
- A WA that can no longer get the save (fenced, shutting down or unable to save) answers `Unavailable`; one
  that dies sends nothing and the caller times out. Either way, retry with the same id: the current WA
  replays the saved outcome, or runs the command again when the save never landed.
- A waiting answer holds one of the WA's in-flight request slots, so a burst of durable commands during a
  slow save can make other requests answer `Capacity` (retry).
- A plain server answers at once: a single process has no World Authority to lose. (Its own crash loses what
  any crash loses: the in-memory ledger and the changes since the last world save.)
- A cluster build that cannot hold the answer returns null: a durable command is not offered where it would
  not be durable. Register it the plain way, as in the first example, if the plugin can live with the
  window.
- The overload is new in PluginSdk contract 1.2 (Magnetar after v2.4.3.12); a cluster build without
  `IPluginDurableGlobalCommandLedger` returns null (above). A plugin that must also run on older installs
  looks the overload up with reflection and falls back as for null.

**For cluster providers:** durability is the optional `IPluginDurableGlobalCommandLedger` (it extends
`IPluginGlobalCommandLedger`). The SDK runs the command through `Execute` as before, then, on the game
thread right after it, awaits `UntilSavedAsync(plugin, command, operationId)` before answering, replays
included. Complete it once a recoverable global save holds the ledger's entry for that id, or at once if one
already does or `Execute` recorded no outcome for the call (a Conflict). Ask for that save instead of
waiting for the periodic one; concurrent calls can share it. Fault it when the WA can no longer get the save
(fenced, shutting down or unable to save). Don't implement the interface where an outcome cannot survive the
loss of the World Authority.

## Plain dedicated server

The command runs locally, once per id, remembered in memory for the process's lifetime (the 4096 most
recent). `RegisterGlobalCommand` needs the plugin's opt-in (`PluginCluster.ForPlugin`), like requests.

In a cluster process whose cluster build has no ledger, `RegisterGlobalCommand` returns null: a
command that might run twice is not offered.
