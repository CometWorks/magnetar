using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Clustering;
using PluginSdk.Storage;
using Xunit;

namespace PluginSdkTests
{
    // Reads and sets the CLUSTER_* process environment, like PluginStorageTests.
    [Collection("ServerControl")]
    public sealed class SharedStoreTests : IDisposable
    {
        private const string Id = "Cluster State.dll";
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "shared-store-" + Guid.NewGuid().ToString("N")
        );
        private readonly string[] saved;
        private static readonly string[] Variables =
        {
            "CLUSTER_NODE_ID",
            "CLUSTER_GATEWAY_REGISTRY",
            PluginStorage.SharedRootVariable,
            PluginStorage.StorageServiceVariable,
        };

        public SharedStoreTests()
        {
            PluginCluster.BindOwner(Id, typeof(SharedStoreTests).Assembly);
            saved = Variables.Select(Environment.GetEnvironmentVariable).ToArray();
            foreach (string variable in Variables)
                Environment.SetEnvironmentVariable(variable, null);
            PluginStorage.ConfigureStandalone(root);
        }

        public void Dispose()
        {
            for (int i = 0; i < Variables.Length; i++)
                Environment.SetEnvironmentVariable(Variables[i], saved[i]);
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }

        private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

        private static string Text(StoreResult result) => Encoding.UTF8.GetString(result.Data);

        [Fact]
        public async Task RecordsAreFilesOfTheSharedDirectoryWithCompareAndSet()
        {
            SharedStore store = PluginStorage.GetSharedStore(Id);
            Assert.Equal(StoreCode.NotFound, (await store.GetAsync("Players/1.xml")).Code);

            StoreResult created = await store.PutAsync(
                "Players/1.xml",
                Bytes("one"),
                StoreCondition.Absent
            );
            Assert.True(created.Ok);
            string file = Path.Combine(PluginStorage.GetSharedDirectory(Id), "Players", "1.xml");
            Assert.Equal("one", File.ReadAllText(file));

            StoreResult second = await store.PutAsync(
                "Players/1.xml",
                Bytes("two"),
                StoreCondition.Absent
            );
            Assert.Equal(StoreCode.Conflict, second.Code);
            Assert.Equal(created.Version, second.Version);

            StoreResult read = await store.GetAsync("Players/1.xml");
            Assert.Equal(("one", created.Version), (Text(read), read.Version));
            Assert.Equal(
                StoreCode.NotModified,
                (await store.GetAsync("Players/1.xml", read.Version)).Code
            );

            StoreResult updated = await store.PutAsync(
                "Players/1.xml",
                Bytes("two"),
                StoreCondition.IfVersion(read.Version)
            );
            Assert.True(updated.Ok);
            Assert.NotEqual(read.Version, updated.Version);
            Assert.Equal(
                StoreCode.Conflict,
                (
                    await store.PutAsync(
                        "Players/1.xml",
                        Bytes("3"),
                        StoreCondition.IfVersion(read.Version)
                    )
                ).Code
            );
            // A file edited by hand has the version of its new content.
            File.WriteAllText(file, "edited");
            Assert.Equal("edited", Text(await store.GetAsync("Players/1.xml", updated.Version)));

            StoreResult stat = await store.StatAsync("Players/1.xml");
            Assert.Equal((StoreCode.Ok, 6L), (stat.Code, stat.Size));
            Assert.Equal(
                StoreCode.Conflict,
                (
                    await store.DeleteAsync(
                        "Players/1.xml",
                        StoreCondition.IfVersion(updated.Version)
                    )
                ).Code
            );
            Assert.True((await store.DeleteAsync("Players/1.xml", StoreCondition.Any)).Ok);
            Assert.True((await store.DeleteAsync("Players/1.xml", StoreCondition.Any)).Ok);
            Assert.False(File.Exists(file));
        }

        [Fact]
        public async Task InvalidKeysAndOversizedRecordsAreRefusedWithoutTouchingDisk()
        {
            SharedStore store = PluginStorage.GetSharedStore(Id);
            foreach (
                string key in new[]
                {
                    "",
                    "../x",
                    "/x",
                    "a/../b",
                    "a//b",
                    "a/",
                    ".hidden",
                    "a/.~tmp",
                    "a\\b",
                    null,
                }
            )
            {
                Assert.Equal(StoreCode.Invalid, (await store.GetAsync(key)).Code);
                Assert.Equal(
                    StoreCode.Invalid,
                    (await store.PutAsync(key, Bytes("x"), StoreCondition.Any)).Code
                );
            }
            Assert.Equal(StoreCode.Invalid, (await store.GetAsync(new string('k', 600))).Code);
            Assert.Equal(
                StoreCode.TooLarge,
                (
                    await store.PutAsync(
                        "big",
                        new byte[SharedStore.MaxRecordBytes + 1],
                        StoreCondition.Any
                    )
                ).Code
            );
            Assert.Equal(StoreCode.Invalid, (await store.ListAsync("../")).Code);
            Assert.False(
                Directory.Exists(Path.Combine(root, "plugins", PluginStorage.FolderName(Id)))
            );
        }

        [Fact]
        public async Task ListingsAreSortedAndShallowListingsShowFolders()
        {
            SharedStore store = PluginStorage.GetSharedStore(Id);
            foreach (
                string key in new[]
                {
                    "GridBackups/b/2/x.sbc",
                    "GridBackups/a/1/x.sbc",
                    "GridBackups/a/1/y.sbc",
                    "GridBackups/a/note",
                    "live.cfg",
                }
            )
                Assert.True((await store.PutAsync(key, Bytes(key), StoreCondition.Absent)).Ok);
            File.WriteAllText(
                Path.Combine(PluginStorage.GetSharedDirectory(Id), ".~temporary"),
                "x"
            );

            StoreListing all = await store.ListAsync();
            Assert.Equal(
                new[]
                {
                    "GridBackups/a/1/x.sbc",
                    "GridBackups/a/1/y.sbc",
                    "GridBackups/a/note",
                    "GridBackups/b/2/x.sbc",
                    "live.cfg",
                },
                all.Entries.Select(entry => entry.Key)
            );
            Assert.All(all.Entries, entry => Assert.False(entry.IsFolder));
            Assert.Equal("GridBackups/a/note".Length, all.Entries[2].Size);

            StoreListing top = await store.ListAsync("", shallow: true);
            Assert.Equal(
                new[] { ("GridBackups", true), ("live.cfg", false) },
                top.Entries.Select(entry => (entry.Key, entry.IsFolder))
            );
            StoreListing owner = await store.ListAsync("GridBackups/a/", shallow: true);
            Assert.Equal(
                new[] { ("GridBackups/a/1", true), ("GridBackups/a/note", false) },
                owner.Entries.Select(entry => (entry.Key, entry.IsFolder))
            );
            Assert.Equal(
                new[] { "GridBackups/a/1/x.sbc" },
                (await store.ListAsync("GridBackups/a/1/x")).Entries.Select(entry => entry.Key)
            );
            Assert.Empty((await store.ListAsync("Nothing/")).Entries);
        }

        [Fact]
        public async Task BlobsStreamAndCommitTogetherWithTheirRecord()
        {
            SharedStore store = PluginStorage.GetSharedStore(Id);
            var data = new byte[3 * 1024 * 1024 + 5];
            new Random(7).NextBytes(data);

            StoreUpload staged = await store.StageAsync(
                "GridBlobs/7/a.sbc",
                new MemoryStream(data)
            );
            Assert.True(staged.Ok);
            Assert.Equal(data.Length, staged.Size);
            Assert.Equal(StoreCode.NotFound, (await store.StatAsync("GridBlobs/7/a.sbc")).Code);

            // A failing condition applies nothing: the blob stays staged.
            await store.PutAsync("Players/7.xml", Bytes("old"), StoreCondition.Absent);
            StoreResult refused = await store.BatchAsync(
                new[]
                {
                    StoreOp.Commit(staged, StoreCondition.Absent),
                    StoreOp.Put("Players/7.xml", Bytes("new"), StoreCondition.Absent),
                }
            );
            Assert.Equal((StoreCode.Conflict, 1), (refused.Code, refused.FailedOp));
            Assert.Equal(StoreCode.NotFound, (await store.StatAsync("GridBlobs/7/a.sbc")).Code);

            StoreResult saved = await store.BatchAsync(
                new[]
                {
                    StoreOp.Commit(staged, StoreCondition.Absent),
                    StoreOp.Put(
                        "Players/7.xml",
                        Bytes("new"),
                        StoreCondition.IfVersion(refused.Version)
                    ),
                }
            );
            Assert.True(saved.Ok);
            // The same batch again, as after a lost answer: the blob is in place, the record conflicts with its own content.
            StoreResult again = await store.BatchAsync(
                new[]
                {
                    StoreOp.Commit(staged, StoreCondition.Absent),
                    StoreOp.Put(
                        "Players/7.xml",
                        Bytes("new"),
                        StoreCondition.IfVersion(refused.Version)
                    ),
                }
            );
            Assert.Equal(
                (StoreCode.Conflict, 1, saved.Version),
                (again.Code, again.FailedOp, again.Version)
            );

            var back = new MemoryStream();
            StoreResult download = await store.DownloadAsync("GridBlobs/7/a.sbc", back);
            Assert.True(download.Ok);
            Assert.Equal(data, back.ToArray());
            Assert.Equal(StoreCode.TooLarge, (await store.GetAsync("GridBlobs/7/a.sbc")).Code);

            // Blobs are written once.
            Assert.Equal(
                StoreCode.Conflict,
                (
                    await store.UploadAsync(
                        "GridBlobs/7/a.sbc",
                        new MemoryStream(Bytes("other")),
                        StoreCondition.Absent
                    )
                ).Code
            );
            Assert.True(
                (
                    await store.UploadAsync(
                        "GridBlobs/7/b.sbc",
                        new MemoryStream(Bytes("small")),
                        StoreCondition.Absent
                    )
                ).Ok
            );
            Assert.Equal(
                StoreCode.NotFound,
                (await store.DownloadAsync("GridBlobs/7/none", new MemoryStream())).Code
            );
        }

        [Fact]
        public async Task ConcurrentWritersLoseNoUpdate()
        {
            SharedStore store = PluginStorage.GetSharedStore(Id);
            const int Writers = 8,
                Each = 25;
            await Task.WhenAll(
                Enumerable
                    .Range(0, Writers)
                    .Select(writer =>
                        Task.Run(async () =>
                        {
                            for (int n = 0; n < Each; n++)
                                while (true)
                                {
                                    StoreResult read = await store.GetAsync("Players/9.xml");
                                    string lines = read.Ok ? Text(read) : "";
                                    StoreResult put = await store.PutAsync(
                                        "Players/9.xml",
                                        Bytes(lines + writer + "-" + n + "\n"),
                                        StoreCondition.IfVersion(read.Version)
                                    );
                                    if (put.Ok)
                                        break;
                                    Assert.Equal(StoreCode.Conflict, put.Code);
                                }
                        })
                    )
            );
            string[] entries = Text(await store.GetAsync("Players/9.xml"))
                .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(Writers * Each, entries.Length);
            Assert.Equal(Writers * Each, entries.Distinct().Count());
        }

        private sealed class RecordingProvider : ISharedStoreProvider
        {
            public readonly List<string> Calls = new List<string>();
            public bool Throw;

            private Task<T> Answer<T>(string call, T result)
            {
                lock (Calls)
                    Calls.Add(call);
                if (Throw)
                    throw new IOException("link down");
                return Task.FromResult(result);
            }

            public Task<StoreResult> GetAsync(
                string key,
                string unlessVersion,
                CancellationToken cancel
            ) =>
                cancel.IsCancellationRequested
                    ? Task.FromCanceled<StoreResult>(cancel)
                    : Answer("get " + key, new StoreResult(StoreCode.Ok, "v", Bytes("remote")));

            public Task<StoreResult> StatAsync(string key, CancellationToken cancel) =>
                Answer("stat " + key, new StoreResult(StoreCode.Ok));

            public Task<StoreListing> ListAsync(
                string prefix,
                bool shallow,
                CancellationToken cancel
            ) =>
                Answer(
                    "list " + prefix,
                    new StoreListing(
                        StoreCode.Ok,
                        new[] { new StoreEntry(prefix + "Players/1.xml", false, 3, default) }
                    )
                );

            public Task<StoreResult> DownloadAsync(
                string key,
                Stream destination,
                CancellationToken cancel
            ) => Answer("download " + key, new StoreResult(StoreCode.Ok));

            public Task<StoreUpload> StageAsync(
                string key,
                Stream source,
                CancellationToken cancel
            ) =>
                Answer(
                    "stage " + key,
                    new StoreUpload(StoreCode.Ok, key, Guid.NewGuid(), 0, new byte[32])
                );

            public Task<StoreResult> BatchAsync(
                IReadOnlyList<StoreOp> ops,
                CancellationToken cancel
            ) =>
                Answer(
                    "batch " + string.Join(",", ops.Select(op => op.Kind + " " + op.Key)),
                    new StoreResult(StoreCode.Ok)
                );
        }

        [Fact]
        public async Task AClusterWithAStorageServiceUsesItsProviderAndNeverLocalFiles()
        {
            Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
            Environment.SetEnvironmentVariable(PluginStorage.SharedRootVariable, root);
            Environment.SetEnvironmentVariable(
                PluginStorage.StorageServiceVariable,
                "tcp://10.0.0.1:27316"
            );
            SharedStore store = PluginStorage.GetSharedStore(Id);
            string prefix = "plugins/" + PluginStorage.FolderName(Id) + "/";

            // The cluster plugin has not registered yet: unavailable, and no file appears on this host.
            Assert.Equal(
                StoreCode.Unavailable,
                (await store.PutAsync("live.cfg", Bytes("x"), StoreCondition.Any)).Code
            );
            Assert.Equal(StoreCode.Unavailable, (await store.ListAsync()).Code);
            Assert.Equal(
                StoreCode.Unavailable,
                (await store.StageAsync("blob", new MemoryStream())).Code
            );
            Assert.False(Directory.Exists(root));

            var provider = new RecordingProvider();
            Assert.True(PluginStorage.RegisterStoreProvider(provider));
            try
            {
                Assert.False(PluginStorage.RegisterStoreProvider(new RecordingProvider()));
                Assert.Equal("remote", Text(await store.GetAsync("live.cfg")));
                Assert.Equal(
                    new[] { "Players/1.xml" },
                    (await store.ListAsync()).Entries.Select(entry => entry.Key)
                );
                StoreUpload staged = await store.StageAsync(
                    "GridBlobs/1/a.sbc",
                    new MemoryStream()
                );
                Assert.True(
                    (
                        await store.BatchAsync(
                            new[]
                            {
                                StoreOp.Commit(staged, StoreCondition.Absent),
                                StoreOp.Delete("old", StoreCondition.Any),
                            }
                        )
                    ).Ok
                );
                Assert.Equal(
                    new[]
                    {
                        "get " + prefix + "live.cfg",
                        "list " + prefix,
                        "stage " + prefix + "GridBlobs/1/a.sbc",
                        "batch Commit " + prefix + "GridBlobs/1/a.sbc,Delete " + prefix + "old",
                    },
                    provider.Calls
                );
                // A staged blob of another plugin's key space is refused.
                var foreign = new StoreUpload(
                    StoreCode.Ok,
                    "plugins/other/blob",
                    Guid.NewGuid(),
                    0,
                    new byte[32]
                );
                Assert.Equal(
                    StoreCode.Invalid,
                    (
                        await store.BatchAsync(
                            new[] { StoreOp.Commit(foreign, StoreCondition.Any) }
                        )
                    ).Code
                );

                // A provider that throws, and a canceled call, are result codes.
                using (var canceled = new CancellationTokenSource())
                {
                    canceled.Cancel();
                    Assert.Equal(
                        StoreCode.Timeout,
                        (await store.GetAsync("live.cfg", cancel: canceled.Token)).Code
                    );
                }
                provider.Throw = true;
                Assert.Equal(StoreCode.Unavailable, (await store.GetAsync("live.cfg")).Code);
                Assert.Equal(StoreCode.Unavailable, (await store.ListAsync()).Code);
                Assert.Equal(
                    StoreCode.Unavailable,
                    (await store.UploadAsync("b", new MemoryStream(), StoreCondition.Any)).Code
                );
            }
            finally
            {
                Assert.True(PluginStorage.UnregisterStoreProvider(provider));
            }
            Assert.False(Directory.Exists(root));
        }

        [Fact]
        public async Task AClusterOnOneHostWithoutAServiceUsesTheSharedRoot()
        {
            Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
            Environment.SetEnvironmentVariable(PluginStorage.SharedRootVariable, root);
            SharedStore store = PluginStorage.GetSharedStore(Id);
            Assert.True((await store.PutAsync("live.cfg", Bytes("x"), StoreCondition.Absent)).Ok);
            Assert.True(
                File.Exists(Path.Combine(root, "plugins", PluginStorage.FolderName(Id), "live.cfg"))
            );

            // Neither a shared root nor a service: unavailable, as GetSharedDirectory refuses.
            Environment.SetEnvironmentVariable(PluginStorage.SharedRootVariable, null);
            Assert.Equal(StoreCode.Unavailable, (await store.GetAsync("live.cfg")).Code);
        }

        [Fact]
        public async Task AWriteWaitsForAnotherProcessesWriteLock()
        {
            // Another process holds the byte-range lock, as a second node of a cluster on one host does
            // while it writes. Needs python3 for that process; skipped where there is none.
            if (Environment.OSVersion.Platform != PlatformID.Unix)
                return;
            Directory.CreateDirectory(root);
            string lockFile = Path.Combine(root, ".storage-local.lock");
            // Arguments, not ArgumentList: the tests also build for .NET Framework 4.8 on Windows
            const string script =
                "import fcntl,sys,time\nf=open(sys.argv[1],'a+b')\nfcntl.lockf(f,fcntl.LOCK_EX,1,0)\nprint('held',flush=True)\ntime.sleep(2)";
            var start = new System.Diagnostics.ProcessStartInfo("python3")
            {
                Arguments = "-c \"" + script + "\" \"" + lockFile + "\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            System.Diagnostics.Process holder;
            try
            {
                holder = System.Diagnostics.Process.Start(start);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return;
            }
            using (holder)
            {
                Assert.Equal("held", await holder.StandardOutput.ReadLineAsync());
                SharedStore store = PluginStorage.GetSharedStore(Id);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Task<StoreResult> writing = store.PutAsync(
                    "live.cfg",
                    Bytes("x"),
                    StoreCondition.Any
                );
                Assert.True(watch.ElapsedMilliseconds < 200, "the call returns its task at once");
                // Reads take no lock.
                Assert.Equal(StoreCode.NotFound, (await store.GetAsync("live.cfg")).Code);
                Assert.True((await writing).Ok);
                Assert.InRange(watch.ElapsedMilliseconds, 1000, 4500);
                holder.WaitForExit();
            }
        }

        [Fact]
        public void TheStoreIsBoundToTheCallersIdentity()
        {
            Assert.Throws<InvalidOperationException>(() =>
                PluginStorage.GetSharedStore("Some Other Plugin")
            );
        }
    }
}
