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
- **Payload** up to 64 KB, as for requests. Topics that start with `global/` or `global:` are reserved.

## Durability

The World Authority keeps the ledger, and the changes a handler made to the WA's world (a player's credits,
an inventory), in memory until its next periodic global save. They are not journaled on the way. The answer
comes as soon as the handler returns, so a WA crash before that save rolls the outcome back after the caller
has it: a retry with the same id runs the command again. A global save holds the WA checkpoint and the
cluster's own records only; a plugin's own files, SharedStore writes and messages the handler sent are
durable, or not, on their own terms.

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
    case PluginResultCode.NotFound: /* no entry now: see below */ break;
    default:                        /* unknown: wait again, or run "reward" again, same id */ break;
}
```

- **Success:** a recoverable global save holds the outcome. The WA asks for that save at once and concurrent
  waits share it, so the wait is about one save (seconds), not the save interval.
- **NotFound:** the WA's ledger has no entry for this command and id now. It never ran there, a WA crash
  lost it, it aged out (the ledger keeps the 4096 latest operations of the whole cluster, which can be
  minutes), or the wait overtook an `ExecuteGlobalAsync` still in flight. Running the command again with the
  same id is safe only within seconds of its answer; a handler that may be retried later must be idempotent
  by its own state (for example, check whether the claim was already paid).
- **Unavailable, Timeout, Fenced, Capacity:** unknown. Wait again, or run the command again with the same id.
- **Unsupported:** this cluster build has no save wait, or the command is not registered on the WA. On such
  a build, `ExecuteGlobalAsync("cluster.global-save", null, Guid.NewGuid(), timeout)` after the answer
  succeeds once a recoverable save holds everything the WA did before it; on a plain server it answers
  `Unsupported` too.
- **Invalid:** a bad command name, or a timeout outside (0, 30 s].
- A waiting call holds one of the WA's in-flight request slots, so many waits during a slow save can make
  other requests answer `Capacity` (retry).
- New in PluginSdk contract 1.4 (Magnetar after v2.4.3.15). A plugin that must still build against an older
  Magnetar guards the call with `#if PLUGIN_SDK_1_4` (see [Platform.md](Platform.md)).

**For cluster providers:** the wait is a request to the World Authority on the reserved topic
`global:<command>` (the command's operation id; payload: the caller's timeout in milliseconds, 4 bytes
little-endian), which the SDK serves there by calling `IPluginDurableGlobalCommandLedger.UntilSavedAsync`
with a token that fires when that timeout has passed. Implement that interface on the ledger; its XML doc is
the contract. Without it the wait answers `Unsupported`. Plugins can't register `global:` topics.

## Plain dedicated server

The command runs locally, once per id, remembered in memory for the process's lifetime (the 4096 most
recent). `RegisterGlobalCommand` needs the plugin's opt-in (`PluginCluster.ForPlugin`), like requests.
`UntilGlobalCommandSavedAsync` answers Success at once for an outcome the process remembers, NotFound
otherwise: the game raises no event once a world save has been written, so the SDK cannot wait for one. A
crash loses the changes since the last world save, and the in-memory ledger with them.

In a cluster process whose cluster build has no ledger, `RegisterGlobalCommand` returns null: a
command that might run twice is not offered.
