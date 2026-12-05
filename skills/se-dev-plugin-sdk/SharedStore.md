# Shared Store: Records and Blobs on Every Host of a Cluster

`PluginStorage.GetSharedStore(pluginId)` returns a `SharedStore`: the plugin's shared data behind an
asynchronous API. Use it instead of files in [SharedDirectory.md](SharedDirectory.md) when the plugin
must work on a cluster whose hosts do not share a filesystem (a region host far from the main host).
On a plain server and on a cluster on one host it reads and writes the same files as before.

```csharp
using PluginSdk.Storage;

SharedStore store = PluginStorage.GetSharedStore("my.plugin");   // your own id, as for GetSharedDirectory

// Read, change, write back if nobody else wrote in between.
StoreResult read = await store.GetAsync("Players/76561198000000000.xml");
if (read.Code != StoreCode.Ok && read.Code != StoreCode.NotFound)
    return Fail(read.Code);                                      // Unavailable, Timeout: tell the player, try later
byte[] changed = Change(read.Data);                              // read.Data is null when NotFound
StoreResult put = await store.PutAsync("Players/76561198000000000.xml", changed,
    StoreCondition.IfVersion(read.Version));                     // a null version means "must not exist"
if (put.Code == StoreCode.Conflict)
    ...                                                          // another node wrote first: read again
```

## Calls

| Call | What it does |
|---|---|
| `GetAsync(key, unlessVersion)` | Reads a record. With `unlessVersion` the answer is `NotModified` while the record has that version: the cheap way to poll. |
| `StatAsync(key)` | Version, size and time without the content. |
| `PutAsync(key, data, condition)` | Writes a record of at most `SharedStore.MaxRecordBytes` (1 MiB). |
| `DeleteAsync(key, condition)` | Deletes an entry. Deleting a missing one succeeds. |
| `ListAsync(prefix, shallow)` | The entries under a key prefix, sorted. `shallow` returns the next path segment only, folders included. |
| `UploadAsync(key, stream, condition)` | Writes a blob of any size up to the service's limit (256 MiB by default). |
| `DownloadAsync(key, stream)` | Streams an entry into your stream. |
| `StageAsync(key, stream)` then `BatchAsync(StoreOp.Commit(upload, condition), ...)` | Sends a blob's bytes first and gives it its key together with other writes. |
| `BatchAsync(ops)` | Several puts, deletes and commits as one step. |

Keys are relative paths with `/`, for example `GridBlobs/<steamid>/<guid>.sbc`. They are the paths of
the files under `GetSharedDirectory`, so a plugin moves from the directory to the store without
converting data. A segment may not be empty, `.`, `..` or start with `.~`.

## Rules

- **No call throws and none blocks.** Every call returns a result with a `StoreCode`. Disk and network
  work happens off the calling thread. Continuations do not return to the game thread: hand the result
  over yourself (`MyAPIGateway.Utilities.InvokeOnGameThread`).
- **Conditions replace lock files.** `StoreCondition.Absent` creates, `IfVersion(v)` updates what you
  read, `Any` overwrites. The version is a hash of the content. A conditional write is refused when the
  entry changed, even if the new content equals yours, so two nodes that claim something by writing
  the same record cannot both succeed. Put the node and an operation id into a claim.
- **`Unavailable` says nothing about a write in flight.** The link may have dropped after the storage
  applied it. Read the entry again: if it has your content, the write landed.
- **One round trip per call from a far host.** Read a record once and keep its version. Poll with
  `unlessVersion`. Use a batch when two writes belong together.
- **Order the ops of a batch.** All conditions are checked before anything is applied, and a failed
  condition applies nothing (`FailedOp` names it). The ops then apply in order, and a crash of the
  storage can leave only the first ones applied. Commit a blob before the record that lists it; write
  the record before deleting the blob it no longer lists.
- **Blobs are written once.** Name them by a GUID or a timestamp and commit with
  `StoreCondition.Absent`. A staged blob that is never committed is dropped after an hour.
- **Identity.** As for `GetSharedDirectory`, pass the id the loader bound your assembly to.

## Which backend a process has

| Process | Backend |
|---|---|
| Plain dedicated server | Files under `PluginStorage.Root`, written with temp file, flush and rename. |
| Cluster with a storage service (`CLUSTER_STORAGE` set) | The cluster plugin's provider, which talks to the service on the main host. Until it has registered, calls answer `Unavailable`. |
| Cluster on one host without a service | Files under `CLUSTER_SHARED_ROOT`; a lock file serializes the writers of all processes. |
| Cluster with neither | Every call answers `Unavailable`. |

`GetSharedStore` itself never fails for missing storage, so a plugin can take its store at load and
report `Unavailable` when a command needs it.

## Shared store, shared state or shared directory

- [SharedState.md](SharedState.md): small records (64 KiB, 512 per plugin) that must be consistent
  with the cluster's view of nodes and owners, with fences.
- Shared store: the plugin's data. Records up to 1 MiB, blobs, any number of entries, listings.
- [SharedDirectory.md](SharedDirectory.md): direct file access. It works only where every process
  sees the same filesystem, and file calls block the calling thread.
