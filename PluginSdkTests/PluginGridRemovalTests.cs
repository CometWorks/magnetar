using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Clustering;
using Xunit;

namespace PluginSdk.Tests
{
    [Collection("ServerControl")]
    public sealed class PluginGridRemovalTests
    {
        private const string Id = "Cluster State.dll";
        private static readonly TimeSpan T = TimeSpan.FromSeconds(5);

        private static PluginClusterClient Client()
        {
            PluginCluster.BindOwner(Id, typeof(PluginGridRemovalTests).Assembly);
            return PluginCluster.ForPlugin(Id);
        }

        [Fact]
        public async Task Plain_server_records_a_removal_once_until_it_is_confirmed()
        {
            var client = Client();
            Guid a = Guid.NewGuid();
            byte[] record = { 1, 2 };

            Assert.Equal(
                PluginResultCode.Success,
                (await client.RecordGridRemovalAsync(new long[] { 20, 10 }, record, a, T)).Code
            );
            // The same removal again, ids in another order: once per operation id.
            Assert.Equal(
                PluginResultCode.Success,
                (await client.RecordGridRemovalAsync(new long[] { 10, 20, 10 }, record, a, T)).Code
            );
            Assert.Equal(
                PluginResultCode.Conflict,
                (await client.RecordGridRemovalAsync(new long[] { 10 }, record, a, T)).Code
            );
            Assert.Equal(
                PluginResultCode.Conflict,
                (await client.RecordGridRemovalAsync(new long[] { 10, 20 }, null, a, T)).Code
            );

            var removal = Assert.Single(
                await client.UnconfirmedGridRemovalsAsync(),
                each => each.OperationId == a
            );
            Assert.Equal(new long[] { 10, 20 }, removal.GridIds);
            Assert.Equal(record, removal.Record);

            Assert.Equal(PluginResultCode.Success, (await client.ConfirmGridRemovalAsync(a)).Code);
            Assert.DoesNotContain(
                await client.UnconfirmedGridRemovalsAsync(),
                each => each.OperationId == a
            );
            Assert.Equal(PluginResultCode.Success, (await client.ConfirmGridRemovalAsync(a)).Code);
        }

        [Fact]
        public async Task A_removal_outside_the_limits_is_invalid()
        {
            var client = Client();
            var many = Enumerable.Range(1, PluginGridRemoval.MaxGrids + 1).Select(i => (long)i);
            foreach (
                var call in new[]
                {
                    client.RecordGridRemovalAsync(null, null, Guid.NewGuid(), T),
                    client.RecordGridRemovalAsync(new long[0], null, Guid.NewGuid(), T),
                    client.RecordGridRemovalAsync(many.ToArray(), null, Guid.NewGuid(), T),
                    client.RecordGridRemovalAsync(new long[] { 1 }, null, Guid.Empty, T),
                    client.RecordGridRemovalAsync(
                        new long[] { 1 },
                        new byte[PluginGridRemoval.MaxRecordBytes + 1],
                        Guid.NewGuid(),
                        T
                    ),
                }
            )
                Assert.Equal(PluginResultCode.Invalid, (await call).Code);
        }

        [Fact]
        public async Task Cluster_hands_removals_to_its_provider_or_answers_unsupported()
        {
            var client = Client();
            string previous = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
            Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
            var older = new OlderProvider();
            var provider = new RemovalProvider();
            try
            {
                Guid id = Guid.NewGuid();
                // No provider yet: unknown, not refused.
                Assert.Equal(
                    PluginResultCode.Unavailable,
                    (await client.RecordGridRemovalAsync(new long[] { 1 }, null, id, T)).Code
                );

                // A cluster build without the capability never pretends to remove durably.
                Assert.True(PluginCluster.Register(older));
                Assert.Equal(
                    PluginResultCode.Unsupported,
                    (await client.RecordGridRemovalAsync(new long[] { 1 }, null, id, T)).Code
                );
                Assert.Null(await client.UnconfirmedGridRemovalsAsync());
                Assert.Equal(
                    PluginResultCode.Unsupported,
                    (await client.ConfirmGridRemovalAsync(id)).Code
                );
                PluginCluster.Unregister(older);

                Assert.True(PluginCluster.Register(provider));
                var ids = new List<long> { 30, 10, 30 };
                byte[] record = { 9 };
                Assert.Equal(
                    PluginResultCode.Success,
                    (await client.RecordGridRemovalAsync(ids, record, id, T)).Code
                );
                ids.Add(40);
                record[0] = 0;
                var (plugin, gridIds, recorded, operation) = provider.Recorded;
                Assert.Equal(Id, plugin);
                Assert.Equal(new long[] { 10, 30 }, gridIds); // sorted, distinct, and copied
                Assert.Equal(new byte[] { 9 }, recorded);
                Assert.Equal(id, operation);
                Assert.Equal(
                    new byte[] { 9 },
                    Assert.Single(await client.UnconfirmedGridRemovalsAsync()).Record
                );
                Assert.Equal(
                    PluginResultCode.Success,
                    (await client.ConfirmGridRemovalAsync(id)).Code
                );
                Assert.Equal((Id, id), provider.Confirmed);

                // A provider that fails leaves the outcome unknown: retry with the same id.
                provider.Fail = true;
                Assert.Equal(
                    PluginResultCode.Unavailable,
                    (await client.RecordGridRemovalAsync(new long[] { 1 }, null, id, T)).Code
                );
                Assert.Null(await client.UnconfirmedGridRemovalsAsync());
            }
            finally
            {
                PluginCluster.Unregister(older);
                PluginCluster.Unregister(provider);
                Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", previous);
            }
        }

        private sealed class RemovalProvider : OlderProvider, IPluginClusterGridRemovalProvider
        {
            public bool Fail;
            public (string, long[], byte[], Guid) Recorded;
            public (string, Guid) Confirmed;

            public Task<PluginResult> RecordGridRemovalAsync(
                string plugin,
                long[] gridIds,
                byte[] record,
                Guid operationId,
                TimeSpan timeout,
                CancellationToken cancellationToken
            )
            {
                if (Fail)
                    throw new InvalidOperationException("World Authority unreachable");
                Recorded = (plugin, gridIds, record, operationId);
                return Task.FromResult(new PluginResult { Code = PluginResultCode.Success });
            }

            public Task<IReadOnlyList<PluginGridRemoval>> UnconfirmedGridRemovalsAsync(
                string plugin,
                CancellationToken cancellationToken
            )
            {
                if (Fail)
                    throw new InvalidOperationException("World Authority unreachable");
                return Task.FromResult<IReadOnlyList<PluginGridRemoval>>(
                    new[] { new PluginGridRemoval { Record = Recorded.Item3 } }
                );
            }

            public Task<PluginResult> ConfirmGridRemovalAsync(
                string plugin,
                Guid operationId,
                CancellationToken cancellationToken
            )
            {
                Confirmed = (plugin, operationId);
                return Task.FromResult(new PluginResult { Code = PluginResultCode.Success });
            }
        }

        private class OlderProvider : IPluginClusterProvider
        {
            public NodeContext Context => new NodeContext { Node = "node-1", Available = true };
            public event Action ContextChanged
            {
                add { }
                remove { }
            }

            public Task<PluginResult> ExecuteAsync(
                PluginRequest request,
                CancellationToken cancellationToken
            ) => Task.FromResult(PluginResult.Failure(PluginResultCode.Unsupported));

            public Task<PluginResult> RequestAsync(
                string plugin,
                PluginTarget target,
                string topic,
                byte[] payload,
                Guid operationId,
                TimeSpan timeout,
                CancellationToken cancellationToken
            ) => Task.FromResult(PluginResult.Failure(PluginResultCode.Unsupported));

            public IDisposable RegisterHandler(
                string plugin,
                string topic,
                Func<PluginMessage, Task<byte[]>> handler
            ) => throw new NotSupportedException();
        }
    }
}
