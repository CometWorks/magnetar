using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PluginSdk.Commands
{
    /// <summary>
    /// Parses a chat line, resolves it against a <see cref="CommandRegistry"/>
    /// and invokes the matching handler, including the global <c>!help</c>
    /// top-level listing and the built-in per-root overview and <c>help</c>.
    /// The whole pipeline is host-independent: it
    /// runs against a <see cref="CommandCaller"/> and an
    /// <see cref="ICommandResponder"/>, so it can be exercised in tests without
    /// a live game.
    /// </summary>
    public sealed class CommandDispatcher
    {
        private sealed class Alias
        {
            internal string[] Source;
            internal string[] Target;
        }

        private volatile Alias[] aliases = Array.Empty<Alias>();
        private readonly CommandRegistry registry;
        private readonly Action<string, Exception> onError;

        /// <summary>
        /// The character that introduces a command. Defaults to <c>!</c>. The
        /// full-width form of an ASCII prefix (for example <c>！</c>, U+FF01,
        /// which CJK input methods type by default) is accepted as well.
        /// </summary>
        public char Prefix { get; set; } = '!';

        /// <summary>
        /// Whether <paramref name="c"/> is <paramref name="prefix"/> or, for a
        /// printable ASCII prefix, its full-width form (U+FF01..U+FF5E).
        /// </summary>
        public static bool IsPrefix(char c, char prefix) =>
            c == prefix || (prefix > ' ' && prefix < '\u007F' && c == (char)(prefix + 0xFEE0));

        /// <summary>
        /// Creates a dispatcher. <paramref name="onError"/>, when supplied, is
        /// called with a message and the exception whenever a handler throws,
        /// so the host can log it; the caller always gets a generic error reply.
        /// </summary>
        public CommandDispatcher(CommandRegistry registry, Action<string, Exception> onError = null)
        {
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            this.onError = onError;
        }

        /// <summary>
        /// Replaces the alias snapshot atomically. Paths include ! and contain only letters,
        /// digits, underscores, hyphens and spaces/tabs. Longest whole-token source wins,
        /// before registered commands. Expansion happens once; caller and responder are unchanged.
        /// Invalid, duplicate, self-referencing or !help source aliases reject the entire update.
        /// Call on the game thread. An empty collection clears aliases.
        /// </summary>
        public void SetAliases(IEnumerable<KeyValuePair<string, string>> values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            var updated = new List<Alias>();
            var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in values)
            {
                string[] source = AliasPath(value.Key);
                string[] target = AliasPath(value.Value);
                if (updated.Count >= 64 || !sources.Add(string.Join(" ", source))
                    || source[0].Equals("help", StringComparison.OrdinalIgnoreCase)
                    || source.SequenceEqual(target, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException("Aliases must be unique, cannot alias themselves or replace !help, and are limited to 64.", nameof(values));
                updated.Add(new Alias { Source = source, Target = target });
            }
            aliases = updated.OrderByDescending(alias => alias.Source.Length).ToArray();
        }

        private static string[] AliasPath(string path)
        {
            if (path == null || path.Length > 512
                || !Regex.IsMatch(path, @"\A![a-zA-Z0-9_-]+(?:[ \t]+[a-zA-Z0-9_-]+)*\z"))
                throw new ArgumentException("Alias paths must start with ! and contain command words made of letters, digits, underscores or hyphens (maximum 512 characters).");
            return CommandLine.Tokenize(path.Substring(1)).ToArray();
        }

        /// <summary>
        /// Handles a chat <paramref name="message"/>. Returns <c>true</c> when
        /// it was recognised as a command for a registered root (and therefore
        /// should be consumed/suppressed from normal chat), or <c>false</c> when
        /// it is ordinary chat the host should leave alone.
        /// </summary>
        public bool Handle(string message, in CommandCaller caller, ICommandResponder responder)
        {
            if (string.IsNullOrEmpty(message) || !IsPrefix(message[0], Prefix))
                return false;

            List<string> tokens = CommandLine.Tokenize(message.Substring(1));
            if (tokens.Count == 0)
                return false;

            bool expanded = false;
            foreach (var alias in aliases)
            {
                if (tokens.Count < alias.Source.Length
                    || !tokens.Take(alias.Source.Length).SequenceEqual(alias.Source, StringComparer.OrdinalIgnoreCase))
                    continue;
                tokens = alias.Target.Concat(tokens.Skip(alias.Source.Length)).ToList();
                expanded = true;
                break;
            }

            // '!help' is the built-in command that lists every top-level command
            // available to the caller. It is not tied to a registered root, so it
            // is handled before root resolution. '!help <prefix>' drills into that
            // root and lists its sub-commands; an unknown prefix falls back to the
            // top-level listing.
            if (string.Equals(tokens[0], "help", StringComparison.OrdinalIgnoreCase))
            {
                if (tokens.Count > 1 && registry.TryGetRoot(tokens[1], out CommandRoot helpRoot))
                    SendOverview(helpRoot, caller, responder);
                else
                    SendGlobalHelp(caller, responder);
                return true;
            }

            string prefix = tokens[0];
            if (!registry.TryGetRoot(prefix, out CommandRoot root))
            {
                if (expanded)
                    Reply(responder, caller, CommandReply.Error(CommandMessages.Get(caller.Language, CommandMessage.AliasUnavailable)));
                return expanded;
            }

            var rest = tokens.GetRange(1, tokens.Count - 1);

            if (rest.Count == 0)
            {
                // A bare '!prefix' runs the root's default command when it has
                // one the caller may use; otherwise it prints the overview (for a
                // root with only a default, the permission reply).
                // Read once: the root can change between two reads of Default, and the
                // command that passes the permission check must be the one that runs.
                RegisteredCommand rootDefault = root.Default;
                if (rootDefault != null && rootDefault.IsVisibleTo(caller.PromoteLevel))
                    ExecuteCommand(root, rootDefault, rest, caller, responder);
                else
                    SendOverview(root, caller, responder);
                return true;
            }

            if (string.Equals(rest[0], "help", StringComparison.OrdinalIgnoreCase))
            {
                SendHelp(root, rest.GetRange(1, rest.Count - 1), caller, responder);
                return true;
            }

            if (!root.TryResolve(rest, out RegisteredCommand command, out int consumed))
            {
                Reply(
                    responder,
                    caller,
                    CommandReply
                        .Error(CommandMessages.Format(caller.Language, CommandMessage.UnknownCommand, $"!{root.Prefix} help"))
                        .WithAuthor(root.Title)
                );
                return true;
            }

            if (!command.IsVisibleTo(caller.PromoteLevel))
            {
                Reply(
                    responder,
                    caller,
                    CommandReply
                        .Error(CommandMessages.Get(caller.Language, CommandMessage.NoPermission))
                        .WithAuthor(root.Title)
                );
                return true;
            }

            var args = rest.GetRange(consumed, rest.Count - consumed);
            ExecuteCommand(root, command, args, caller, responder);
            return true;
        }

        private void ExecuteCommand(
            CommandRoot root,
            RegisteredCommand command,
            List<string> args,
            in CommandCaller caller,
            ICommandResponder responder
        )
        {
            if (
                !ArgumentBinder.TryBind(
                    command.Parameters,
                    args,
                    caller.Language,
                    out object[] values,
                    out string bindError
                )
            )
            {
                Reply(
                    responder,
                    caller,
                    CommandReply
                        .Error(command.Text.Usage(caller.Language, command.Syntax, bindError))
                        .WithAuthor(root.Title)
                );
                return;
            }

            var context = new CommandContext(
                caller,
                root.Prefix,
                args,
                string.Join(" ", args),
                responder
            );
            try
            {
                object result = command.Invoke(context, values);
                DispatchResult(result, context);
            }
            catch (Exception ex)
            {
                Exception actual =
                    (
                        ex is System.Reflection.TargetInvocationException tie
                        && tie.InnerException != null
                    )
                        ? tie.InnerException
                        : ex;
                onError?.Invoke($"Command '{command.Syntax}' failed", actual);
                Reply(
                    responder,
                    caller,
                    CommandReply
                        .Error(CommandMessages.Format(caller.Language, CommandMessage.CommandFailed, actual.Message))
                        .WithAuthor(root.Title)
                );
            }
        }

        private static void DispatchResult(object result, CommandContext context)
        {
            switch (result)
            {
                case null:
                    return;
                case string text:
                    if (!string.IsNullOrEmpty(text))
                        context.Respond(text);
                    return;
                case CommandReply reply:
                    if (reply.HasContent)
                        context.Respond(reply);
                    return;
                case IEnumerable enumerable:
                    foreach (object item in enumerable)
                    {
                        if (item is string line)
                        {
                            if (!string.IsNullOrEmpty(line))
                                context.Respond(line);
                        }
                        else if (item is CommandReply r)
                        {
                            if (r.HasContent)
                                context.Respond(r);
                        }
                    }
                    return;
                default:
                    context.Respond(result.ToString());
                    return;
            }
        }

        private void SendGlobalHelp(CommandCaller caller, ICommandResponder responder)
        {
            string author = CommandMessages.Get(caller.Language, CommandMessage.HelpAuthor);
            string title = CommandMessages.Get(caller.Language, CommandMessage.GlobalHelpTitle);
            string heading = CommandMessages.Get(caller.Language, CommandMessage.ServerCommands);

            var roots = registry
                .EnumerateRoots()
                .Where(r => r.IsAvailableTo(caller.PromoteLevel))
                .OrderBy(r => r.Prefix, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var lines = new List<string> { $"=== {heading} ===" };

            if (roots.Count == 0)
            {
                lines.Add(CommandMessages.Get(caller.Language, CommandMessage.NoCommands));
                if (TryShowMissionHelp(caller, title, heading, lines))
                    return;

                ReplyLines(responder, caller, author, lines);
                return;
            }

            foreach (CommandRoot root in roots)
            {
                // Read once so the check and the text use the same value.
                string description = root.GetDescription(caller.Language);
                string line = string.IsNullOrEmpty(description)
                    ? $"!{root.Prefix}"
                    : $"!{root.Prefix} - {description}";
                lines.Add(line);
            }

            lines.Add(CommandMessages.Get(caller.Language, CommandMessage.GlobalFooter));
            if (TryShowMissionHelp(caller, title, heading, lines))
                return;

            ReplyLines(responder, caller, author, lines);
        }

        private static void SendOverview(
            CommandRoot root,
            CommandCaller caller,
            ICommandResponder responder
        )
        {
            // One consistent read of the heading, default and commands, so the screen
            // never mixes two registry states.
            CommandRoot.Overview overview = root.GetOverview(caller.Language);
            var visible = overview.Commands
                .Where(c => c.IsVisibleTo(caller.PromoteLevel))
                .ToList();

            // A root with nothing but its default command, like !restart, has no
            // overview: show its usage, or tell a caller who may not use it.
            RegisteredCommand rootDefault = overview.Default;
            if (visible.Count == 0 && rootDefault != null)
            {
                if (rootDefault.IsVisibleTo(caller.PromoteLevel))
                    SendUsage(overview.Title, rootDefault, caller, responder);
                else
                    Reply(
                        responder,
                        caller,
                        CommandReply
                            .Error(CommandMessages.Get(caller.Language, CommandMessage.NoPermission))
                            .WithAuthor(overview.Title)
                    );
                return;
            }

            string objective = CommandMessages.Get(caller.Language, CommandMessage.CommandOverview);
            string header = string.IsNullOrEmpty(overview.Description)
                ? $"=== {overview.Title} ==="
                : $"=== {overview.Title} - {overview.Description} ===";
            var lines = new List<string> { header };

            if (visible.Count == 0)
            {
                lines.Add(CommandMessages.Get(caller.Language, CommandMessage.NoCommands));
                if (TryShowMissionHelp(caller, overview.Title, objective, lines))
                    return;

                ReplyLines(responder, caller, overview.Title, lines);
                return;
            }

            foreach (RegisteredCommand c in visible)
            {
                string description = c.Text.Description(caller.Language);
                string line = string.IsNullOrEmpty(description)
                    ? $"!{root.Prefix} {string.Join(" ", c.Path)}"
                    : $"!{root.Prefix} {string.Join(" ", c.Path)} - {description}";
                lines.Add(line);
            }

            lines.Add(CommandMessages.Format(caller.Language, CommandMessage.OverviewFooter, $"!{root.Prefix} help <command>"));
            if (TryShowMissionHelp(caller, overview.Title, objective, lines))
                return;

            ReplyLines(responder, caller, overview.Title, lines);
        }

        private static void SendHelp(
            CommandRoot root,
            List<string> path,
            CommandCaller caller,
            ICommandResponder responder
        )
        {
            if (path.Count == 0)
            {
                SendOverview(root, caller, responder);
                return;
            }

            // Read once and reused by both replies below.
            string title = root.Title;
            if (
                !root.TryResolve(path, out RegisteredCommand command, out _)
                || !command.IsVisibleTo(caller.PromoteLevel)
            )
            {
                Reply(
                    responder,
                    caller,
                    CommandReply
                        .Error(CommandMessages.Format(caller.Language, CommandMessage.NoSuchCommand,
                            $"!{root.Prefix} {string.Join(" ", path)}"))
                        .WithAuthor(title)
                );
                return;
            }

            SendUsage(title, command, caller, responder);
        }

        private static void SendUsage(
            string title,
            RegisteredCommand command,
            CommandCaller caller,
            ICommandResponder responder
        )
        {
            var lines = new List<string> { command.Text.Usage(caller.Language, command.Syntax) };
            string help = command.Text.Help(caller.Language);
            if (!string.IsNullOrEmpty(help))
                lines.Add(help);

            if (TryShowMissionHelp(caller, title, CommandMessages.Get(caller.Language, CommandMessage.CommandHelp), lines))
                return;

            ReplyLines(responder, caller, title, lines);
        }

        private static bool TryShowMissionHelp(
            CommandCaller caller,
            string screenTitle,
            string currentObjective,
            List<string> lines
        )
        {
            if (caller.IsConsole || !PluginSdk.MissionScreens.IsHostSenderAvailable)
                return false;

            var body = new StringBuilder();
            foreach (string line in lines)
                body.AppendLine(line);

            return PluginSdk.MissionScreens.ShowToPlayer(
                caller.IdentityId,
                screenTitle,
                null,
                currentObjective,
                body.ToString()
            );
        }

        private static void ReplyLines(
            ICommandResponder responder,
            CommandCaller caller,
            string author,
            List<string> lines
        )
        {
            foreach (string line in lines)
                Reply(responder, caller, CommandReply.Info(line).WithAuthor(author));
        }

        private static void Reply(
            ICommandResponder responder,
            CommandCaller caller,
            in CommandReply reply
        ) => responder.Send(reply, caller);
    }
}
