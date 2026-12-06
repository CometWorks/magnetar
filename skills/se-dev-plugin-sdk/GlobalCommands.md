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
    Bank.Credit(claim.Player, claim.Amount);        // runs once per operation id
    return Encoding.UTF8.GetBytes("ok");
});

// Anywhere: ask for it. Keep the id with the thing it is for, so a retry reuses it.
var result = await cluster.ExecuteGlobalAsync("reward", claimBytes, claim.OperationId, TimeSpan.FromSeconds(10));
switch (result.Code)
{
    case PluginResultCode.Success:  /* result.Payload - now or from an earlier run; see Durability */ break;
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

The World Authority keeps the ledger, and the world changes a handler made (a bank balance, an inventory),
in memory until its next periodic global save. They are not journaled on the way. The answer comes as soon
as the handler returns, so a WA crash before that save rolls the outcome back after the caller has it: a
retry with the same id runs the command again.

So a caller gets two signals. Act on the answer for anything a rollback can't hurt (show a message, update
a cache), then wait for the save before anything that must not be lost, such as taking the player's items:

```csharp
var result = await cluster.ExecuteGlobalAsync(
    "reward", claimBytes, claim.OperationId, TimeSpan.FromSeconds(10));
if (result.Code != PluginResultCode.Success)
    return;                                          // as above
Notify(claim);                                       // the answer: act at once
var saved = await cluster.UntilGlobalCommandSavedAsync(
    "reward", claim.OperationId, TimeSpan.FromSeconds(30));
switch (saved.Code)
{
    case PluginResultCode.Success:  TakeItems(claim); break;   // a WA crash can no longer undo the reward
    case PluginResultCode.NotFound: /* lost or aged out: run "reward" again, same id */ break;
    default:                        /* unknown: wait again, or run "reward" again, same id */ break;
}
```

- **Success:** a recoverable global save holds the outcome. The WA asks for that save at once and concurrent
  waits share it, so the wait is about one save (seconds), not the save interval.
- **NotFound:** the WA's ledger has no entry for this command and id. It never ran there, a WA crash lost
  it, or it aged out of the ledger window (the same window that limits a retry of `ExecuteGlobalAsync`).
  Running the command again with the same id is safe.
- **Unavailable, Timeout, Fenced:** unknown. Wait again, or run the command again with the same id.
- **Unsupported:** this cluster build cannot tell, or the command is not registered on the WA.
- A waiting call holds one of the WA's in-flight request slots, so many waits during a slow save can make
  other requests answer `Capacity` (retry).
- **Plain server:** Success at once for an outcome the process remembers, NotFound otherwise. The game raises
  no event once a world save has been written, so the SDK cannot wait for one; a crash loses the changes
  since the last world save, and the in-memory ledger with them.
- New in PluginSdk contract 1.2 (Magnetar after v2.4.3.12).

**For cluster providers:** the wait is a request on the reserved topic `global/.saved/<command>` (empty
payload, the command's operation id) that the SDK serves on the World Authority. It calls the optional
`IPluginDurableGlobalCommandLedger.UntilSavedAsync(plugin, command, operationId)` there, on the game thread:
look the entry up by those three alone, and complete with Success once a recoverable global save holds it
(at once if one already does), or with NotFound when the ledger holds no such entry. Ask for that save
instead of waiting for the periodic one, and let concurrent waits share it. Fault the task when the WA can
no longer get the save (fenced, shutting down or unable to save); the caller sees `Unavailable`. Without
the interface the wait answers `Unsupported`. Command names starting `.saved/` are reserved.

## Plain dedicated server

The command runs locally, once per id, remembered in memory for the process's lifetime (the 4096 most
recent). `RegisterGlobalCommand` needs the plugin's opt-in (`PluginCluster.ForPlugin`), like requests.

In a cluster process whose cluster build has no ledger, `RegisterGlobalCommand` returns null: a
command that might run twice is not offered.
