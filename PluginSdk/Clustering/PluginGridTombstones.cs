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
    /// (GridRemoval.md has the contract). Without it a grid cannot be removed durably: CloseGridsForRemoval answers
    /// Unsupported and TombstoneGrids throws.
    /// </summary>
    public interface IPluginClusterGridTombstoneProvider
    {
        /// <summary>
        /// World Authority (or plain server), game thread, inside the ledger's run of a global command of
        /// <paramref name="plugin"/>: after its handler returned, before the outcome is recorded. Add the ids (sorted,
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

        /// <summary>Runs a global command handler of <paramref name="plugin"/>, then hands its tombstones on.</summary>
        internal static Func<byte[], byte[]> Collecting(
            string plugin,
            Func<byte[], byte[]> handler
        ) =>
            payload =>
            {
                string outerPlugin = collecting;
                var outerIds = pending;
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
                    collecting = outerPlugin;
                    pending = outerIds;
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
            if (!(PluginCluster.Current is IPluginClusterGridTombstoneProvider))
                return PluginCluster.Current == null
                    ? PluginResultCode.Unavailable
                    : PluginResultCode.Unsupported;
            return CloseLocal(client, ids);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static PluginResultCode CloseLocal(PluginClusterClient client, long[] ids)
        {
            var grids = new List<IMyCubeGrid>();
            foreach (long id in ids)
            {
                var placement = client.LocateEntity(id);
                if (
                    placement?.Residence != PluginEntityResidence.Local
                    || placement.EntityId != id
                    || !(MyAPIGateway.Entities.GetEntityById(id) is IMyCubeGrid grid)
                )
                    return PluginResultCode.Fenced;
                grids.Add(grid);
            }
            foreach (var grid in grids)
                grid.Close();
            return PluginResultCode.Success;
        }

        private static IPluginClusterGridTombstoneProvider Provider() =>
            PluginCluster.Current as IPluginClusterGridTombstoneProvider
            ?? throw new NotSupportedException("This server cannot tombstone grids.");
    }

    /// <summary>
    /// The plain server's tombstones, in a file next to its records, written before the command answers. The world
    /// loaded at start can be older than a removal, so the first frame of each session closes every tombstoned grid.
    /// A tombstone lasts a day, and after that until a world save newer than it is written (a week at most).
    /// </summary>
    internal sealed class PluginLocalTombstones
    {
        private static readonly TimeSpan Floor = TimeSpan.FromDays(1),
            Longest = TimeSpan.FromDays(7);
        private const int MaxPerPlugin = 4096,
            MaxTotal = 16384;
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
            entries = File.Exists(path)
                ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllBytes(path))
                    ?? throw new InvalidDataException("Empty tombstone store.")
                : new List<Entry>();
        }

        public void Add(string plugin, long[] gridIds, DateTime now)
        {
            lock (sync)
            {
                var kept = Live(now)
                    .Where(entry => entry.Plugin != plugin || !gridIds.Contains(entry.Id))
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
                foreach (var entry in entries)
                    (MyAPIGateway.Entities.GetEntityById(entry.Id) as IMyCubeGrid)?.Close();
                var kept = Live(now);
                if (kept.Count != entries.Count)
                    Write(kept);
            }
        }

        private List<Entry> Live(DateTime now)
        {
            DateTime saved = WorldSaved();
            return entries
                .Where(entry =>
                    now < entry.Created + Floor
                    || (entry.Created >= saved && now < entry.Created + Longest)
                )
                .ToList();
        }

        private void Write(List<Entry> kept)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(kept);
            DurableFile.Write(path, output => output.Write(bytes, 0, bytes.Length));
            entries = kept;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DateTime WorldSaved()
        {
            string folder = MyAPIGateway.Session?.CurrentPath;
            string file = folder == null ? null : Path.Combine(folder, "Sandbox.sbc");
            return file != null && File.Exists(file)
                ? File.GetLastWriteTimeUtc(file)
                : DateTime.MinValue;
        }
    }
}
