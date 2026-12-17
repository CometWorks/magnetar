using System;
using System.Collections.Generic;
using System.Linq;
using PluginSdk.Commands;
using VRage.Game.ModAPI;
using Xunit;

namespace PluginSdk.Tests
{
    /// <summary>
    /// Tests for the chat-command pipeline: registration of
    /// <see cref="CommandModule"/> types under a <c>!prefix</c> root, parsing
    /// and typed binding of arguments, permission gating and visibility,
    /// the built-in overview/help, reply conventions, and error handling — all
    /// exercised against a capturing <see cref="ICommandResponder"/> with no
    /// live game session.
    /// </summary>
    public class CommandTests
    {
        private sealed class CapturingResponder : ICommandResponder
        {
            public readonly List<CommandReply> Replies = new List<CommandReply>();
            public readonly List<CommandCaller> Callers = new List<CommandCaller>();

            public void Send(in CommandReply reply, in CommandCaller caller)
            {
                Replies.Add(reply);
                Callers.Add(caller);
            }

            public IEnumerable<string> Texts => Replies.Select(r => r.Text);
            public string LastText => Replies.Count == 0 ? null : Replies[Replies.Count - 1].Text;
        }

        [CommandRoot("test", "Test Plugin", "a demo plugin")]
        public sealed class SampleCommands : CommandModule
        {
            [Command("ping", "replies pong")]
            [Permission(MyPromoteLevel.None)]
            public string Ping() => "pong";

            [Command("add", "adds two integers")]
            [Permission(MyPromoteLevel.None)]
            public string Add(int a, int b = 1) => (a + b).ToString();

            [Command("echo", "echoes the words")]
            [Permission(MyPromoteLevel.None)]
            public CommandReply Echo(params string[] words) =>
                CommandReply.Ok(string.Join(" ", words));

            [Command("yell", "announces to all")]
            [Permission(MyPromoteLevel.None)]
            public CommandReply Yell(string message) => CommandReply.Announce(message);

            [Command("grid list", "lists grids")]
            [Permission(MyPromoteLevel.None)]
            public string GridList() => "grids";

            [Command("boom", "always throws")]
            [Permission(MyPromoteLevel.None)]
            public string Boom() => throw new InvalidOperationException("kaboom");

            // No [Permission] => defaults to Admin.
            [Command("secret", "admin only")]
            public string Secret() => "classified";

            [Command("silent", "returns nothing")]
            [Permission(MyPromoteLevel.None)]
            public void Silent() { }
        }

        private static CommandDispatcher BuildDispatcher(
            out CapturingResponder responder,
            Action<string, Exception> onError = null
        )
        {
            var registry = new CommandRegistry();
            registry.RegisterModule(typeof(SampleCommands), "owner1");
            responder = new CapturingResponder();
            return new CommandDispatcher(registry, onError);
        }

        private static CommandCaller Caller(MyPromoteLevel level) =>
            new CommandCaller(123UL, 42L, "Tester", level);

        [Fact]
        public void Handle_SimpleCommand_RepliesToCaller()
        {
            var d = BuildDispatcher(out var r);
            bool handled = d.Handle("!test ping", Caller(MyPromoteLevel.None), r);

            Assert.True(handled);
            Assert.Equal("pong", Assert.Single(r.Replies).Text);
        }

        [Fact]
        public void Handle_NonCommandText_IsNotHandled()
        {
            var d = BuildDispatcher(out var r);
            Assert.False(d.Handle("hello world", Caller(MyPromoteLevel.None), r));
            Assert.Empty(r.Replies);
        }

        [Fact]
        public void Handle_FullWidthPrefix_DispatchesLikeAscii()
        {
            var d = BuildDispatcher(out var r);
            Assert.True(d.Handle("\uFF01test ping", Caller(MyPromoteLevel.None), r));
            Assert.Equal("pong", Assert.Single(r.Replies).Text);

            var ascii = BuildDispatcher(out var asciiReplies);
            ascii.Handle("!help", Caller(MyPromoteLevel.None), asciiReplies);
            r.Replies.Clear();
            Assert.True(d.Handle("\uFF01help", Caller(MyPromoteLevel.None), r));
            Assert.Equal(asciiReplies.Texts, r.Texts);
        }

        [Theory]
        [InlineData("hello \uFF01test ping")]
        [InlineData("\uFF01")]
        [InlineData("\uFF01other ping")]
        [InlineData("\uFF0Ftest ping")]
        public void Handle_FullWidthNotLeadingPrefix_IsNotHandled(string message)
        {
            var d = BuildDispatcher(out var r);
            Assert.False(d.Handle(message, Caller(MyPromoteLevel.None), r));
            Assert.Empty(r.Replies);
        }

        [Fact]
        public void IsPrefix_AcceptsFullWidthFormOfAsciiPrefixOnly()
        {
            Assert.True(CommandDispatcher.IsPrefix('!', '!'));
            Assert.True(CommandDispatcher.IsPrefix('\uFF01', '!'));
            Assert.True(CommandDispatcher.IsPrefix('\uFF0F', '/'));
            Assert.False(CommandDispatcher.IsPrefix('\uFF0F', '!'));
            Assert.False(CommandDispatcher.IsPrefix('h', '!'));
            Assert.False(CommandDispatcher.IsPrefix('\uFF01', '\u00A1'));
        }

        [Fact]
        public void Handle_UnknownPrefix_IsNotHandled()
        {
            var d = BuildDispatcher(out var r);
            Assert.False(d.Handle("!other ping", Caller(MyPromoteLevel.None), r));
            Assert.Empty(r.Replies);
        }

        [Fact]
        public void Handle_BindsTypedArgsAndDefaults()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test add 5", Caller(MyPromoteLevel.None), r);
            Assert.Equal("6", r.LastText);

            r.Replies.Clear();
            d.Handle("!test add 5 7", Caller(MyPromoteLevel.None), r);
            Assert.Equal("12", r.LastText);
        }

        [Fact]
        public void Handle_MissingRequiredArg_RepliesUsage()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test add", Caller(MyPromoteLevel.None), r);

            Assert.Contains("missing", r.LastText);
            Assert.Contains("!test add <a>", r.LastText);
        }

        [Fact]
        public void Handle_BadArgType_RepliesError()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test add notanumber", Caller(MyPromoteLevel.None), r);

            Assert.Contains("not a valid integer", r.LastText);
        }

        [Fact]
        public void Handle_ParamsArray_CapturesRemaining()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test echo a b c", Caller(MyPromoteLevel.None), r);
            Assert.Equal("a b c", r.LastText);
        }

        [Fact]
        public void Handle_SurplusWord_RepliesUsageAndDoesNotRun()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test yell Big Ship", Caller(MyPromoteLevel.None), r);

            var reply = Assert.Single(r.Replies);
            Assert.False(reply.Broadcast);
            Assert.Contains(
                "unexpected argument 'Ship' (put text with spaces in quotes)",
                reply.Text
            );
            Assert.Contains("!test yell <message>", reply.Text);
        }

        [Fact]
        public void Handle_SurplusWord_NoTextParameter_HasNoQuoteHint()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test add 1 2 3", Caller(MyPromoteLevel.None), r);
            Assert.Contains("unexpected argument '3'. Usage: !test add <a> [b]", r.LastText);

            r.Replies.Clear();
            d.Handle("!test ping now", Caller(MyPromoteLevel.None), r);
            Assert.Contains("unexpected argument 'now'. Usage: !test ping", r.LastText);
        }

        [Fact]
        public void Handle_QuotedArgument_FillsOneTextParameter()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test yell \"Big Ship\"", Caller(MyPromoteLevel.None), r);
            Assert.Equal("Big Ship", r.LastText);
        }

        [Fact]
        public void Handle_QuotedArgument_KeptTogether()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test echo \"hello world\" foo", Caller(MyPromoteLevel.None), r);
            Assert.Equal("hello world foo", r.LastText);
        }

        [Fact]
        public void Handle_NestedCommandPath_Resolves()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test grid list", Caller(MyPromoteLevel.None), r);
            Assert.Equal("grids", r.LastText);
        }

        [Fact]
        public void Handle_BroadcastReply_IsMarkedBroadcast()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test yell hi", Caller(MyPromoteLevel.None), r);

            var reply = Assert.Single(r.Replies);
            Assert.True(reply.Broadcast);
            Assert.Equal("hi", reply.Text);
        }

        [Fact]
        public void Handle_VoidHandler_SendsNothing()
        {
            var d = BuildDispatcher(out var r);
            bool handled = d.Handle("!test silent", Caller(MyPromoteLevel.None), r);
            Assert.True(handled);
            Assert.Empty(r.Replies);
        }

        [Fact]
        public void Handle_InsufficientPermission_IsDenied()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test secret", Caller(MyPromoteLevel.None), r);
            Assert.Contains("permission", r.LastText);
        }

        [Fact]
        public void Handle_SufficientPermission_RunsAdminCommand()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test secret", Caller(MyPromoteLevel.Admin), r);
            Assert.Equal("classified", r.LastText);
        }

        [Fact]
        public void Overview_HidesCommandsAboveCallerLevel()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test", Caller(MyPromoteLevel.None), r);

            string all = string.Join("\n", r.Texts);
            Assert.Contains("ping", all);
            Assert.Contains("grid list", all);
            Assert.DoesNotContain("secret", all);
        }

        [Fact]
        public void Overview_ShowsAdminCommandsToAdmin()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test", Caller(MyPromoteLevel.Admin), r);
            Assert.Contains("secret", string.Join("\n", r.Texts));
        }

        [Fact]
        public void Help_ForCommand_ShowsUsage()
        {
            var d = BuildDispatcher(out var r);
            d.Handle("!test help add", Caller(MyPromoteLevel.None), r);

            string all = string.Join("\n", r.Texts);
            Assert.Contains("!test add <a> [b]", all);
        }

        [Fact]
        public void Handle_UnknownSubcommand_RepliesUnknown()
        {
            var d = BuildDispatcher(out var r);
            bool handled = d.Handle("!test nope", Caller(MyPromoteLevel.None), r);
            Assert.True(handled);
            Assert.Contains("Unknown command", r.LastText);
        }

        [Fact]
        public void Handle_HandlerException_ReportsAndReplies()
        {
            Exception captured = null;
            var registry = new CommandRegistry();
            registry.RegisterModule(typeof(SampleCommands), "owner1");
            var r = new CapturingResponder();
            var d = new CommandDispatcher(registry, (msg, ex) => captured = ex);

            d.Handle("!test boom", Caller(MyPromoteLevel.None), r);

            Assert.NotNull(captured);
            Assert.IsType<InvalidOperationException>(captured);
            Assert.Contains("kaboom", r.LastText);
        }

        [CommandRoot("test", "Override Plugin", "overrides a command")]
        public sealed class OverrideCommands : CommandModule
        {
            [Command("ping", "replies pong2")]
            [Permission(MyPromoteLevel.None)]
            public string Ping() => "pong2";
        }

        [CommandRoot("def", "Default Plugin", "has a default command")]
        public sealed class DefaultCommands : CommandModule
        {
            [Command("", "the default")]
            [Permission(MyPromoteLevel.None)]
            public string Root() => "default-ran";

            [Command("sub", "a sub command")]
            [Permission(MyPromoteLevel.None)]
            public string Sub() => "sub-ran";
        }

        [CommandRoot("adm", "Admin Default Plugin", "default needs admin")]
        public sealed class AdminDefaultCommands : CommandModule
        {
            // No [Permission] => defaults to Admin.
            [Command("", "admin default")]
            public string Root() => "admin-default-ran";
        }

        [CommandRoot("delay", "Delay Plugin", "a default command with an argument")]
        public sealed class DefaultWithArgCommands : CommandModule
        {
            [Command("", "waits", "Usage: !delay [seconds]")]
            [Permission(MyPromoteLevel.None)]
            public string Root(int seconds = 10) => $"delay-{seconds}";

            [Command("cancel", "cancels")]
            [Permission(MyPromoteLevel.None)]
            public string Cancel() => "cancel-ran";
        }

        [CommandRoot("say", "Say Plugin", "a default command with a params array")]
        public sealed class DefaultWithParamsCommands : CommandModule
        {
            [Command("", "says the words")]
            [Permission(MyPromoteLevel.None)]
            public string Root(params string[] words) => "said " + string.Join(" ", words);
        }

        [CommandRoot("help", "Help Plugin", "tries to hijack help")]
        public sealed class HelpPrefixCommands : CommandModule
        {
            [Command("foo", "does foo")]
            [Permission(MyPromoteLevel.None)]
            public string Foo() => "foo";
        }

        private static CommandDispatcher BuildDispatcherFor(
            Type moduleType,
            out CapturingResponder responder
        )
        {
            var registry = new CommandRegistry();
            registry.RegisterModule(moduleType, "owner1");
            responder = new CapturingResponder();
            return new CommandDispatcher(registry, null);
        }

        [Fact]
        public void Handle_BarePrefix_WithDefault_RunsDefaultCommand()
        {
            var d = BuildDispatcherFor(typeof(DefaultCommands), out var r);
            bool handled = d.Handle("!def", Caller(MyPromoteLevel.None), r);

            Assert.True(handled);
            Assert.Equal("default-ran", Assert.Single(r.Replies).Text);
        }

        [Fact]
        public void Handle_BarePrefix_WithoutDefault_ShowsOverview()
        {
            // SampleCommands has no default command, so a bare prefix must still
            // print the auto-generated overview (regression guard).
            var d = BuildDispatcher(out var r);
            bool handled = d.Handle("!test", Caller(MyPromoteLevel.None), r);

            Assert.True(handled);
            string all = string.Join("\n", r.Texts);
            Assert.Contains("Test Plugin", all);
            Assert.Contains("ping", all);
        }

        [Fact]
        public void Handle_NamedSubcommand_StillResolves_WithDefaultPresent()
        {
            var d = BuildDispatcherFor(typeof(DefaultCommands), out var r);
            d.Handle("!def sub", Caller(MyPromoteLevel.None), r);
            Assert.Equal("sub-ran", r.LastText);
        }

        [Fact]
        public void Handle_DefaultWithArgument_BareUsesParameterDefault()
        {
            var d = BuildDispatcherFor(typeof(DefaultWithArgCommands), out var r);
            Assert.True(d.Handle("!delay", Caller(MyPromoteLevel.None), r));
            Assert.Equal("delay-10", Assert.Single(r.Replies).Text);
        }

        [Fact]
        public void Handle_DefaultWithArgument_GetsTheArgument()
        {
            var d = BuildDispatcherFor(typeof(DefaultWithArgCommands), out var r);
            Assert.True(d.Handle("!delay 30", Caller(MyPromoteLevel.None), r));
            Assert.Equal("delay-30", Assert.Single(r.Replies).Text);
        }

        [Fact]
        public void Handle_DefaultWithArgument_SubcommandNameWins()
        {
            var d = BuildDispatcherFor(typeof(DefaultWithArgCommands), out var r);
            d.Handle("!delay cancel", Caller(MyPromoteLevel.None), r);
            Assert.Equal("cancel-ran", Assert.Single(r.Replies).Text);
        }

        [Fact]
        public void Handle_DefaultWithArgument_BadValue_RepliesUsage()
        {
            var d = BuildDispatcherFor(typeof(DefaultWithArgCommands), out var r);
            d.Handle("!delay soon", Caller(MyPromoteLevel.None), r);
            Assert.Contains("'soon' is not a valid integer", r.LastText);
            Assert.Contains("!delay [seconds]", r.LastText);
        }

        [Fact]
        public void Handle_DefaultWithArgument_TooManyWords_IsUnknown()
        {
            var d = BuildDispatcherFor(typeof(DefaultWithArgCommands), out var r);
            d.Handle("!delay 30 40", Caller(MyPromoteLevel.None), r);
            Assert.DoesNotContain("delay-", r.LastText);
            Assert.Contains("Unknown command", r.LastText);
        }

        [Fact]
        public void Handle_DefaultWithoutArguments_DoesNotRunOnExtraWords()
        {
            // "!def typo" must not run the default: a typo after !stop would
            // otherwise stop the server.
            var d = BuildDispatcherFor(typeof(DefaultCommands), out var r);
            d.Handle("!def typo", Caller(MyPromoteLevel.None), r);
            Assert.DoesNotContain("default-ran", r.LastText);
            Assert.Contains("Unknown command", r.LastText);
        }

        [Fact]
        public void Handle_DefaultWithParams_TakesAllWords()
        {
            var d = BuildDispatcherFor(typeof(DefaultWithParamsCommands), out var r);
            d.Handle("!say hello there", Caller(MyPromoteLevel.None), r);
            Assert.Equal("said hello there", r.LastText);
        }

        [Fact]
        public void Handle_DefaultWithArgument_AboveCallerLevel_IsDenied()
        {
            var d = BuildDispatcherFor(typeof(AdminDefaultWithArgCommands), out var r);
            d.Handle("!admdelay 30", Caller(MyPromoteLevel.None), r);
            Assert.DoesNotContain("admin-delay", r.LastText);
            Assert.Contains("permission", r.LastText);
        }

        [Fact]
        public void Handle_Help_RootWithOnlyADefault_ShowsItsUsage()
        {
            var d = BuildDispatcherFor(typeof(AdminDefaultWithArgCommands), out var r);
            d.Handle("!admdelay help", Caller(MyPromoteLevel.Admin), r);
            Assert.Equal("Usage: !admdelay [seconds]", r.Replies[0].Text);
        }

        [Theory]
        [InlineData("!admdelay")]
        [InlineData("!admdelay help")]
        [InlineData("!help admdelay")]
        public void Handle_RootWithOnlyADefault_AboveCallerLevel_IsDenied(string line)
        {
            var d = BuildDispatcherFor(typeof(AdminDefaultWithArgCommands), out var r);
            d.Handle(line, Caller(MyPromoteLevel.None), r);
            Assert.Single(r.Replies);
            Assert.Equal("You do not have permission to use that command.", r.LastText);
        }

        [Fact]
        public void GlobalHelp_RootWithOnlyADefault_ShowsItsUsage()
        {
            var d = BuildDispatcherFor(typeof(AdminDefaultWithArgCommands), out var r);
            d.Handle("!help admdelay", Caller(MyPromoteLevel.Admin), r);
            Assert.Equal("Usage: !admdelay [seconds]", r.Replies[0].Text);
        }

        [Fact]
        public void Handle_Help_RootWithDefaultAndSubcommands_ShowsOverview()
        {
            var d = BuildDispatcherFor(typeof(DefaultWithArgCommands), out var r);
            d.Handle("!delay help", Caller(MyPromoteLevel.None), r);
            Assert.Contains("!delay cancel", string.Join("\n", r.Texts));
        }

        [CommandRoot("admdelay", "Admin Delay Plugin", "admin default command with an argument")]
        public sealed class AdminDefaultWithArgCommands : CommandModule
        {
            [Command("", "waits")]
            public string Root(int seconds = 10) => $"admin-delay-{seconds}";
        }

        [Fact]
        public void Handle_BarePrefix_DefaultAboveCallerLevel_IsDenied()
        {
            // The default needs Admin and the root has nothing else, so a
            // non-admin bare call gets "no permission", not an empty overview.
            var d = BuildDispatcherFor(typeof(AdminDefaultCommands), out var r);
            d.Handle("!adm", Caller(MyPromoteLevel.None), r);

            Assert.Single(r.Replies);
            Assert.Equal("Admin Default Plugin", r.Replies[0].Author);
            Assert.Contains("permission", r.LastText);
        }

        [Fact]
        public void Handle_BarePrefix_DefaultAtCallerLevel_RunsIt()
        {
            var d = BuildDispatcherFor(typeof(AdminDefaultCommands), out var r);
            d.Handle("!adm", Caller(MyPromoteLevel.Admin), r);
            Assert.Equal("admin-default-ran", r.LastText);
        }

        [Fact]
        public void Register_ConflictingCommand_LastRegistrationWins()
        {
            var registry = new CommandRegistry();
            registry.RegisterModule(typeof(SampleCommands), "owner1");
            registry.RegisterModule(typeof(OverrideCommands), "owner2");

            var r = new CapturingResponder();
            var d = new CommandDispatcher(registry, null);
            d.Handle("!test ping", Caller(MyPromoteLevel.None), r);

            Assert.Equal("pong2", r.LastText);
        }

        private static CommandDispatcher BuildMultiRootDispatcher(out CapturingResponder responder)
        {
            var registry = new CommandRegistry();
            registry.RegisterModule(typeof(SampleCommands), "owner1");
            registry.RegisterModule(typeof(DefaultCommands), "owner1");
            registry.RegisterModule(typeof(AdminDefaultCommands), "owner1");
            responder = new CapturingResponder();
            return new CommandDispatcher(registry, null);
        }

        [Fact]
        public void GlobalHelp_ListsTopLevelCommands_Sorted()
        {
            var d = BuildMultiRootDispatcher(out var r);
            bool handled = d.Handle("!help", Caller(MyPromoteLevel.Admin), r);

            Assert.True(handled);
            string all = string.Join("\n", r.Texts);
            // Each registered root appears as a top-level command, with its
            // description, sorted alphabetically by prefix (adm < def < test).
            Assert.Contains("!adm", all);
            Assert.Contains("!def", all);
            Assert.Contains("!test", all);
            Assert.True(
                all.IndexOf("!adm", StringComparison.Ordinal)
                    < all.IndexOf("!def", StringComparison.Ordinal)
            );
            Assert.True(
                all.IndexOf("!def", StringComparison.Ordinal)
                    < all.IndexOf("!test", StringComparison.Ordinal)
            );
            Assert.Contains("has a default command", all);
        }

        [Fact]
        public void GlobalHelp_DoesNotListSubcommands()
        {
            var d = BuildMultiRootDispatcher(out var r);
            d.Handle("!help", Caller(MyPromoteLevel.Admin), r);

            string all = string.Join("\n", r.Texts);
            Assert.DoesNotContain("!test ping", all);
            Assert.DoesNotContain("grid list", all);
            Assert.DoesNotContain("!def sub", all);
            Assert.DoesNotContain("a sub command", all);
        }

        [Fact]
        public void GlobalHelp_NonAdmin_HidesRootsWithoutAvailableCommands()
        {
            var d = BuildMultiRootDispatcher(out var r);
            d.Handle("!help", Caller(MyPromoteLevel.None), r);

            string all = string.Join("\n", r.Texts);
            // 'test' and 'def' expose commands a non-admin may use; 'adm' only has
            // an admin-level default, so it is a top-level command unavailable to
            // this caller and must not be listed.
            Assert.Contains("!test", all);
            Assert.Contains("!def", all);
            Assert.DoesNotContain("!adm", all);
        }

        [Fact]
        public void GlobalHelp_NoAvailableCommands_SaysSo()
        {
            var registry = new CommandRegistry();
            registry.RegisterModule(typeof(AdminDefaultCommands), "owner1");
            var r = new CapturingResponder();
            var d = new CommandDispatcher(registry, null);

            d.Handle("!help", Caller(MyPromoteLevel.None), r);

            string all = string.Join("\n", r.Texts);
            Assert.DoesNotContain("!adm", all);
            Assert.Contains("No server commands available", all);
        }

        [Fact]
        public void GlobalHelp_WithKnownPrefix_ListsThatRootsSubcommands()
        {
            var d = BuildMultiRootDispatcher(out var r);
            d.Handle("!help test", Caller(MyPromoteLevel.None), r);

            string all = string.Join("\n", r.Texts);
            // Drills into the 'test' root and lists its sub-commands rather than
            // the top-level listing.
            Assert.Contains("Test Plugin", all);
            Assert.Contains("!test ping", all);
            Assert.Contains("!test grid list", all);
            Assert.DoesNotContain("!def", all);
        }

        [Fact]
        public void GlobalHelp_WithUnknownPrefix_FallsBackToTopLevelListing()
        {
            var d = BuildMultiRootDispatcher(out var r);
            d.Handle("!help nosuchroot", Caller(MyPromoteLevel.Admin), r);

            string all = string.Join("\n", r.Texts);
            Assert.Contains("Server Commands", all);
            Assert.Contains("!test", all);
            Assert.Contains("!def", all);
        }

        [Fact]
        public void Register_HelpPrefix_IsRejected()
        {
            var registry = new CommandRegistry();
            var ex = Assert.Throws<CommandRegistrationException>(() =>
                registry.RegisterModule(typeof(HelpPrefixCommands), "owner1")
            );
            Assert.Contains("help", ex.Message);
        }
    }
}
