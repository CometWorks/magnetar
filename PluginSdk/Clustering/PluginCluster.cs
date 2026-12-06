#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace PluginSdk.Clustering
{
    public interface IPluginClusterProvider
    {
        NodeContext Context { get; }
        event Action ContextChanged;
        Task<PluginResult> ExecuteAsync(PluginRequest request, CancellationToken cancellationToken);
        Task<PluginResult> RequestAsync(
            string plugin,
            PluginTarget target,
            string topic,
            byte[] payload,
            Guid operationId,
            TimeSpan timeout,
            CancellationToken cancellationToken
        );
        IDisposable RegisterHandler(
            string plugin,
            string topic,
            Func<PluginMessage, Task<byte[]>> handler
        );
    }

    /// <summary>Opt-in plugin data services. Providers belong to the launcher/runtime, never Quasar or Agent.</summary>
    public static class PluginCluster
    {
        private static IPluginClusterProvider current;
        private static readonly object StandaloneSync = new object();
        private static Func<IPluginClusterProvider> standaloneFactory;
        private static Action<Exception> standaloneFailure;

        /// <summary>Configure storage without opening it. Only explicit plugin opt-in acquires the lease.</summary>
        public static void ConfigureStandalone(
            Func<IPluginClusterProvider> factory,
            Action<Exception> failure
        )
        {
            if (IsClusterProcess)
                throw new InvalidOperationException(
                    "Standalone provider is forbidden in cluster mode."
                );
            lock (StandaloneSync)
            {
                standaloneFactory = factory;
                standaloneFailure = failure;
            }
        }

        private static void EnsureStandalone()
        {
            lock (StandaloneSync)
            {
                if (Current != null || IsClusterProcess || standaloneFactory == null)
                    return;
                var factory = standaloneFactory;
                standaloneFactory = null; // A failed durable store stays unavailable until restart.
                try
                {
                    var provider = factory();
                    if (!Register(provider))
                        (provider as IDisposable)?.Dispose();
                }
                catch (Exception error)
                {
                    try
                    {
                        standaloneFailure?.Invoke(error);
                    }
                    catch
                    { /* Logging cannot break ordinary startup. */
                    }
                }
            }
        }

        private static readonly Dictionary<Assembly, string> Owners =
            new Dictionary<Assembly, string>();
        public static bool IsClusterProcess =>
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLUSTER_NODE_ID"));
        public static IPluginClusterProvider Current => Volatile.Read(ref current);
        public static event Action ContextChanged;
        private static readonly object EventSync = new object();
        private static Action<PluginClusterEvent> clusterEvent;

        /// <summary>
        /// Cluster events from the current provider (T-0256); never raised on a plain server. The relay is attached to
        /// the provider only while someone subscribes, so a provider can skip the work (the roster poll) otherwise.
        /// </summary>
        public static event Action<PluginClusterEvent> ClusterEvent
        {
            add
            {
                lock (EventSync)
                {
                    bool first = clusterEvent == null;
                    clusterEvent += value;
                    if (first && clusterEvent != null)
                        Attach(Current);
                }
            }
            remove
            {
                lock (EventSync)
                {
                    clusterEvent -= value;
                    if (clusterEvent == null)
                        Detach(Current);
                }
            }
        }

        private static void Attach(IPluginClusterProvider provider)
        {
            if (provider is IPluginClusterEventProvider events)
            {
                events.ClusterEvent -= Relay;
                events.ClusterEvent += Relay;
            }
        }

        private static void Detach(IPluginClusterProvider provider)
        {
            if (provider is IPluginClusterEventProvider events)
                events.ClusterEvent -= Relay;
        }

        public static void BindOwner(string pluginId, Assembly assembly)
        {
            if (string.IsNullOrWhiteSpace(pluginId) || assembly == null)
                throw new ArgumentException("Invalid plugin owner.");
            lock (Owners)
            {
                if (Owners.TryGetValue(assembly, out var existing) && existing != pluginId)
                    throw new InvalidOperationException(
                        "Assembly already belongs to another plugin."
                    );
                Owners[assembly] = pluginId;
            }
        }

        /// <summary>True when the loader bound <paramref name="assembly"/> to <paramref name="pluginId"/>; the
        /// identity rule of <see cref="ForPlugin"/>, shared with PluginStorage's per-plugin directory.</summary>
        internal static bool IsBoundOwner(Assembly assembly, string pluginId)
        {
            lock (Owners)
                return assembly != null
                    && Owners.TryGetValue(assembly, out var owner)
                    && owner == pluginId;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static PluginClusterClient ForPlugin(string pluginId)
        {
            lock (Owners)
                if (
                    !Owners.TryGetValue(Assembly.GetCallingAssembly(), out var owner)
                    || owner != pluginId
                )
                    throw new InvalidOperationException(
                        "Plugin namespace does not match its loader identity."
                    );
            if (!PluginRecordStore.ValidName(pluginId))
                throw new ArgumentException(
                    "Plugin identity cannot be used as a shared-state namespace.",
                    nameof(pluginId)
                );
            EnsureStandalone();
            return new PluginClusterClient(pluginId);
        }

        public static bool Register(IPluginClusterProvider provider)
        {
            if (provider == null)
                throw new ArgumentNullException(nameof(provider));
            if (Interlocked.CompareExchange(ref current, provider, null) != null)
                return false;
            provider.ContextChanged += Changed;
            lock (EventSync)
                if (clusterEvent != null)
                    Attach(provider);
            Changed();
            return true;
        }

        public static bool Unregister(IPluginClusterProvider provider)
        {
            if (
                provider == null
                || Interlocked.CompareExchange(ref current, null, provider) != provider
            )
                return false;
            provider.ContextChanged -= Changed;
            lock (EventSync)
                Detach(provider);
            Changed();
            return true;
        }

        private static void Relay(PluginClusterEvent change)
        {
            Action<PluginClusterEvent> handlers;
            lock (EventSync)
                handlers = clusterEvent;
            foreach (
                Action<PluginClusterEvent> handler in handlers?.GetInvocationList()
                    ?? Array.Empty<Delegate>()
            )
                try
                {
                    handler(change);
                }
                catch
                { /* One plugin's observer cannot starve the others. */
                }
        }

        private static void Changed()
        {
            foreach (
                Action handler in ContextChanged?.GetInvocationList() ?? Array.Empty<Delegate>()
            )
                try
                {
                    handler();
                }
                catch
                { /* Plugin observers cannot break provider fencing. */
                }
        }
    }

    public sealed class PluginClusterClient
    {
        public string PluginId { get; }

        internal PluginClusterClient(string id)
        {
            PluginId = id;
        }

        public NodeContext Context =>
            PluginCluster.Current?.Context ?? new NodeContext { Available = false };
        public event Action ContextChanged
        {
            add { PluginCluster.ContextChanged += value; }
            remove { PluginCluster.ContextChanged -= value; }
        }

        public Task<PluginResult> ReadAsync(
            string key,
            CancellationToken cancellationToken = default
        ) => Execute(new PluginRequest { Action = "read", Key = key }, cancellationToken);

        public Task<PluginResult> CompareExchangeAsync(
            string key,
            RecordVersion expected,
            int schemaVersion,
            byte[] payload,
            Guid operationId,
            OwnerFence fence = null,
            bool deleted = false,
            CancellationToken cancellationToken = default
        ) =>
            Execute(
                new PluginRequest
                {
                    Action = "cas",
                    Key = key,
                    Expected = expected,
                    SchemaVersion = schemaVersion,
                    Payload = payload,
                    OperationId = operationId,
                    Fence = fence,
                    Deleted = deleted,
                },
                cancellationToken
            );

        public Task<PluginResult> ResolveOwnerAsync(
            PluginTarget target,
            CancellationToken cancellationToken = default
        ) => Execute(new PluginRequest { Action = "owner", Target = target }, cancellationToken);

        private Task<PluginResult> Execute(PluginRequest request, CancellationToken token)
        {
            request.Plugin = PluginId;
            var provider = PluginCluster.Current;
            return Protected(() =>
                provider == null
                    ? Task.FromResult(PluginResult.Failure(PluginResultCode.Unavailable))
                    : provider.ExecuteAsync(request, token)
            );
        }

        public Task<PluginResult> RequestAsync(
            PluginTarget target,
            string topic,
            byte[] payload,
            Guid operationId,
            TimeSpan timeout,
            CancellationToken cancellationToken = default
        ) =>
            Protected(() =>
                PluginCluster.Current?.RequestAsync(
                    PluginId,
                    target,
                    topic,
                    payload,
                    operationId,
                    timeout,
                    cancellationToken
                ) ?? Task.FromResult(PluginResult.Failure(PluginResultCode.Unavailable))
            );

        /// <summary>
        /// Send one message to this plugin's <paramref name="topic"/> handler on every live node (and the World
        /// Authority unless excluded), this node included; each handler's reply lands in the result per node.
        /// All copies carry the same <paramref name="operationId"/>, so a handler can drop a repeat. Standalone
        /// it is delivered once, locally. Subscribing is <see cref="RegisterHandler"/>, as for requests.
        /// </summary>
        public Task<PluginBroadcastResult> BroadcastAsync(
            string topic,
            byte[] payload,
            Guid operationId,
            TimeSpan timeout,
            bool includeWorldAuthority = true,
            CancellationToken cancellationToken = default
        )
        {
            if (!(PluginCluster.Current is IPluginClusterBroadcastProvider provider))
                return Task.FromResult(
                    PluginBroadcastResult.Failure(
                        PluginCluster.Current == null
                            ? PluginResultCode.Unavailable
                            : PluginResultCode.Unsupported
                    )
                );
            return ProtectedBroadcast(() =>
                provider.BroadcastAsync(
                    PluginId,
                    topic,
                    payload,
                    operationId,
                    includeWorldAuthority,
                    timeout,
                    cancellationToken
                )
            );
        }

        private static async Task<PluginBroadcastResult> ProtectedBroadcast(
            Func<Task<PluginBroadcastResult>> action
        )
        {
            try
            {
                return await action().ConfigureAwait(false)
                    ?? PluginBroadcastResult.Failure(PluginResultCode.Unavailable);
            }
            catch (OperationCanceledException)
            {
                return PluginBroadcastResult.Failure(PluginResultCode.Timeout);
            }
            catch
            {
                return PluginBroadcastResult.Failure(PluginResultCode.Unavailable);
            }
        }

        /// <summary>
        /// Every player online anywhere in the server, with the node each is attached to. Cluster: the World
        /// Authority's merged list as this node last received it (about 1-2 s behind). Plain server: this
        /// process's players. Null when this cluster build offers no views. Call on the game thread.
        /// </summary>
        public IReadOnlyList<PluginPlayerInfo> OnlinePlayers() =>
            View(provider => provider.OnlinePlayers(), PluginLocalViews.OnlinePlayers);

        /// <summary>
        /// Every online player's position, cluster-wide, as the World Authority last merged them (about 1-2 s
        /// behind); join with <see cref="OnlinePlayers"/> on IdentityId for the node. Plain server: local players.
        /// Null when this cluster build offers no views. Call on the game thread.
        /// </summary>
        public IReadOnlyList<PluginPlayerPosition> PlayerPositions() =>
            View(provider => provider.PlayerPositions(), PluginLocalViews.PlayerPositions);

        /// <summary>
        /// Whether this process may change <paramref name="entityId"/> (any entity of a grid or a character):
        /// <see cref="PluginEntityResidence.Local"/> only on the node that owns and simulates it. The partition it
        /// names resolves to its owner with <see cref="ResolveOwnerAsync"/>. An entity on another node is Absent
        /// here. Null when this cluster build offers no views. Call on the game thread.
        /// </summary>
        public PluginEntityPlacement LocateEntity(long entityId) =>
            View(
                provider => provider.LocateEntity(entityId),
                () => PluginLocalViews.LocateEntity(entityId)
            );

        /// <summary>
        /// The server's time: game time (the same on every node), a never-stepping clock shared by the nodes,
        /// and whether this process is synchronized / authoritative. Plain server: local game time, the process
        /// uptime clock, both flags true. Null when this cluster build offers no clock. Call on the game thread.
        /// </summary>
        public PluginClusterTime Time() =>
            PluginCluster.Current is IPluginClusterClockProvider provider ? provider.Time()
            : PluginCluster.IsClusterProcess ? null
            : PluginLocalClock.Time();

        /// <summary>
        /// Node up/down, World Authority change and this node's partition acquired/lost, on the game thread.
        /// Node events come from polling the registry (a few seconds late) and only while someone subscribes;
        /// a node restart is a NodeDown of the old incarnation and a NodeUp of the new. Never raised on a plain server.
        /// </summary>
        public event Action<PluginClusterEvent> ClusterEvent
        {
            add { PluginCluster.ClusterEvent += value; }
            remove { PluginCluster.ClusterEvent -= value; }
        }

        /// <summary>
        /// The ready nodes and the World Authority now. Plain server: the one "standalone" node. Null when no
        /// provider can answer (a cluster build without events, or the registry unreachable).
        /// </summary>
        public async Task<IReadOnlyList<PluginNodeInfo>> NodesAsync(
            CancellationToken cancellationToken = default
        )
        {
            if (PluginCluster.Current is IPluginClusterEventProvider provider)
                try
                {
                    return await provider.NodesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return null;
                }
            if (PluginCluster.IsClusterProcess)
                return null;
            return new[]
            {
                new PluginNodeInfo
                {
                    Node = PluginLocalViews.Node,
                    Incarnation = 1,
                    Role = "Standalone",
                },
            };
        }

        /// <summary>
        /// Run <paramref name="command"/> on the World Authority exactly once for <paramref name="operationId"/>:
        /// a retry with the same id and payload returns the first outcome without running it again. The plugin
        /// must be loaded on the WA and have called <see cref="RegisterGlobalCommand"/> there. Plain server:
        /// runs locally, once.
        /// </summary>
        public async Task<PluginGlobalCommandResult> ExecuteGlobalAsync(
            string command,
            byte[] payload,
            Guid operationId,
            TimeSpan timeout,
            CancellationToken cancellationToken = default
        )
        {
            if (
                !PluginRecordStore.ValidName(PluginGlobalCommands.Topic(command ?? string.Empty))
                || string.IsNullOrEmpty(command)
            )
                return new PluginGlobalCommandResult
                {
                    Code = PluginResultCode.Invalid,
                    Error = "Invalid command name.",
                };
            var reply = await RequestAsync(
                    new PluginTarget { Kind = PluginTargetKind.WorldAuthority },
                    PluginGlobalCommands.Topic(command),
                    payload,
                    operationId,
                    timeout,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return PluginGlobalCommands.Decode(reply);
        }

        /// <summary>
        /// Wait until the outcome of <paramref name="command"/> for <paramref name="operationId"/> is in a global save
        /// that survives a World Authority crash. Success: it is. NotFound: the World Authority's ledger has no such
        /// entry (it never ran there, a WA crash lost it, or it aged out of the ledger): run the command again with the
        /// same id. Unavailable, Timeout, Fenced, Capacity: unknown; wait again, or run the command again with the same
        /// id. Unsupported: this cluster build cannot tell, or the command is not registered on the World Authority.
        /// Invalid: a bad command name or argument. Plain server: Success at once for an outcome it remembers, saved or
        /// not (no event says a world save was written).
        /// </summary>
        public async Task<PluginResult> UntilGlobalCommandSavedAsync(
            string command,
            Guid operationId,
            TimeSpan timeout,
            CancellationToken cancellationToken = default
        )
        {
            if (
                string.IsNullOrEmpty(command)
                || !PluginRecordStore.ValidName(PluginGlobalCommands.SavedTopic(command))
            )
                return PluginResult.Failure(PluginResultCode.Invalid);
            var reply = await RequestAsync(
                    new PluginTarget { Kind = PluginTargetKind.WorldAuthority },
                    PluginGlobalCommands.SavedTopic(command),
                    null,
                    operationId,
                    timeout,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return PluginGlobalCommands.DecodeSaved(reply);
        }

        /// <summary>
        /// Serve <paramref name="command"/> on this process; register it on the World Authority (and on a plain
        /// server). The handler runs on the game thread, at most once per operation id while the ledger remembers
        /// it. Null when this cluster build has no ledger: a command that might run twice is not offered.
        /// Topics starting "global/" or "global:" are reserved for this.
        /// </summary>
        public IDisposable RegisterGlobalCommand(string command, Func<byte[], byte[]> handler)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (
                string.IsNullOrEmpty(command)
                || !PluginRecordStore.ValidName(PluginGlobalCommands.Topic(command))
            )
                throw new ArgumentException("Invalid command name.", nameof(command));
            var provider =
                PluginCluster.Current
                ?? throw new InvalidOperationException("Plugin services are unavailable.");
            var ledger =
                provider as IPluginGlobalCommandLedger
                ?? (PluginCluster.IsClusterProcess ? null : PluginLocalGlobalLedger.Instance);
            if (ledger == null)
                return null;
            string plugin = PluginId;
            var bounded = PluginGlobalCommands.Bounded(handler);
            var served = provider.RegisterHandler(
                plugin,
                PluginGlobalCommands.Topic(command),
                message =>
                    Task.FromResult(
                        PluginGlobalCommands.Encode(
                            ledger.Execute(
                                plugin,
                                command,
                                message.OperationId,
                                message.Payload,
                                bounded
                            )
                        )
                    )
            );
            if (!(ledger is IPluginDurableGlobalCommandLedger durable))
                return served;
            var saved = provider.RegisterHandler(
                plugin,
                PluginGlobalCommands.SavedTopic(command),
                async message =>
                    new[]
                    {
                        (byte)
                            await durable
                                .UntilSavedAsync(plugin, command, message.OperationId)
                                .ConfigureAwait(false),
                    }
            );
            return new PluginHandlers.Registration(() =>
            {
                served.Dispose();
                saved.Dispose();
            });
        }

        /// <summary>
        /// Record that this plugin takes <paramref name="gridIds"/> (every grid of a connected group, each listed) out of
        /// the world for good, before it closes them. Success: no save older than the removal can bring them back, on any
        /// node; close them now. Until <see cref="ConfirmGridRemovalAsync"/>, <see cref="UnconfirmedGridRemovalsAsync"/>
        /// lists the removal with <paramref name="record"/>. Conflict: the id was used with other grids or another record.
        /// Capacity: nothing was recorded. Any other failure may have recorded it: retry with the same id. Plain server:
        /// answers at once, in memory, no tombstones (GridRemoval.md). Unsupported in a cluster build without it.
        /// </summary>
        public Task<PluginResult> RecordGridRemovalAsync(
            IReadOnlyCollection<long> gridIds,
            byte[] record,
            Guid operationId,
            TimeSpan timeout,
            CancellationToken cancellationToken = default
        )
        {
            long[] ids = gridIds?.Distinct().OrderBy(id => id).ToArray();
            record = record?.ToArray() ?? Array.Empty<byte>();
            if (
                ids == null
                || ids.Length == 0
                || ids.Length > PluginGridRemoval.MaxGrids
                || record.Length > PluginGridRemoval.MaxRecordBytes
                || operationId == Guid.Empty
            )
                return Task.FromResult(PluginResult.Failure(PluginResultCode.Invalid));
            var removals = GridRemovals;
            return removals == null
                ? Task.FromResult(NoGridRemovals())
                : Protected(() =>
                    removals.RecordGridRemovalAsync(
                        PluginId,
                        ids,
                        record,
                        operationId,
                        timeout,
                        cancellationToken
                    )
                );
        }

        /// <summary>
        /// This plugin's recorded grid removals that a global save holds and it has not confirmed, oldest first: finish
        /// each (idempotently) and confirm it. Null when unknown (a cluster build without grid removals, or the World
        /// Authority unreachable).
        /// </summary>
        public async Task<IReadOnlyList<PluginGridRemoval>> UnconfirmedGridRemovalsAsync(
            CancellationToken cancellationToken = default
        )
        {
            var removals = GridRemovals;
            if (removals == null)
                return null;
            try
            {
                return await removals
                    .UnconfirmedGridRemovalsAsync(PluginId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The plugin finished the removal (its own record is written): drop it from the unconfirmed list. Success also
        /// when it is not listed. Not durable: a World Authority crash can list it again, so finishing must be idempotent.
        /// </summary>
        public Task<PluginResult> ConfirmGridRemovalAsync(
            Guid operationId,
            CancellationToken cancellationToken = default
        )
        {
            var removals = GridRemovals;
            return removals == null
                ? Task.FromResult(NoGridRemovals())
                : Protected(() =>
                    removals.ConfirmGridRemovalAsync(PluginId, operationId, cancellationToken)
                );
        }

        private static IPluginClusterGridRemovalProvider GridRemovals =>
            PluginCluster.Current as IPluginClusterGridRemovalProvider
            ?? (PluginCluster.IsClusterProcess ? null : PluginLocalGridRemovals.Instance);

        private static PluginResult NoGridRemovals() =>
            PluginResult.Failure(
                PluginCluster.Current == null
                    ? PluginResultCode.Unavailable
                    : PluginResultCode.Unsupported
            );

        private static T View<T>(Func<IPluginClusterViewProvider, T> cluster, Func<T> local)
            where T : class
        {
            if (PluginCluster.Current is IPluginClusterViewProvider provider)
                return cluster(provider);
            // A plain server's views need no provider: the durable store failing must not blind them.
            return PluginCluster.IsClusterProcess ? null : local();
        }

        /// <summary>
        /// Receive this plugin's grid handover hooks (one handler per plugin; dispose to stop). On a plain server
        /// the registration succeeds and never fires. Null when this cluster build offers no hooks.
        /// </summary>
        public IDisposable RegisterGridHandover(IPluginGridHandover handler)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (PluginCluster.Current is IPluginClusterHandoverProvider provider)
                return provider.RegisterGridHandover(PluginId, handler);
            return PluginCluster.IsClusterProcess
                ? null
                : PluginGridHandover.NoRegistration.Instance;
        }

        /// <summary>
        /// Keep partitions online (one blocker per plugin; dispose to stop). The node asks it about each member of
        /// a partition it could take offline, by entity id; a reason, not null or empty, keeps that partition online.
        /// Runs on the game thread for every member every few seconds, so keep it fast; an exception counts as a
        /// reason. On a plain server the registration succeeds and never fires. Null when this cluster build offers
        /// no blocker, or its provider has not started yet: see <see cref="PluginCluster.Current"/>.
        /// </summary>
        public IDisposable RegisterOfflineBlocker(Func<long, string> blocker)
        {
            if (blocker == null)
                throw new ArgumentNullException(nameof(blocker));
            if (PluginCluster.Current is IPluginClusterOfflineProvider provider)
                return provider.RegisterOfflineBlocker(PluginId, blocker);
            return PluginCluster.IsClusterProcess
                ? null
                : PluginGridHandover.NoRegistration.Instance;
        }

        public IDisposable RegisterHandler(
            string topic,
            Func<PluginMessage, Task<byte[]>> handler
        ) =>
            (
                PluginCluster.Current
                ?? throw new InvalidOperationException("Plugin services are unavailable.")
            ).RegisterHandler(PluginId, topic, handler);

        private static async Task<PluginResult> Protected(Func<Task<PluginResult>> action)
        {
            try
            {
                return await action().ConfigureAwait(false)
                    ?? PluginResult.Failure(PluginResultCode.Unavailable);
            }
            catch (OperationCanceledException)
            {
                return PluginResult.Failure(PluginResultCode.Timeout);
            }
            catch
            {
                return PluginResult.Failure(PluginResultCode.Unavailable);
            }
        }
    }
}
