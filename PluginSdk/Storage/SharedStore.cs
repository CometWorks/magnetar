#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PluginSdk.Storage
{
    /// <summary>How a <see cref="SharedStore"/> call ended. Calls never throw.</summary>
    public enum StoreCode
    {
        Ok,
        NotFound,

        /// <summary>The condition of a write did not hold; <see cref="StoreResult.Version"/> is the current
        /// version, null when the entry is absent.</summary>
        Conflict,

        /// <summary>The entry still has the version the caller named.</summary>
        NotModified,

        /// <summary>The storage cannot be reached now (a region link is down, the service restarts). Nothing
        /// is known about a write that was in flight: read the entry again before deciding.</summary>
        Unavailable,
        Timeout,

        /// <summary>A record over <see cref="SharedStore.MaxRecordBytes"/> or a blob over the service's limit.</summary>
        TooLarge,
        NoSpace,
        Invalid,
    }

    public enum StoreConditionKind
    {
        Any,
        Absent,
        Version,
    }

    /// <summary>What must hold for a write to apply. It replaces a lock file: read the entry, change it and
    /// write it back with <see cref="IfVersion"/> of the version read; on <see cref="StoreCode.Conflict"/>
    /// read again.</summary>
    public readonly struct StoreCondition
    {
        private StoreCondition(StoreConditionKind kind, string version)
        {
            Kind = kind;
            Version = version;
        }

        public StoreConditionKind Kind { get; }
        public string Version { get; }

        /// <summary>Write whatever is there.</summary>
        public static StoreCondition Any => new StoreCondition(StoreConditionKind.Any, null);

        /// <summary>Write only if no entry has this key.</summary>
        public static StoreCondition Absent => new StoreCondition(StoreConditionKind.Absent, null);

        /// <summary>Write only if the entry still has this version. A null version means
        /// <see cref="Absent"/>, so the version of a read that found nothing can be passed as it is.</summary>
        public static StoreCondition IfVersion(string version) =>
            version == null ? Absent : new StoreCondition(StoreConditionKind.Version, version);
    }

    public sealed class StoreResult
    {
        public StoreResult(
            StoreCode code,
            string version = null,
            byte[] data = null,
            long size = 0,
            DateTime modifiedUtc = default,
            int failedOp = -1,
            string detail = null
        )
        {
            Code = code;
            Version = version;
            Data = data;
            Size = size;
            ModifiedUtc = modifiedUtc;
            FailedOp = failedOp;
            Detail = detail;
        }

        public StoreCode Code { get; }
        public bool Ok => Code == StoreCode.Ok;

        /// <summary>The entry's version after a read or a write: a hash of its content. On
        /// <see cref="StoreCode.Conflict"/> the current version, null when the entry is absent.</summary>
        public string Version { get; }

        /// <summary>The record's content, for <see cref="SharedStore.GetAsync"/>.</summary>
        public byte[] Data { get; }
        public long Size { get; }
        public DateTime ModifiedUtc { get; }

        /// <summary>For a failed batch: the index of the op that failed, else -1.</summary>
        public int FailedOp { get; }

        /// <summary>A short reason for logs, when there is one.</summary>
        public string Detail { get; }
    }

    public sealed class StoreEntry
    {
        public StoreEntry(string key, bool isFolder, long size, DateTime modifiedUtc)
        {
            Key = key;
            IsFolder = isFolder;
            Size = size;
            ModifiedUtc = modifiedUtc;
        }

        public string Key { get; }

        /// <summary>True for a path segment that has entries below it (shallow listings only).</summary>
        public bool IsFolder { get; }
        public long Size { get; }
        public DateTime ModifiedUtc { get; }
    }

    public sealed class StoreListing
    {
        public StoreListing(StoreCode code, IReadOnlyList<StoreEntry> entries = null)
        {
            Code = code;
            Entries = entries ?? Array.Empty<StoreEntry>();
        }

        public StoreCode Code { get; }
        public bool Ok => Code == StoreCode.Ok;

        /// <summary>In key order (ordinal).</summary>
        public IReadOnlyList<StoreEntry> Entries { get; }
    }

    /// <summary>A blob whose bytes the storage already holds but which has no key yet. It becomes an entry
    /// through <see cref="StoreOp.Commit"/> in a batch, together with the record that points to it.</summary>
    public sealed class StoreUpload
    {
        public StoreUpload(StoreCode code, string key, Guid id, long size, byte[] sha256)
        {
            Code = code;
            Key = key;
            Id = id;
            Size = size;
            Sha256 = sha256;
        }

        public StoreCode Code { get; }
        public bool Ok => Code == StoreCode.Ok;
        public string Key { get; }
        public Guid Id { get; }
        public long Size { get; }
        public byte[] Sha256 { get; }
    }

    public enum StoreOpKind
    {
        Put,
        Delete,
        Commit,
    }

    /// <summary>One step of <see cref="SharedStore.BatchAsync"/>.</summary>
    public sealed class StoreOp
    {
        private StoreOp(
            StoreOpKind kind,
            string key,
            StoreCondition condition,
            byte[] data,
            StoreUpload upload
        )
        {
            Kind = kind;
            Key = key;
            Condition = condition;
            Data = data;
            Upload = upload;
        }

        public StoreOpKind Kind { get; }
        public string Key { get; }
        public StoreCondition Condition { get; }
        public byte[] Data { get; }
        public StoreUpload Upload { get; }

        /// <summary>Writes a record (at most <see cref="SharedStore.MaxRecordBytes"/>).</summary>
        public static StoreOp Put(string key, byte[] data, StoreCondition condition) =>
            new StoreOp(
                StoreOpKind.Put,
                key,
                condition,
                data ?? throw new ArgumentNullException(nameof(data)),
                null
            );

        /// <summary>Deletes an entry. Deleting one that is not there succeeds.</summary>
        public static StoreOp Delete(string key, StoreCondition condition) =>
            new StoreOp(StoreOpKind.Delete, key, condition, null, null);

        /// <summary>Makes a staged blob the entry under its key.</summary>
        public static StoreOp Commit(StoreUpload upload, StoreCondition condition) =>
            new StoreOp(
                StoreOpKind.Commit,
                (upload ?? throw new ArgumentNullException(nameof(upload))).Key,
                condition,
                null,
                upload
            );

        internal StoreOp WithKey(string key) => new StoreOp(Kind, key, Condition, Data, Upload);
    }

    /// <summary>
    /// The storage behind <see cref="SharedStore"/>. The SDK has a file backend for plain servers; a cluster
    /// registers its own (<see cref="PluginStorage.RegisterStoreProvider"/>), which talks to the cluster's
    /// storage service. Keys are full keys, <c>plugins/&lt;folder&gt;/...</c>. Implementations may throw:
    /// <see cref="SharedStore"/> turns an exception into <see cref="StoreCode.Unavailable"/>.
    /// </summary>
    public interface ISharedStoreProvider
    {
        Task<StoreResult> GetAsync(string key, string unlessVersion, CancellationToken cancel);
        Task<StoreResult> StatAsync(string key, CancellationToken cancel);
        Task<StoreListing> ListAsync(string prefix, bool shallow, CancellationToken cancel);
        Task<StoreResult> DownloadAsync(string key, Stream destination, CancellationToken cancel);
        Task<StoreUpload> StageAsync(string key, Stream source, CancellationToken cancel);
        Task<StoreResult> BatchAsync(IReadOnlyList<StoreOp> ops, CancellationToken cancel);
    }

    /// <summary>
    /// A plugin's shared data, the same on every node of a cluster and on a plain server: small records
    /// with compare-and-set, large blobs written once, and listings by key prefix.
    ///
    /// Every call is asynchronous, has a deadline and returns a result code; none throws and none blocks
    /// the calling thread on disk or network. Continuations do not come back to the game thread: hand
    /// results over yourself. A cluster node far from the main host pays one network round trip per call,
    /// so read a record once, keep its version, and write with <see cref="StoreCondition.IfVersion"/>.
    ///
    /// Keys are relative paths with <c>/</c> separators, for example <c>Players/76561198000000000.xml</c>.
    /// </summary>
    public sealed class SharedStore
    {
        /// <summary>Largest record; larger data is a blob (<see cref="UploadAsync"/>).</summary>
        public const int MaxRecordBytes = 1 << 20;

        /// <summary>Longest key, in UTF-8 bytes, including the plugin's own prefix.</summary>
        public const int MaxKeyBytes = 512;

        private readonly string prefix;

        internal SharedStore(string prefix)
        {
            this.prefix = prefix;
        }

        /// <summary>
        /// True for a usable key: <c>/</c>-separated segments, none empty, <c>.</c> or <c>..</c>, none
        /// starting with <c>.~</c> (the storage's temporary files), no backslash or control character.
        /// </summary>
        public static bool ValidKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key[0] == '.' || key[key.Length - 1] == '/')
                return false;
            foreach (char c in key)
                if (char.IsControl(c) || c == '\\')
                    return false;
            foreach (string segment in key.Split('/'))
                if (
                    segment.Length == 0
                    || segment == "."
                    || segment == ".."
                    || segment.StartsWith(".~", StringComparison.Ordinal)
                )
                    return false;
            return true;
        }

        private bool Full(string key, out string full)
        {
            full = prefix + key;
            return ValidKey(key) && System.Text.Encoding.UTF8.GetByteCount(full) <= MaxKeyBytes;
        }

        private static readonly StoreResult InvalidKey = new StoreResult(
            StoreCode.Invalid,
            detail: "key"
        );

        /// <summary>Reads a record. With <paramref name="unlessVersion"/> the answer is
        /// <see cref="StoreCode.NotModified"/>, without data, while the record still has that version: the
        /// cheap way to poll.</summary>
        public Task<StoreResult> GetAsync(
            string key,
            string unlessVersion = null,
            CancellationToken cancel = default
        ) =>
            Full(key, out string full)
                ? Call(provider => provider.GetAsync(full, unlessVersion, cancel))
                : Task.FromResult(InvalidKey);

        /// <summary>Version, size and time of an entry without its content.</summary>
        public Task<StoreResult> StatAsync(string key, CancellationToken cancel = default) =>
            Full(key, out string full)
                ? Call(provider => provider.StatAsync(full, cancel))
                : Task.FromResult(InvalidKey);

        public Task<StoreResult> PutAsync(
            string key,
            byte[] data,
            StoreCondition condition,
            CancellationToken cancel = default
        ) => BatchAsync(new[] { StoreOp.Put(key, data, condition) }, cancel);

        public Task<StoreResult> DeleteAsync(
            string key,
            StoreCondition condition,
            CancellationToken cancel = default
        ) => BatchAsync(new[] { StoreOp.Delete(key, condition) }, cancel);

        /// <summary>
        /// The entries whose key starts with <paramref name="prefix"/> (empty for all), from the storage's
        /// index. <paramref name="shallow"/> returns only the next path segment, folders included, like a
        /// directory listing.
        /// </summary>
        public async Task<StoreListing> ListAsync(
            string prefix = "",
            bool shallow = false,
            CancellationToken cancel = default
        )
        {
            prefix = prefix ?? "";
            if (prefix.Length > 0 && !ValidKey(prefix.TrimEnd('/')))
                return new StoreListing(StoreCode.Invalid);
            string full = this.prefix + prefix;
            StoreListing listing = await Call(
                    provider => provider.ListAsync(full, shallow, cancel),
                    code => new StoreListing(code)
                )
                .ConfigureAwait(false);
            if (!listing.Ok)
                return listing;
            var entries = new List<StoreEntry>(listing.Entries.Count);
            foreach (StoreEntry entry in listing.Entries)
                entries.Add(
                    new StoreEntry(
                        entry.Key.Substring(this.prefix.Length),
                        entry.IsFolder,
                        entry.Size,
                        entry.ModifiedUtc
                    )
                );
            return new StoreListing(StoreCode.Ok, entries);
        }

        /// <summary>Streams a blob (or a record) into <paramref name="destination"/>.</summary>
        public Task<StoreResult> DownloadAsync(
            string key,
            Stream destination,
            CancellationToken cancel = default
        ) =>
            Full(key, out string full)
                ? Call(provider => provider.DownloadAsync(full, destination, cancel))
                : Task.FromResult(InvalidKey);

        /// <summary>
        /// Sends a blob's bytes to the storage without giving it a key yet. Commit it in a
        /// <see cref="BatchAsync"/> with the record that refers to it, so the two appear together. A staged
        /// blob that is never committed is dropped after an hour.
        /// </summary>
        public Task<StoreUpload> StageAsync(
            string key,
            Stream source,
            CancellationToken cancel = default
        ) =>
            Full(key, out string full)
                ? Call(
                    provider => provider.StageAsync(full, source, cancel),
                    code => new StoreUpload(code, full, Guid.Empty, 0, null)
                )
                : Task.FromResult(new StoreUpload(StoreCode.Invalid, key, Guid.Empty, 0, null));

        /// <summary>Stages and commits a blob in one call.</summary>
        public async Task<StoreResult> UploadAsync(
            string key,
            Stream source,
            StoreCondition condition,
            CancellationToken cancel = default
        )
        {
            StoreUpload upload = await StageAsync(key, source, cancel).ConfigureAwait(false);
            if (!upload.Ok)
                return new StoreResult(upload.Code);
            return await Call(provider =>
                    provider.BatchAsync(new[] { StoreOp.Commit(upload, condition) }, cancel)
                )
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Runs the ops as one step: every condition is checked first, and if one fails nothing is applied
        /// (<see cref="StoreResult.FailedOp"/> names it). Then the ops apply in order. A crash of the
        /// storage in between can leave the first ops applied, so order them to make that harmless: the
        /// blob before the record that lists it, the record before the blob it stops listing.
        /// </summary>
        public Task<StoreResult> BatchAsync(
            IReadOnlyList<StoreOp> ops,
            CancellationToken cancel = default
        )
        {
            if (ops == null || ops.Count == 0)
                return Task.FromResult(new StoreResult(StoreCode.Invalid, detail: "no ops"));
            var full = new StoreOp[ops.Count];
            for (int i = 0; i < ops.Count; i++)
            {
                StoreOp op = ops[i];
                if (op == null)
                    return Task.FromResult(new StoreResult(StoreCode.Invalid, failedOp: i));
                if (op.Kind == StoreOpKind.Commit)
                {
                    // A staged blob already carries its full key.
                    if (
                        !op.Upload.Ok
                        || !op.Key.StartsWith(prefix, StringComparison.Ordinal)
                        || !ValidKey(op.Key)
                    )
                        return Task.FromResult(new StoreResult(StoreCode.Invalid, failedOp: i));
                    full[i] = op;
                    continue;
                }
                if (!Full(op.Key, out string key))
                    return Task.FromResult(
                        new StoreResult(StoreCode.Invalid, failedOp: i, detail: "key")
                    );
                if (op.Kind == StoreOpKind.Put && op.Data.Length > MaxRecordBytes)
                    return Task.FromResult(new StoreResult(StoreCode.TooLarge, failedOp: i));
                full[i] = op.WithKey(key);
            }
            return Call(provider => provider.BatchAsync(full, cancel));
        }

        private static Task<StoreResult> Call(Func<ISharedStoreProvider, Task<StoreResult>> call) =>
            Call(call, code => new StoreResult(code));

        private static async Task<T> Call<T>(
            Func<ISharedStoreProvider, Task<T>> call,
            Func<StoreCode, T> failed
        )
            where T : class
        {
            try
            {
                ISharedStoreProvider provider = PluginStorage.StoreProvider();
                if (provider == null)
                    return failed(StoreCode.Unavailable);
                return await call(provider).ConfigureAwait(false) ?? failed(StoreCode.Unavailable);
            }
            catch (OperationCanceledException)
            {
                return failed(StoreCode.Timeout);
            }
            catch (Exception)
            {
                return failed(StoreCode.Unavailable);
            }
        }
    }
}
