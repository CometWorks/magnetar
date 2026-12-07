#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PluginSdk.Storage;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;

namespace PluginSdk.Clustering
{
    /// <summary>
    /// Optional provider capability: grid tombstones, so no save older than a removal brings the grids back
    /// (GridRemoval.md has the contract). Implement it on every process of a build that has tombstones: on a regular
    /// node it only tells CloseGridsForRemoval that the build has them. Without it a grid cannot be removed durably:
    /// CloseGridsForRemoval answers Unsupported and TombstoneGrids throws.
    /// </summary>
    public interface IPluginClusterGridTombstoneProvider
    {
        /// <summary>
        /// World Authority (or plain server) only, never on a regular node, game thread, inside the ledger's run of a
        /// global command of <paramref name="plugin"/>: after its handler returned, before the outcome is recorded. Add the ids (sorted,
        /// distinct, 1 to <see cref="PluginGridTombstones.MaxGrids"/>) so that the save holding that ledger entry holds
        /// them too. Throw, adding none, when a cap would be exceeded: the command then fails.
        /// </summary>
        void TombstoneGrids(string plugin, long[] gridIds);
    }

    public static class PluginGridTombstones
    {
        /// <summary>The most grids one global command may tombstone, and one close may name.</summary>
        public static int MaxGrids => 256;

        [ThreadStatic]
        private static string collecting;

        [ThreadStatic]
        private static HashSet<long> pending;

        /// <summary>
        /// Runs a global command handler of <paramref name="plugin"/> and hands its tombstones to the provider before the
        /// ledger records the outcome. Wrap the result-size check with it, so an oversized result tombstones nothing.
        /// </summary>
        internal static Func<byte[], byte[]> Collecting(
            string plugin,
            Func<byte[], byte[]> handler
        ) =>
            payload =>
            {
                collecting = plugin;
                pending = new HashSet<long>();
                try
                {
                    byte[] result = handler(payload);
                    if (pending.Count > 0)
                        Provider().TombstoneGrids(plugin, pending.OrderBy(id => id).ToArray());
                    return result;
                }
                finally
                {
                    collecting = null;
                    pending = null;
                }
            };

        internal static void Add(string plugin, IReadOnlyCollection<long> gridIds)
        {
            if (gridIds == null)
                throw new ArgumentNullException(nameof(gridIds));
            if (collecting != plugin)
                throw new InvalidOperationException(
                    "TombstoneGrids works only inside this plugin's global command handler."
                );
            Provider();
            if (pending.Union(gridIds).Count() > MaxGrids)
                throw new ArgumentException(
                    "A global command may tombstone at most " + MaxGrids + " grids.",
                    nameof(gridIds)
                );
            pending.UnionWith(gridIds);
        }

        internal static PluginResultCode Close(
            PluginClusterClient client,
            IReadOnlyCollection<long> gridIds
        )
        {
            long[] ids = gridIds?.Distinct().ToArray();
            if (ids == null || ids.Length == 0 || ids.Length > MaxGrids)
                return PluginResultCode.Invalid;
            if (PluginCluster.Current == null)
                return PluginResultCode.Unavailable;
            if (!(PluginCluster.Current is IPluginClusterGridTombstoneProvider))
                return PluginResultCode.Unsupported;
            return CloseLocal(client, ids);
        }

        /// <summary>All or none: every grid Local here, and every grid of its mechanical group named.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static PluginResultCode CloseLocal(PluginClusterClient client, long[] ids)
        {
            var named = new HashSet<long>(ids);
            var grids = new List<IMyCubeGrid>();
            var group = new List<IMyCubeGrid>();
            foreach (long id in ids)
            {
                var placement = client.LocateEntity(id);
                if (placement == null || MyAPIGateway.GridGroups == null)
                    return PluginResultCode.Unsupported; // this build cannot say where a grid is
                if (
                    placement.Residence != PluginEntityResidence.Local
                    || !(MyAPIGateway.Entities.GetEntityById(id) is IMyCubeGrid grid)
                )
                    return PluginResultCode.Fenced;
                group.Clear();
                MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Mechanical, group);
                if (group.Any(member => !named.Contains(member.EntityId)))
                    return PluginResultCode.Fenced;
                grids.Add(grid);
            }
            foreach (var grid in grids)
                grid.Close();
            return PluginResultCode.Success;
        }

        /// <summary>Closes the live grids among <paramref name="gridIds"/> in this process.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void CloseLive(IEnumerable<long> gridIds)
        {
            if (MyAPIGateway.Entities == null)
                return;
            foreach (long id in gridIds)
                if (
                    MyAPIGateway.Entities.GetEntityById(id) is IMyCubeGrid grid
                    && !grid.MarkedForClose
                )
                    grid.Close();
        }

        private static IPluginClusterGridTombstoneProvider Provider() =>
            PluginCluster.Current as IPluginClusterGridTombstoneProvider
            ?? throw new NotSupportedException("This server cannot tombstone grids.");
    }

    /// <summary>
    /// The plain server's tombstones, in a file next to its records, written before the command answers. The world
    /// loaded at start can be older than a removal, so the first frame of each session closes every tombstoned grid,
    /// and a tombstone added later closes its live grids at once. Each lasts <see cref="Life"/>.
    /// </summary>
    internal sealed class PluginLocalTombstones
    {
        internal static readonly TimeSpan Life = TimeSpan.FromDays(7);
        internal const int MaxPerPlugin = 4096,
            MaxTotal = 16384;
        private const long MaxFileBytes = 4 * 1024 * 1024;
        private readonly object sync = new object();
        private readonly string path;
        private List<Entry> entries;
        private object swept;

        public sealed class Entry
        {
            public string Plugin { get; set; }
            public long Id { get; set; }
            public DateTime Created { get; set; }
        }

        public PluginLocalTombstones(string directory)
        {
            path = Path.Combine(directory, "tombstones.json");
            if (File.Exists(path) && new FileInfo(path).Length > MaxFileBytes)
                throw new InvalidDataException("Tombstone store exceeds limit.");
            entries = File.Exists(path)
                ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllBytes(path))
                    ?? throw new InvalidDataException("Empty tombstone store.")
                : new List<Entry>();
            if (entries.Any(entry => entry == null || !PluginRecordStore.ValidName(entry.Plugin)))
                throw new InvalidDataException("Invalid tombstone store.");
        }

        public void Add(string plugin, long[] gridIds, DateTime now)
        {
            var added = new HashSet<long>(gridIds);
            lock (sync)
            {
                var kept = Live(now)
                    .Where(entry => entry.Plugin != plugin || !added.Contains(entry.Id))
                    .Concat(
                        gridIds.Select(id => new Entry
                        {
                            Plugin = plugin,
                            Id = id,
                            Created = now,
                        })
                    )
                    .ToList();
                if (
                    kept.Count(entry => entry.Plugin == plugin) > MaxPerPlugin
                    || kept.Count > MaxTotal
                )
                    throw new InvalidOperationException("The grid tombstone cap is reached.");
                Write(kept);
            }
            PluginGridTombstones.CloseLive(gridIds); // a restart may have loaded them back from an older save
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Sweep(DateTime now)
        {
            var session = MyAPIGateway.Session;
            if (session == null || session == swept || MyAPIGateway.Entities == null)
                return;
            swept = session;
            lock (sync)
            {
                var kept = Live(now);
                PluginGridTombstones.CloseLive(kept.Select(entry => entry.Id)); // before a write that may fail
                if (kept.Count != entries.Count)
                    Write(kept);
            }
        }

        private List<Entry> Live(DateTime now) =>
            entries.Where(entry => now < entry.Created + Life).ToList();

        private void Write(List<Entry> kept)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(kept);
            DurableFile.Write(path, output => output.Write(bytes, 0, bytes.Length));
            entries = kept;
        }
    }
}
