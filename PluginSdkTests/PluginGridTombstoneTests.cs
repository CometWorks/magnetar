using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Clustering;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using Xunit;
using Fake = PluginSdk.Tests.PluginViewTests.Fake;

namespace PluginSdk.Tests
{
    [Collection("ServerControl")]
    public sealed class PluginGridTombstoneTests
    {
        private const string Id = "Cluster State.dll";
        private static readonly TimeSpan T = TimeSpan.FromSeconds(5);

        private static PluginClusterClient Client()
        {
            PluginCluster.BindOwner(Id, typeof(PluginGridTombstoneTests).Assembly);
            return PluginCluster.ForPlugin(Id);
        }

        private static async Task<PluginGlobalCommandResult> Run(
            StandalonePluginProvider provider,
            Task<PluginGlobalCommandResult> call
        )
        {
            for (int i = 0; i < 200 && !call.IsCompleted; i++)
            {
                provider.Update();
                await Task.Delay(5);
            }
            return await call;
        }

        /// <summary>A top-level grid that records its close.</summary>
        private static IMyCubeGrid Grid(long id, List<long> closed)
        {
            IMyCubeGrid self = null;
            self = Fake.Create<IMyCubeGrid>(
                new Dictionary<string, Func<object[], object>>
                {
                    ["EntityId"] = _ => id,
                    ["GetTopMostParent"] = _ => self,
                    ["Close"] = _ =>
                    {
                        closed.Add(id);
                        return null;
                    },
                }
            );
            return self;
        }

        private static void InWorld(string folder, IMyCubeGrid[] grids, Action body)
        {
            var oldSession = MyAPIGateway.Session;
            var oldEntities = MyAPIGateway.Entities;
            try
            {
                MyAPIGateway.Session = Fake.Create<IMySession>(
                    new Dictionary<string, Func<object[], object>> { ["CurrentPath"] = _ => folder }
                );
                MyAPIGateway.Entities = Fake.Create<IMyEntities>(
                    new Dictionary<string, Func<object[], object>>
                    {
                        ["GetEntityById"] = args =>
                            Array.Find(grids, grid => grid.EntityId == (long)args[0]),
                    }
                );
                body();
            }
            finally
            {
                MyAPIGateway.Session = oldSession;
                MyAPIGateway.Entities = oldEntities;
            }
        }

        [Fact]
        public async Task Plain_server_keeps_a_commands_tombstones_on_disk_and_closes_them_at_world_load()
        {
            string root = Path.Combine(Path.GetTempPath(), "plugin-tombstones-" + Guid.NewGuid());
            var client = Client();
            var provider = new StandalonePluginProvider(root);
            try
            {
                Assert.True(PluginCluster.Register(provider));
                using var store = client.RegisterGlobalCommand(
                    "store",
                    payload =>
                    {
                        client.TombstoneGrids(new long[] { 20, 10, 20 });
                        if (payload[0] == 1)
                            throw new InvalidOperationException("refused");
                        if (payload[0] == 2)
                            client.TombstoneGrids(
                                Enumerable
                                    .Range(100, PluginGridTombstones.MaxGrids)
                                    .Select(i => (long)i)
                                    .ToArray()
                            );
                        return null;
                    }
                );
                Assert.Throws<InvalidOperationException>(() =>
                    client.TombstoneGrids(new long[] { 1 })
                );

                foreach (byte failing in new byte[] { 1, 2 })
                    Assert.Equal(
                        PluginResultCode.Invalid,
                        (
                            await Run(
                                provider,
                                client.ExecuteGlobalAsync(
                                    "store",
                                    new[] { failing },
                                    Guid.NewGuid(),
                                    T
                                )
                            )
                        ).Code
                    );
                Assert.False(File.Exists(Path.Combine(root, "tombstones.json"))); // a failed command tombstones nothing
                Assert.Equal(
                    PluginResultCode.Success,
                    (
                        await Run(
                            provider,
                            client.ExecuteGlobalAsync("store", new byte[] { 0 }, Guid.NewGuid(), T)
                        )
                    ).Code
                );
                PluginCluster.Unregister(provider);
                provider.Dispose();

                // A restart loads an older world that still has grid 10: the first frame closes it, once.
                provider = new StandalonePluginProvider(root);
                var closed = new List<long>();
                InWorld(
                    root,
                    new[] { Grid(10, closed), Grid(30, closed) },
                    () =>
                    {
                        provider.Update();
                        provider.Update();
                    }
                );
                Assert.Equal(new long[] { 10 }, closed);
            }
            finally
            {
                PluginCluster.Unregister(provider);
                provider.Dispose();
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public void Close_for_removal_closes_local_grids_all_or_none()
        {
            string root = Path.Combine(Path.GetTempPath(), "plugin-tombstones-" + Guid.NewGuid());
            var client = Client();
            var closed = new List<long>();
            Assert.Equal(
                PluginResultCode.Unavailable,
                client.CloseGridsForRemoval(new long[] { 1 })
            );
            var provider = new StandalonePluginProvider(root);
            try
            {
                Assert.True(PluginCluster.Register(provider));
                InWorld(
                    root,
                    new[] { Grid(1, closed), Grid(2, closed) },
                    () =>
                    {
                        Assert.Equal(
                            PluginResultCode.Invalid,
                            client.CloseGridsForRemoval(new long[0])
                        );
                        Assert.Equal(
                            PluginResultCode.Fenced,
                            client.CloseGridsForRemoval(new long[] { 1, 3 })
                        );
                        Assert.Empty(closed);
                        Assert.Equal(
                            PluginResultCode.Success,
                            client.CloseGridsForRemoval(new long[] { 2, 1, 2 })
                        );
                    }
                );
                Assert.Equal(new long[] { 2, 1 }, closed);
            }
            finally
            {
                PluginCluster.Unregister(provider);
                provider.Dispose();
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public async Task Cluster_hands_a_commands_tombstones_to_its_provider_or_refuses_them()
        {
            var client = Client();
            string previous = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
            Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
            var older = new LedgerProvider();
            var provider = new TombstoneProvider();
            try
            {
                Func<byte[], byte[]> handler = payload =>
                {
                    client.TombstoneGrids(new long[] { 30, 10, 30 });
                    if (payload[0] == 1)
                        throw new InvalidOperationException("refused");
                    return null;
                };

                // A cluster build without tombstones refuses them: the command fails, and nothing is closed.
                Assert.True(PluginCluster.Register(older));
                using (client.RegisterGlobalCommand("store", handler))
                    Assert.Equal(
                        PluginResultCode.Invalid,
                        (await older.Run(new byte[] { 0 })).Code
                    );
                Assert.Equal(
                    PluginResultCode.Unsupported,
                    client.CloseGridsForRemoval(new long[] { 1 })
                );
                PluginCluster.Unregister(older);

                Assert.True(PluginCluster.Register(provider));
                using (client.RegisterGlobalCommand("store", handler))
                {
                    Assert.Equal(
                        PluginResultCode.Invalid,
                        (await provider.Run(new byte[] { 1 })).Code
                    );
                    Assert.Empty(provider.Tombstoned);
                    Assert.Equal(
                        PluginResultCode.Success,
                        (await provider.Run(new byte[] { 0 })).Code
                    );
                }
                var (plugin, ids) = Assert.Single(provider.Tombstoned);
                Assert.Equal(Id, plugin);
                Assert.Equal(new long[] { 10, 30 }, ids);
            }
            finally
            {
                PluginCluster.Unregister(older);
                PluginCluster.Unregister(provider);
                Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", previous);
            }
        }

        private sealed class TombstoneProvider : LedgerProvider, IPluginClusterGridTombstoneProvider
        {
            public readonly List<(string, long[])> Tombstoned = new List<(string, long[])>();

            public void TombstoneGrids(string plugin, long[] gridIds) =>
                Tombstoned.Add((plugin, gridIds));
        }

        /// <summary>A World Authority whose ledger runs every command once, at once.</summary>
        private class LedgerProvider : IPluginClusterProvider, IPluginGlobalCommandLedger
        {
            private Func<PluginMessage, Task<byte[]>> handler;

            public async Task<PluginGlobalCommandResult> Run(byte[] payload) =>
                PluginGlobalCommands.Decode(
                    new PluginResult
                    {
                        Code = PluginResultCode.Success,
                        Payload = await handler(
                            new PluginMessage { OperationId = Guid.NewGuid(), Payload = payload }
                        ),
                    }
                );

            public PluginGlobalCommandResult Execute(
                string plugin,
                string command,
                Guid operationId,
                byte[] payload,
                Func<byte[], byte[]> run
            )
            {
                try
                {
                    return new PluginGlobalCommandResult
                    {
                        Code = PluginResultCode.Success,
                        Payload = run(payload),
                    };
                }
                catch (Exception error)
                {
                    return new PluginGlobalCommandResult
                    {
                        Code = PluginResultCode.Invalid,
                        Error = error.Message,
                    };
                }
            }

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
                Func<PluginMessage, Task<byte[]>> handle
            )
            {
                if (topic.StartsWith(PluginGlobalCommands.TopicPrefix))
                    handler = handle;
                return new MemoryStream();
            }
        }
    }
}
