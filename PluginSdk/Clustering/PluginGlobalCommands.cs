#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PluginSdk.Clustering
{
    /// <summary>The outcome of a global command (T-0256).</summary>
    public sealed class PluginGlobalCommandResult
    {
        /// <summary>
        /// Success: the command ran once (now or earlier) and returned <see cref="Payload"/>. Invalid: it ran and
        /// threw (<see cref="Error"/>); a retry replays that outcome. Conflict: the operation id was used before
        /// with a different payload. Anything else (Unavailable, Timeout, Unsupported = no handler on the World
        /// Authority, Capacity, Fenced): the command did not reach a definitive outcome - retry with the same id.
        /// </summary>
        public PluginResultCode Code { get; set; }
        public byte[] Payload { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Provider capability: the ledger that makes a global command run once per operation id. In a cluster it
    /// is the World Authority's ledger; the handler side calls it, so it runs where the command runs.
    /// </summary>
    public interface IPluginGlobalCommandLedger
    {
        PluginGlobalCommandResult Execute(
            string plugin,
            string command,
            Guid operationId,
            byte[] payload,
            Func<byte[], byte[]> handler
        );
    }

    /// <summary>
    /// Optional ledger capability behind <see cref="PluginClusterClient.UntilGlobalCommandSavedAsync"/>: tell whether a
    /// command's recorded outcome is in a save that a replacement World Authority restores. Without it, the wait
    /// answers Unsupported.
    /// </summary>
    public interface IPluginDurableGlobalCommandLedger : IPluginGlobalCommandLedger
    {
        /// <summary>
        /// World Authority, game thread. Looks the entry up by (plugin, command, operation id), independently of any
        /// earlier <see cref="IPluginGlobalCommandLedger.Execute"/> call in this process. Completes with Success once a
        /// recoverable global save holds that entry, and with it the World Authority checkpoint its handler changed; at
        /// once if one already does. Completes with NotFound when the ledger holds no such entry now. Ask for that save
        /// rather than wait for the periodic one; concurrent waits can share one save. Until it completes, the wait
        /// holds one of the World Authority's in-flight request slots. Fault the task when this World Authority can no
        /// longer get the save (fenced, shutting down or unable to save): the caller sees Unavailable. Complete only
        /// with Success or NotFound, on any thread. <paramref name="cancellationToken"/> fires when the caller's
        /// timeout has passed: stop waiting, release what the wait holds, and cancel or fault the task.
        /// </summary>
        Task<PluginResultCode> UntilSavedAsync(
            string plugin,
            string command,
            Guid operationId,
            CancellationToken cancellationToken
        );
    }

    internal static class PluginGlobalCommands
    {
        public const string TopicPrefix = "global/";

        /// <summary>
        /// The reserved topic the SDK serves on the World Authority for the save wait of a command: as long as
        /// <see cref="Topic"/>, and outside its namespace, so it fits every command name and matches none.
        /// </summary>
        public static string SavedTopic(string command) => SavedTopicPrefix + command;

        public const string SavedTopicPrefix = "global:";

        /// <summary>A save-wait request carries the caller's timeout: milliseconds, 4 bytes little-endian.</summary>
        public static byte[] SavedRequest(TimeSpan timeout)
        {
            int ms = (int)
                Math.Min(
                    Math.Ceiling(Math.Max(timeout.TotalMilliseconds, 0)),
                    MaxWait.TotalMilliseconds
                );
            return new[] { (byte)ms, (byte)(ms >> 8), (byte)(ms >> 16), (byte)(ms >> 24) };
        }

        /// <summary>The caller's timeout from a save-wait request, or the longest one when it is missing.</summary>
        public static TimeSpan SavedTimeout(byte[] request)
        {
            int ms =
                request?.Length == 4
                    ? request[0] | request[1] << 8 | request[2] << 16 | request[3] << 24
                    : 0;
            return ms > 0 && ms < MaxWait.TotalMilliseconds
                ? TimeSpan.FromMilliseconds(ms)
                : MaxWait;
        }

        /// <summary>
        /// The World Authority side of a save wait: until the caller's timeout, then it stops waiting so the wait frees
        /// its request slot. Replies with one byte, the ledger's answer.
        /// </summary>
        public static Func<PluginMessage, Task<byte[]>> SavedHandler(
            IPluginDurableGlobalCommandLedger ledger,
            string plugin,
            string command
        ) =>
            async message =>
            {
                using (var deadline = new CancellationTokenSource(SavedTimeout(message.Payload)))
                    return new[]
                    {
                        (byte)
                            await ledger
                                .UntilSavedAsync(
                                    plugin,
                                    command,
                                    message.OperationId,
                                    deadline.Token
                                )
                                .ConfigureAwait(false),
                    };
            };

        /// <summary>The longest request timeout either provider accepts.</summary>
        private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

        /// <summary>A command's result is an acknowledgement: the ledger keeps thousands of them (in a cluster, inside the
        /// World Authority's checkpoint), so a larger result fails the command. Bulk data belongs in records.</summary>
        public const int MaxResultBytes = 4096;

        public static Func<byte[], byte[]> Bounded(Func<byte[], byte[]> handler) =>
            payload =>
            {
                byte[] result = handler(payload);
                if ((result?.Length ?? 0) > MaxResultBytes)
                    throw new InvalidOperationException(
                        "Global command result is "
                            + result.Length
                            + " bytes; the limit is "
                            + MaxResultBytes
                            + "."
                    );
                return result;
            };

        private const byte Ok = 0,
            Failed = 1,
            Conflicted = 2;

        public static string Topic(string command) => TopicPrefix + command;

        /// <summary>A handler reply: one status byte, then the result payload or the UTF-8 error.</summary>
        public static byte[] Encode(PluginGlobalCommandResult result)
        {
            byte status =
                result.Code == PluginResultCode.Success ? Ok
                : result.Code == PluginResultCode.Conflict ? Conflicted
                : Failed;
            byte[] body =
                status == Ok
                    ? result.Payload ?? Array.Empty<byte>()
                    : Encoding.UTF8.GetBytes(result.Error ?? string.Empty);
            var reply = new byte[body.Length + 1];
            reply[0] = status;
            Buffer.BlockCopy(body, 0, reply, 1, body.Length);
            return reply;
        }

        public static PluginGlobalCommandResult Decode(PluginResult reply)
        {
            if (reply.Code != PluginResultCode.Success)
                return new PluginGlobalCommandResult { Code = reply.Code };
            byte[] bytes = reply.Payload;
            if (bytes == null || bytes.Length == 0)
                return new PluginGlobalCommandResult { Code = PluginResultCode.Unavailable };
            byte[] body = bytes.Skip(1).ToArray();
            switch (bytes[0])
            {
                case Ok:
                    return new PluginGlobalCommandResult
                    {
                        Code = PluginResultCode.Success,
                        Payload = body,
                    };
                case Conflicted:
                    return new PluginGlobalCommandResult
                    {
                        Code = PluginResultCode.Conflict,
                        Error = Encoding.UTF8.GetString(body),
                    };
                default:
                    return new PluginGlobalCommandResult
                    {
                        Code = PluginResultCode.Invalid,
                        Error = Encoding.UTF8.GetString(body),
                    };
            }
        }

        /// <summary>A save-wait reply: one byte, Success or NotFound; anything else is unknown.</summary>
        public static PluginResult DecodeSaved(PluginResult reply)
        {
            if (reply.Code != PluginResultCode.Success)
                return reply;
            var code =
                reply.Payload?.Length == 1
                    ? (PluginResultCode)reply.Payload[0]
                    : PluginResultCode.Unavailable;
            return new PluginResult
            {
                Code =
                    code == PluginResultCode.Success || code == PluginResultCode.NotFound
                        ? code
                        : PluginResultCode.Unavailable,
            };
        }

        public static string Fingerprint(byte[] payload)
        {
            using (var sha = SHA256.Create())
                return BitConverter
                    .ToString(sha.ComputeHash(payload ?? Array.Empty<byte>()))
                    .Replace("-", "");
        }
    }

    /// <summary>
    /// The plain-server ledger: this process is the World Authority. In memory, the 4096 latest operations. The game
    /// raises no event once a world save is written, so the save wait answers at once for an entry it holds.
    /// </summary>
    internal sealed class PluginLocalGlobalLedger : IPluginDurableGlobalCommandLedger
    {
        public static readonly PluginLocalGlobalLedger Instance = new PluginLocalGlobalLedger();
        private const int MaxEntries = 4096;
        private readonly object sync = new object();
        private readonly Dictionary<
            string,
            (long Order, string Fingerprint, PluginGlobalCommandResult Result)
        > results = new Dictionary<string, (long, string, PluginGlobalCommandResult)>();
        private long order;

        public PluginGlobalCommandResult Execute(
            string plugin,
            string command,
            Guid operationId,
            byte[] payload,
            Func<byte[], byte[]> handler
        )
        {
            string key = Key(plugin, command, operationId);
            string fingerprint = PluginGlobalCommands.Fingerprint(payload);
            lock (sync)
                if (results.TryGetValue(key, out var stored))
                    return stored.Fingerprint == fingerprint
                        ? stored.Result
                        : new PluginGlobalCommandResult
                        {
                            Code = PluginResultCode.Conflict,
                            Error = "Operation ID was reused with a different payload",
                        };
            PluginGlobalCommandResult result;
            try
            {
                result = new PluginGlobalCommandResult
                {
                    Code = PluginResultCode.Success,
                    Payload = handler(payload),
                };
            }
            catch (Exception error)
            {
                result = new PluginGlobalCommandResult
                {
                    Code = PluginResultCode.Invalid,
                    Error = error.Message,
                };
            }
            lock (sync)
            {
                results[key] = (++order, fingerprint, result);
                while (results.Count > MaxEntries)
                    results.Remove(results.OrderBy(item => item.Value.Order).First().Key);
            }
            return result;
        }

        public Task<PluginResultCode> UntilSavedAsync(
            string plugin,
            string command,
            Guid operationId,
            CancellationToken cancellationToken
        )
        {
            lock (sync)
                return Task.FromResult(
                    results.ContainsKey(Key(plugin, command, operationId))
                        ? PluginResultCode.Success
                        : PluginResultCode.NotFound
                );
        }

        private static string Key(string plugin, string command, Guid operationId) =>
            plugin + "\n" + command + "\n" + operationId.ToString("N");
    }
}
