#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PluginSdk.Storage
{
    /// <summary>
    /// <see cref="SharedStore"/> on plain files: the backend of a plain dedicated server, and of a cluster
    /// on one host that runs no storage service. A key is a file path under the root, the same layout the
    /// cluster's storage service uses, so data moves between the two without conversion. All work runs on
    /// the thread pool. Writers in several processes are serialized by a lock file.
    /// </summary>
    internal sealed class LocalSharedStore : ISharedStoreProvider
    {
        private const string TemporaryPrefix = ".~";
        private const string Uploads = ".uploads";
        private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);
        private static readonly SemaphoreSlim Writer = new SemaphoreSlim(1, 1);

        public LocalSharedStore(string root)
        {
            Root = root;
        }

        public string Root { get; }

        private string PathOf(string key) =>
            Path.Combine(Root, key.Replace('/', Path.DirectorySeparatorChar));

        private static string Hex(byte[] hash, int count) =>
            BitConverter.ToString(hash, 0, count).Replace("-", "").ToLowerInvariant();

        /// <summary>The version of content: 32 hex digits, the first half of its SHA-256.</summary>
        internal static string VersionOf(byte[] data)
        {
            using (var sha = SHA256.Create())
                return Hex(sha.ComputeHash(data), 16);
        }

        private static string VersionOfFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var input = OpenShared(path))
                return Hex(sha.ComputeHash(input), 16);
        }

        // Readers must not stop a writer's rename on Windows.
        private static FileStream OpenShared(string path) =>
            new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );

        private static bool Missing(Exception e) =>
            e is FileNotFoundException || e is DirectoryNotFoundException;

        public Task<StoreResult> GetAsync(
            string key,
            string unlessVersion,
            CancellationToken cancel
        ) =>
            Task.Run(
                () =>
                {
                    try
                    {
                        byte[] data;
                        DateTime modified;
                        using (var input = OpenShared(PathOf(key)))
                        {
                            if (input.Length > SharedStore.MaxRecordBytes)
                                return new StoreResult(StoreCode.TooLarge, size: input.Length);
                            data = new byte[input.Length];
                            int read = 0;
                            while (read < data.Length)
                            {
                                int n = input.Read(data, read, data.Length - read);
                                if (n == 0)
                                    break;
                                read += n;
                            }
                            if (read != data.Length)
                                Array.Resize(ref data, read);
                            modified = File.GetLastWriteTimeUtc(input.Name);
                        }
                        string version = VersionOf(data);
                        return version == unlessVersion
                            ? new StoreResult(StoreCode.NotModified, version)
                            : new StoreResult(StoreCode.Ok, version, data, data.Length, modified);
                    }
                    catch (Exception e) when (Missing(e))
                    {
                        return new StoreResult(StoreCode.NotFound);
                    }
                },
                cancel
            );

        public Task<StoreResult> StatAsync(string key, CancellationToken cancel) =>
            Task.Run(
                () =>
                {
                    try
                    {
                        var info = new FileInfo(PathOf(key));
                        return info.Exists
                            ? new StoreResult(
                                StoreCode.Ok,
                                VersionOfFile(info.FullName),
                                size: info.Length,
                                modifiedUtc: info.LastWriteTimeUtc
                            )
                            : new StoreResult(StoreCode.NotFound);
                    }
                    catch (Exception e) when (Missing(e))
                    {
                        return new StoreResult(StoreCode.NotFound);
                    }
                },
                cancel
            );

        public Task<StoreListing> ListAsync(
            string prefix,
            bool shallow,
            CancellationToken cancel
        ) =>
            Task.Run(
                () =>
                {
                    // The prefix may end inside a name: list its folder and filter.
                    int slash = prefix.LastIndexOf('/');
                    string folderKey = slash < 0 ? "" : prefix.Substring(0, slash + 1);
                    var folder = new DirectoryInfo(PathOf(folderKey));
                    var entries = new List<StoreEntry>();
                    if (!folder.Exists)
                        return new StoreListing(StoreCode.Ok, entries);
                    var pending = new Stack<KeyValuePair<DirectoryInfo, string>>();
                    pending.Push(new KeyValuePair<DirectoryInfo, string>(folder, folderKey));
                    while (pending.Count > 0)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var next = pending.Pop();
                        foreach (FileSystemInfo item in next.Key.EnumerateFileSystemInfos())
                        {
                            string key = next.Value + item.Name;
                            if (
                                !key.StartsWith(prefix, StringComparison.Ordinal)
                                || item.Name.StartsWith(TemporaryPrefix, StringComparison.Ordinal)
                                || next.Value.Length == 0
                                    && item.Name.StartsWith(".", StringComparison.Ordinal)
                            )
                                continue;
                            if (item is DirectoryInfo directory)
                            {
                                if (!shallow)
                                    pending.Push(
                                        new KeyValuePair<DirectoryInfo, string>(
                                            directory,
                                            key + "/"
                                        )
                                    );
                                else if (directory.EnumerateFileSystemInfos().Any())
                                    entries.Add(new StoreEntry(key, true, 0, default));
                            }
                            else if (item is FileInfo file)
                                entries.Add(
                                    new StoreEntry(key, false, file.Length, file.LastWriteTimeUtc)
                                );
                        }
                    }
                    entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                    return new StoreListing(StoreCode.Ok, entries);
                },
                cancel
            );

        public async Task<StoreResult> DownloadAsync(
            string key,
            Stream destination,
            CancellationToken cancel
        )
        {
            try
            {
                using (var input = OpenShared(PathOf(key)))
                {
                    await input.CopyToAsync(destination, 256 << 10, cancel).ConfigureAwait(false);
                    return new StoreResult(
                        StoreCode.Ok,
                        size: input.Length,
                        modifiedUtc: File.GetLastWriteTimeUtc(input.Name)
                    );
                }
            }
            catch (Exception e) when (Missing(e))
            {
                return new StoreResult(StoreCode.NotFound);
            }
        }

        private string UploadPath(Guid id) => Path.Combine(Root, Uploads, id.ToString("N"));

        public async Task<StoreUpload> StageAsync(
            string key,
            Stream source,
            CancellationToken cancel
        )
        {
            Guid id = Guid.NewGuid();
            Directory.CreateDirectory(Path.Combine(Root, Uploads));
            long size = 0;
            byte[] buffer = new byte[256 << 10];
            using (var sha = SHA256.Create())
            {
                using (
                    var output = new FileStream(
                        UploadPath(id),
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None
                    )
                )
                {
                    int n;
                    while (
                        (
                            n = await source
                                .ReadAsync(buffer, 0, buffer.Length, cancel)
                                .ConfigureAwait(false)
                        ) > 0
                    )
                    {
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        await output.WriteAsync(buffer, 0, n, cancel).ConfigureAwait(false);
                        size += n;
                    }
                    output.Flush(true);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return new StoreUpload(StoreCode.Ok, key, id, size, sha.Hash);
            }
        }

        public Task<StoreResult> BatchAsync(IReadOnlyList<StoreOp> ops, CancellationToken cancel) =>
            Task.Run(
                async () =>
                {
                    if (!await Writer.WaitAsync(LockWait, cancel).ConfigureAwait(false))
                        return new StoreResult(StoreCode.Timeout, detail: "store lock");
                    try
                    {
                        using (FileStream processLock = TakeProcessLock(cancel))
                        {
                            if (processLock == null)
                                return new StoreResult(
                                    StoreCode.Timeout,
                                    detail: "store lock file"
                                );
                            try
                            {
                                return Apply(ops);
                            }
                            finally
                            {
                                processLock.Unlock(0, 1);
                            }
                        }
                    }
                    finally
                    {
                        Writer.Release();
                    }
                },
                cancel
            );

        /// <summary>
        /// One writer at a time across the processes that share the root (a cluster on one host): a lock on
        /// the first byte of the lock file, the kind the plugins' own file stores took before. Another
        /// program can hold it the same way (fcntl on Linux, LockFile on Windows) to keep writers out.
        /// </summary>
        private FileStream TakeProcessLock(CancellationToken cancel)
        {
            Directory.CreateDirectory(Root);
            var file = new FileStream(
                Path.Combine(Root, ".storage-local.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite
            );
            DateTime deadline = DateTime.UtcNow + LockWait;
            while (true)
            {
                try
                {
                    file.Lock(0, 1);
                    return file;
                }
                catch (IOException)
                    when (DateTime.UtcNow < deadline && !cancel.IsCancellationRequested)
                {
                    Thread.Sleep(10);
                }
                catch (IOException)
                {
                    file.Dispose();
                    return null;
                }
            }
        }

        private StoreResult Apply(IReadOnlyList<StoreOp> ops)
        {
            // Check every condition before changing anything.
            var skip = new bool[ops.Count];
            var versions = new string[ops.Count];
            for (int i = 0; i < ops.Count; i++)
            {
                StoreOp op = ops[i];
                string path = PathOf(op.Key);
                bool exists = File.Exists(path);
                string wanted =
                    op.Kind == StoreOpKind.Put ? VersionOf(op.Data)
                    : op.Kind == StoreOpKind.Commit ? Hex(op.Upload.Sha256, 16)
                    : null;
                // The current version is needed for a version condition, and to recognize a blob
                // that a retried commit already put in place.
                bool retriedCommit =
                    op.Kind == StoreOpKind.Commit
                    && exists
                    && !File.Exists(UploadPath(op.Upload.Id));
                string current =
                    exists && (op.Condition.Kind == StoreConditionKind.Version || retriedCommit)
                        ? VersionOfFile(path)
                        : null;
                if (retriedCommit && current == wanted)
                {
                    skip[i] = true;
                    versions[i] = wanted;
                    continue;
                }
                bool holds =
                    op.Condition.Kind == StoreConditionKind.Any
                    || op.Condition.Kind == StoreConditionKind.Absent && !exists
                    || op.Condition.Kind == StoreConditionKind.Version
                        && current == op.Condition.Version;
                if (op.Kind == StoreOpKind.Delete && !exists)
                    skip[i] = true;
                else if (!holds)
                    return new StoreResult(
                        StoreCode.Conflict,
                        exists ? current ?? VersionOfFile(path) : null,
                        failedOp: i
                    );
                else if (op.Kind == StoreOpKind.Commit && !File.Exists(UploadPath(op.Upload.Id)))
                    return new StoreResult(
                        StoreCode.Invalid,
                        failedOp: i,
                        detail: "unknown upload"
                    );
                versions[i] = wanted;
            }
            for (int i = 0; i < ops.Count; i++)
            {
                if (skip[i])
                    continue;
                StoreOp op = ops[i];
                string path = PathOf(op.Key);
                string folder = Path.GetDirectoryName(path);
                switch (op.Kind)
                {
                    case StoreOpKind.Put:
                        Directory.CreateDirectory(folder);
                        string temporary = Path.Combine(
                            folder,
                            TemporaryPrefix + Guid.NewGuid().ToString("N")
                        );
                        using (
                            var output = new FileStream(
                                temporary,
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None
                            )
                        )
                        {
                            output.Write(op.Data, 0, op.Data.Length);
                            output.Flush(true);
                        }
                        DurableFile.MoveInto(temporary, path, false);
                        break;
                    case StoreOpKind.Commit:
                        Directory.CreateDirectory(folder);
                        DurableFile.MoveInto(UploadPath(op.Upload.Id), path, false);
                        break;
                    case StoreOpKind.Delete:
                        File.Delete(path);
                        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                            DurableFile.SyncDirectory(folder);
                        break;
                }
            }
            return new StoreResult(StoreCode.Ok, versions[ops.Count - 1]);
        }
    }
}
