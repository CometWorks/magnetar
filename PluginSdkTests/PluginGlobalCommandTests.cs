using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Clustering;
using Xunit;

namespace PluginSdk.Tests
{
    [Collection("ServerControl")]
    public sealed class PluginGlobalCommandTests
    {
        private const string Id = "Cluster State.dll";

        private static PluginClusterClient Client()
        {
            PluginCluster.BindOwner(Id, typeof(PluginGlobalCommandTests).Assembly);
            return PluginCluster.ForPlugin(Id);
        }

        private static async Task<T> Run<T>(StandalonePluginProvider provider, Task<T> call)
        {
            for (int i = 0; i < 200 && !call.IsCompleted; i++)
            {
                provider.Update();
                await Task.Delay(5);
            }
            return await call;
        }

        [Fact]
        public async Task Plain_server_runs_a_global_command_once_per_operation_id()
        {
            string root = Path.Combine(Path.GetTempPath(), "plugin-global-" + Guid.NewGuid());
            var client = Client();
            var provider = new StandalonePluginProvider(root);
            Assert.True(PluginCluster.Register(provider));
            try
            {
                int runs = 0;
                using var command = client.RegisterGlobalCommand(
                    "grant",
                    payload =>
                    {
                        runs++;
                        if (payload[0] == 0)
                            throw new InvalidOperationException("refused");
                        if (payload[0] == 1)
                            return new byte[5000];
                        return new[] { (byte)(payload[0] * 2) };
                    }
                );
                Assert.NotNull(command);
                Guid a = Guid.NewGuid(),
                    b = Guid.NewGuid();
                TimeSpan t = TimeSpan.FromSeconds(2);
                var first = await Run(
                    provider,
                    client.ExecuteGlobalAsync("grant", new byte[] { 21 }, a, t)
                );
                Assert.Equal(PluginResultCode.Success, first.Code);
                Assert.Equal(new byte[] { 42 }, first.Payload);
                // No event says a world save was written, so a plain server answers the save wait at once.
                var saved = await Run(provider, client.UntilGlobalCommandSavedAsync("grant", a, t));
                Assert.Equal(PluginResultCode.Success, saved.Code);
                var unknown = await Run(
                    provider,
                    client.UntilGlobalCommandSavedAsync("grant", Guid.NewGuid(), t)
                );
                Assert.Equal(PluginResultCode.NotFound, unknown.Code);
                var retry = await Run(
                    provider,
                    client.ExecuteGlobalAsync("grant", new byte[] { 21 }, a, t)
                );
                Assert.Equal(new byte[] { 42 }, retry.Payload);
                Assert.Equal(1, runs); // the retry replayed, did not run
                var reused = await Run(
                    provider,
                    client.ExecuteGlobalAsync("grant", new byte[] { 22 }, a, t)
                );
                Assert.Equal(PluginResultCode.Conflict, reused.Code);
                var failed = await Run(
                    provider,
                    client.ExecuteGlobalAsync("grant", new byte[] { 0 }, b, t)
                );
                Assert.Equal(PluginResultCode.Invalid, failed.Code);
                Assert.Equal("refused", failed.Error);
                var failedAgain = await Run(
                    provider,
                    client.ExecuteGlobalAsync("grant", new byte[] { 0 }, b, t)
                );
                Assert.Equal("refused", failedAgain.Error);
                Assert.Equal(2, runs); // a stored failure replays too
                var large = await Run(
                    provider,
                    client.ExecuteGlobalAsync("grant", new byte[] { 1 }, Guid.NewGuid(), t)
                );
                Assert.Equal(PluginResultCode.Invalid, large.Code);
                Assert.Contains("4096", large.Error);
                var missing = await Run(
                    provider,
                    client.ExecuteGlobalAsync("nobody", null, Guid.NewGuid(), t)
                );
                Assert.Equal(PluginResultCode.Unsupported, missing.Code);
                Assert.Equal(
                    PluginResultCode.Invalid,
                    (await client.ExecuteGlobalAsync("bad\\name", null, Guid.NewGuid(), t)).Code
                );
            }
            finally
            {
                PluginCluster.Unregister(provider);
                provider.Dispose();
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public void Cluster_without_a_ledger_offers_no_global_command()
        {
            var client = Client();
            string previous = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
            Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
            var provider = new NoLedgerProvider();
            try
            {
                Assert.True(PluginCluster.Register(provider));
                Assert.Null(client.RegisterGlobalCommand("grant", payload => payload));
                Assert.Throws<ArgumentException>(() =>
                    client.RegisterGlobalCommand("", payload => payload)
                );
            }
            finally
            {
                PluginCluster.Unregister(provider);
                Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", previous);
            }
        }

        [Fact]
        public async Task Cluster_waits_on_the_world_authority_until_a_save_holds_the_outcome()
        {
            var client = Client();
            string previous = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
            Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
            var older = new LedgerProvider();
            var provider = new DurableLedgerProvider();
            Guid id = Guid.NewGuid();
            TimeSpan t = TimeSpan.FromSeconds(2);
            try
            {
                // A cluster build without the capability cannot tell.
                Assert.True(PluginCluster.Register(older));
                using (client.RegisterGlobalCommand("grant", payload => payload))
                    Assert.Equal(
                        PluginResultCode.Unsupported,
                        (await client.UntilGlobalCommandSavedAsync("grant", id, t)).Code
                    );
                PluginCluster.Unregister(older);

                Assert.True(PluginCluster.Register(provider));
                // The SDK owns global: topics, and a failed registration leaves no handler behind.
                Assert.Throws<ArgumentException>(() =>
                    client.RegisterHandler("global:grant", message => null)
                );
                using (provider.RegisterHandler(Id, "global:grant", message => null))
                    Assert.ThrowsAny<ArgumentException>(() =>
                        client.RegisterGlobalCommand("grant", payload => payload)
                    );
                var command = client.RegisterGlobalCommand("grant", payload => payload);
                async Task<PluginResultCode> Wait(
                    Action<TaskCompletionSource<PluginResultCode>> save
                )
                {
                    var wait = client.UntilGlobalCommandSavedAsync("grant", id, t);
                    Assert.False(wait.IsCompleted); // held on the World Authority until the save
                    save(provider.Saved);
                    return (await wait).Code;
                }
                Assert.Equal(
                    PluginResultCode.Success,
                    await Wait(save => save.SetResult(PluginResultCode.Success))
                );
                Assert.Equal((Id, "grant", id), provider.Waited);
                Assert.Equal(
                    PluginResultCode.NotFound,
                    await Wait(save => save.SetResult(PluginResultCode.NotFound))
                );
                Assert.Equal(
                    PluginResultCode.Unavailable,
                    await Wait(save => save.SetException(new InvalidOperationException("fenced")))
                );
                Assert.Equal(
                    PluginResultCode.Unavailable, // outside the contract: unknown
                    await Wait(save => save.SetResult(PluginResultCode.Capacity))
                );
                // The caller's timeout reaches the World Authority, which stops waiting then, not after 30 s.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var abandoned = await client.UntilGlobalCommandSavedAsync(
                    "grant",
                    id,
                    TimeSpan.FromMilliseconds(50)
                );
                Assert.Equal(PluginResultCode.Unavailable, abandoned.Code);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
                command.Dispose(); // removes the save wait with the command
                Assert.Equal(
                    PluginResultCode.Unsupported,
                    (await client.UntilGlobalCommandSavedAsync("grant", id, t)).Code
                );
            }
            finally
            {
                PluginCluster.Unregister(older);
                PluginCluster.Unregister(provider);
                Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", previous);
            }
        }

        private class LedgerProvider : NoLedgerProvider, IPluginGlobalCommandLedger
        {
            public PluginGlobalCommandResult Execute(
                string plugin,
                string command,
                Guid operationId,
                byte[] payload,
                Func<byte[], byte[]> handler
            ) => throw new NotSupportedException();
        }

        /// <summary>Holds every save wait until the test answers it.</summary>
        private sealed class DurableLedgerProvider
            : LedgerProvider,
                IPluginDurableGlobalCommandLedger
        {
            public TaskCompletionSource<PluginResultCode> Saved;
            public (string, string, Guid) Waited;

            public Task<PluginResultCode> UntilSavedAsync(
                string plugin,
                string command,
                Guid operationId,
                CancellationToken cancellationToken
            )
            {
                Waited = (plugin, command, operationId);
                var saved = Saved = new TaskCompletionSource<PluginResultCode>();
                cancellationToken.Register(() => saved.TrySetCanceled());
                return saved.Task;
            }
        }

        /// <summary>Dispatches requests to this process's handlers, as the World Authority would.</summary>
        private class NoLedgerProvider : IPluginClusterProvider
        {
            private readonly PluginHandlers handlers = new PluginHandlers();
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
            )
            {
                var reply = handlers.Enqueue(
                    new PluginMessage
                    {
                        Plugin = plugin,
                        Topic = topic,
                        OperationId = operationId,
                        Payload = payload,
                    },
                    () => true
                );
                handlers.Update();
                return reply;
            }

            public IDisposable RegisterHandler(
                string plugin,
                string topic,
                Func<PluginMessage, Task<byte[]>> handler
            ) => handlers.Register(plugin, topic, handler);
        }
    }
}
