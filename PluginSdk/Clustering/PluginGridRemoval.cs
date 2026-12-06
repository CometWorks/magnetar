#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PluginSdk.Clustering
{
    /// <summary>A grid removal a plugin recorded and has not confirmed yet (GridRemoval.md).</summary>
    public sealed class PluginGridRemoval
    {
        /// <summary>The most grids one removal may name.</summary>
        public const int MaxGrids = 256;

        /// <summary>The largest record one removal may carry: a reference to the plugin's data, not the data.</summary>
        public const int MaxRecordBytes = 4096;

        public Guid OperationId { get; set; }

        /// <summary>The removed grid ids, sorted.</summary>
        public long[] GridIds { get; set; }

        /// <summary>The plugin's record, as given to <see cref="PluginClusterClient.RecordGridRemovalAsync"/>.</summary>
        public byte[] Record { get; set; }
    }

    /// <summary>
    /// Optional provider capability: grid removals that no older save can undo. A cluster provider without it answers
    /// <see cref="PluginResultCode.Unsupported"/>. The contract is in the PluginSdk handbook, GridRemoval.md.
    /// </summary>
    public interface IPluginClusterGridRemovalProvider
    {
        /// <summary>
        /// Record the removal and tombstone <paramref name="gridIds"/> (sorted, distinct, at most
        /// <see cref="PluginGridRemoval.MaxGrids"/>; <paramref name="record"/> at most
        /// <see cref="PluginGridRemoval.MaxRecordBytes"/>, never null). Success only once a recoverable global save
        /// holds both. Once per (plugin, operation id) while its tombstones last: a repeat with the same ids and record
        /// answers Success and records nothing new; other ids or another record is Conflict. Conflict, Invalid,
        /// Unsupported and Capacity only when nothing was recorded.
        /// </summary>
        Task<PluginResult> RecordGridRemovalAsync(
            string plugin,
            long[] gridIds,
            byte[] record,
            Guid operationId,
            TimeSpan timeout,
            CancellationToken cancellationToken
        );

        /// <summary>
        /// The plugin's removals that a recoverable global save holds (that would answer Success) and that it has not
        /// confirmed, oldest first, from the World Authority's own state.
        /// </summary>
        Task<IReadOnlyList<PluginGridRemoval>> UnconfirmedGridRemovalsAsync(
            string plugin,
            CancellationToken cancellationToken
        );

        /// <summary>Drop the removal from the unconfirmed list; Success also when it is not there. Tombstones stay.</summary>
        Task<PluginResult> ConfirmGridRemovalAsync(
            string plugin,
            Guid operationId,
            CancellationToken cancellationToken
        );
    }

    /// <summary>
    /// The plain-server removals: in memory, answered at once, each kept until confirmed. No tombstones and no sweep:
    /// this process's world is the only copy, and a crash rolls it back to its last save as it does any change.
    /// </summary>
    internal sealed class PluginLocalGridRemovals : IPluginClusterGridRemovalProvider
    {
        public static readonly PluginLocalGridRemovals Instance = new PluginLocalGridRemovals();
        private readonly List<(string Plugin, PluginGridRemoval Removal)> unconfirmed =
            new List<(string, PluginGridRemoval)>();

        public Task<PluginResult> RecordGridRemovalAsync(
            string plugin,
            long[] gridIds,
            byte[] record,
            Guid operationId,
            TimeSpan timeout,
            CancellationToken cancellationToken
        )
        {
            lock (unconfirmed)
            {
                var recorded = unconfirmed
                    .FirstOrDefault(entry =>
                        entry.Plugin == plugin && entry.Removal.OperationId == operationId
                    )
                    .Removal;
                if (recorded != null)
                    return Task.FromResult(
                        new PluginResult
                        {
                            Code =
                                recorded.GridIds.SequenceEqual(gridIds)
                                && recorded.Record.SequenceEqual(record)
                                    ? PluginResultCode.Success
                                    : PluginResultCode.Conflict,
                        }
                    );
                unconfirmed.Add(
                    (
                        plugin,
                        new PluginGridRemoval
                        {
                            OperationId = operationId,
                            GridIds = gridIds,
                            Record = record,
                        }
                    )
                );
            }
            return Task.FromResult(new PluginResult { Code = PluginResultCode.Success });
        }

        public Task<IReadOnlyList<PluginGridRemoval>> UnconfirmedGridRemovalsAsync(
            string plugin,
            CancellationToken cancellationToken
        )
        {
            lock (unconfirmed)
                return Task.FromResult<IReadOnlyList<PluginGridRemoval>>(
                    unconfirmed
                        .Where(entry => entry.Plugin == plugin)
                        .Select(entry => new PluginGridRemoval
                        {
                            OperationId = entry.Removal.OperationId,
                            GridIds = (long[])entry.Removal.GridIds.Clone(),
                            Record = (byte[])entry.Removal.Record.Clone(),
                        })
                        .ToArray()
                );
        }

        public Task<PluginResult> ConfirmGridRemovalAsync(
            string plugin,
            Guid operationId,
            CancellationToken cancellationToken
        )
        {
            lock (unconfirmed)
                unconfirmed.RemoveAll(entry =>
                    entry.Plugin == plugin && entry.Removal.OperationId == operationId
                );
            return Task.FromResult(new PluginResult { Code = PluginResultCode.Success });
        }
    }
}
