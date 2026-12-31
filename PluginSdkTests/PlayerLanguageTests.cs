using System;
using System.Collections.Generic;
using System.Linq;
using Magnetar.Legacy.Integration;
using MagnetarMod;
using PluginSdk.Commands;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRageMath;
using Xunit;
using Fake = PluginSdk.Tests.PluginViewTests.Fake;

namespace PluginSdk.Tests
{
    // Serializes the shared ModAPI and SDK bindings with the other fake-session tests.
    [Collection("ServerControl")]
    public sealed class PlayerLanguageTests : ICommandResponder, IDisposable
    {
        private const ulong SteamId = 123;
        private const long IdentityId = 42;
        private readonly PlayerLanguageReports reports = new(id => id == SteamId || id == 456);
        private readonly List<CommandReply> replies = new();
        private readonly CommandRegistry registry = new();
        private readonly CommandDispatcher dispatcher;
        private readonly IMyPlayerCollection oldPlayers = MyAPIGateway.Players;
        private readonly IMyMultiplayer oldMultiplayer = MyAPIGateway.Multiplayer;
        private readonly IMySession oldSession = MyAPIGateway.Session;

        public PlayerLanguageTests()
        {
            registry.RegisterModule(typeof(Demo), "owner");
            dispatcher = new CommandDispatcher(registry);
            PlayerLanguages.Lookup = reports.Get;
        }

        public void Dispose()
        {
            PlayerLanguages.Lookup = null;
            MissionScreens.Bind(null, null, null);
            MyAPIGateway.Players = oldPlayers;
            MyAPIGateway.Multiplayer = oldMultiplayer;
            MyAPIGateway.Session = oldSession;
        }

        void ICommandResponder.Send(in CommandReply reply, in CommandCaller caller) => replies.Add(reply);

        private static CommandCaller Caller(bool console = false) =>
            new(SteamId, IdentityId, "Tester", MyPromoteLevel.None, console);

        private void Report(MyLanguagesEnum language) =>
            reports.Receive(PlayerLanguageReports.Channel, new byte[] { 1, (byte)language }, SteamId, false);

        private string Run(string message, bool console = false)
        {
            replies.Clear();
            Assert.True(dispatcher.Handle(message, Caller(console), this));
            return string.Join("\n", replies.Select(r => r.Text));
        }

        [CommandRoot("demo", "Demo", "Tools")]
        [CommandTranslation(MyLanguagesEnum.German, "Werkzeuge")]
        public sealed class Demo : CommandModule
        {
            private static readonly Dictionary<MyLanguagesEnum, string> Greetings = new()
            {
                [MyLanguagesEnum.German] = "Hallo",
                [MyLanguagesEnum.French] = "Bonjour",
            };

            [Command("greet", "Greet", "Greet someone")]
            [CommandTranslation(MyLanguagesEnum.German, "Grüßen", "Begrüße jemanden",
                "Benutzung: !demo greet <Name>", "Bitte einen Namen angeben.")]
            [CommandTranslation(MyLanguagesEnum.French, "Saluer")]
            [Permission(MyPromoteLevel.None)]
            public CommandReply Greet(string name)
            {
                string text = Context.Localize("Hello", Greetings);
                Context.Respond(text, Color.Yellow);
                return CommandReply.Info($"{text} {name}").WithAuthor("Host").AsBroadcast();
            }

            [Command("hidden")]
            [CommandTranslation(MyLanguagesEnum.German, "Geheim")]
            public void Hidden() { }
        }

        [Fact]
        public void ClientReportsOnlyChanges_AndOnlyForRemoteMultiplayer()
        {
            int sends = 0;
            bool server = true;
            bool active = true;
            var language = MyLanguagesEnum.German;
            var config = Fake.Create<IMyConfig>(new() { ["Language"] = _ => language });
            MyAPIGateway.Session = Fake.Create<IMySession>(new() { ["Config"] = _ => config });
            MyAPIGateway.Multiplayer = Fake.Create<IMyMultiplayer>(new()
            {
                ["IsServer"] = _ => server,
                ["MultiplayerActive"] = _ => active,
                ["SendMessageToServer"] = args =>
                {
                    sends++;
                    Assert.True((bool)args[2]);
                    if (sends == 1)
                        return false;
                    reports.Receive((ushort)args[0], (byte[])args[1], SteamId, false);
                    return true;
                },
            });
            var mod = new MagnetarModSession();
            void Tick()
            {
                for (int i = 0; i < 300; i++)
                    mod.UpdateAfterSimulation();
            }

            Tick();
            server = false;
            active = false;
            Tick();
            Assert.Equal(0, sends);
            active = true;
            Tick();
            Assert.Null(Caller().Language);
            Tick();
            Tick();
            Assert.Equal(2, sends);
            Assert.Equal("Hallo\nHallo Sam", Run("!demo greet Sam"));
            language = MyLanguagesEnum.French;
            Tick();
            Assert.Equal(3, sends);
            Assert.Equal("Bonjour\nBonjour Sam", Run("!demo greet Sam"));
        }

        [Fact]
        public void InvalidReportsCannotReplaceAnotherClientsLanguage()
        {
            Report(MyLanguagesEnum.German);
            const ushort channel = PlayerLanguageReports.Channel;
            byte[] valid = { 1, (byte)MyLanguagesEnum.French };
            reports.Receive(channel, valid, 456, false);
            reports.Receive(channel, valid, 0, false);
            reports.Receive(channel, valid, 789, false);
            reports.Receive(channel, valid, SteamId, true);
            reports.Receive(channel + 1, valid, SteamId, false);
            byte[][] invalid = { null, [], [1], [1, 0, 0], [2, 0], [1, 255] };
            foreach (byte[] bad in invalid)
                reports.Receive(channel, bad, SteamId, false);

            Assert.Null(reports.Get(0));
            Assert.Null(reports.Get(789));
            Assert.Equal(MyLanguagesEnum.French, PlayerLanguages.GetBySteamId(456));
            Assert.Equal(MyLanguagesEnum.German, PlayerLanguages.GetBySteamId(SteamId));
        }

        [Fact]
        public void LookupsTrackCurrentIdentityAndConnection_CallerKeepsSnapshot()
        {
            long current = IdentityId;
            MyAPIGateway.Players = Fake.Create<IMyPlayerCollection>(new()
            {
                ["TryGetSteamId"] = args => (long)args[0] == current ? SteamId : 0UL,
            });
            Assert.Null(Caller().Language);
            Report(MyLanguagesEnum.English);
            var caller = Caller();
            current++;
            Assert.Null(PlayerLanguages.GetByIdentityId(IdentityId));
            Assert.Equal(MyLanguagesEnum.English, PlayerLanguages.GetByIdentityId(current));
            reports.Remove(SteamId);
            Assert.Null(PlayerLanguages.GetByIdentityId(current));
            Assert.Null(Caller().Language);
            Report(MyLanguagesEnum.German);
            Assert.Equal(MyLanguagesEnum.German, Caller().Language);
            Assert.Equal(MyLanguagesEnum.English, caller.Language);
            PlayerLanguages.Lookup = null;
            Assert.Null(PlayerLanguages.GetBySteamId(SteamId));
        }

        [Fact]
        public void ChatAndMissionHelpUseSameTranslation_AndRespectPermissions()
        {
            Report(MyLanguagesEnum.German);
            Assert.Contains("!demo - Werkzeuge", Run("!help"));
            string overview = Run("!help demo");
            Assert.Contains("Demo - Werkzeuge", overview);
            Assert.Contains("!demo greet - Grüßen", overview);
            Assert.DoesNotContain("Geheim", overview);
            string help = Run("!demo help greet");
            Assert.Equal("Benutzung: !demo greet <Name>\nBegrüße jemanden", help);
            Assert.Equal("Bitte einen Namen angeben. Benutzung: !demo greet <Name>", Run("!demo greet"));
            Assert.Equal(MyFontEnum.Red, Assert.Single(replies).Font);

            var screens = new List<string>();
            MissionScreens.Bind((id, content) =>
            {
                Assert.Equal(IdentityId, id);
                Assert.Null(content.OkButtonCaption);
                screens.Add(content.ScreenDescription.Replace("\r", "").TrimEnd());
                return true;
            }, null, null);
            Assert.Empty(Run("!demo"));
            Assert.Empty(Run("!demo help greet"));
            Assert.Equal(new[] { overview, help }, screens);
            Assert.Contains("Usage: !demo greet <name>", Run("!demo help greet", console: true));
            Assert.Equal(2, screens.Count);
        }

        [Fact]
        public void RepliesPreserveFormattingAndFallBackForMissingLanguageAndConsole()
        {
            Assert.Equal("Hello\nHello Sam", Run("!demo greet Sam"));
            Report(MyLanguagesEnum.German);
            Assert.Equal("Hallo\nHallo Sam", Run("!demo greet Sam"));
            Assert.Equal(Color.Yellow, replies[0].Color);
            Assert.Equal("Demo", replies[0].Author);
            Assert.False(replies[0].Broadcast);
            Assert.Equal("Host", replies[1].Author);
            Assert.Equal(MyFontEnum.Blue, replies[1].Font);
            Assert.True(replies[1].Broadcast);
            Assert.Null(Caller(console: true).Language);
            Assert.Equal("Hello\nHello Sam", Run("!demo greet Sam", console: true));
            Report(MyLanguagesEnum.French);
            Assert.Equal("Utilisation : !demo greet <name>\nSaluer", Run("!demo help greet"));
            Report(MyLanguagesEnum.Japanese);
            Assert.Equal("使い方: !demo greet <name>\nGreet someone", Run("!demo help greet"));
            Assert.Equal("Hello\nHello Sam", Run("!demo greet Sam"));
        }

        [CommandRoot("wait")]
        public sealed class DefaultCommand : CommandModule
        {
            [Command("", "Wait")]
            [CommandTranslation(MyLanguagesEnum.German, "Warten", usage: "Benutzung: !wait <Sekunden>")]
            [Permission(MyPromoteLevel.None)]
            public void Wait(int seconds) { }
        }

        [Fact]
        public void DefaultCommandHelpFallsBackToChatWhenMissionSendFails()
        {
            registry.RegisterModule(typeof(DefaultCommand), "owner");
            Report(MyLanguagesEnum.German);
            MissionScreens.Bind((id, content) => false, null, null);
            Assert.Equal("Benutzung: !wait <Sekunden>\nWarten", Run("!help wait"));
            Assert.Contains("Benutzung: !wait <Sekunden>", Run("!wait invalid"));
        }

        [CommandRoot("plain")]
        public sealed class Untranslated : CommandModule
        {
            [Command("set")]
            [Permission(MyPromoteLevel.None)]
            public void Set(int amount) { }

            [Command("name")]
            [Permission(MyPromoteLevel.None)]
            public void Name(string text) => throw new InvalidOperationException("{0} boom");

            [Command("admin")]
            public void Admin() { }
        }

        [Fact]
        public void BuiltInMessagesFollowLanguage_WithoutPluginTranslations()
        {
            registry.RegisterModule(typeof(Untranslated), "owner");
            Report(MyLanguagesEnum.German);
            Assert.Equal("Unbekannter Befehl. Versuche !plain help", Run("!plain nope"));
            Assert.Equal("Du hast keine Berechtigung, diesen Befehl zu verwenden.", Run("!plain admin"));
            Assert.Equal("Befehl nicht gefunden: !plain nope", Run("!plain help nope"));
            Assert.Equal("Befehl fehlgeschlagen: {0} boom", Run("!plain name x"));
            Assert.Equal("fehlendes Argument <amount>. Benutzung: !plain set <amount>", Run("!plain set"));
            Assert.Equal("'{1}' ist kein gültiger Wert (Ganzzahl) für <amount>. Benutzung: !plain set <amount>",
                Run("!plain set {1}"));
            Assert.Equal("unerwartetes Argument 'b' (Text mit Leerzeichen in Anführungszeichen setzen). "
                + "Benutzung: !plain name <text>", Run("!plain name a b"));
            Assert.EndsWith("Gib !plain help <command> ein, um Details zu sehen.", Run("!plain"));
            string global = Run("!help");
            Assert.StartsWith("=== Serverbefehle ===", global);
            Assert.EndsWith("oder seine Unterbefehle anzuzeigen.", global);
            Assert.Equal("Hilfe", replies[0].Author);

            Report(MyLanguagesEnum.ChineseChina);
            Assert.Equal("缺少参数 <amount>。 用法：!plain set <amount>", Run("!plain set"));
            Assert.Equal("missing argument <amount>. Usage: !plain set <amount>", Run("!plain set", console: true));
        }

        [Fact]
        public void EveryGameLanguageHasEveryBuiltInMessage()
        {
            foreach (MyLanguagesEnum language in Enum.GetValues(typeof(MyLanguagesEnum)))
            foreach (CommandMessage message in Enum.GetValues(typeof(CommandMessage)))
            {
                string text = CommandMessages.Get(language, message);
                Assert.False(string.IsNullOrWhiteSpace(text));
                string english = CommandMessages.Get(null, message);
                for (int i = 0; i < 3; i++)
                    Assert.Equal(english.Contains($"{{{i}}}"), text.Contains($"{{{i}}}"));
                // A missing table would silently fall back to English
                if (message == CommandMessage.NoPermission && language != MyLanguagesEnum.English)
                    Assert.NotEqual(english, text);
            }
        }

        [CommandRoot("demo", "Defaults")]
        public sealed class CommandDefaults : CommandModule
        {
            [Command("ban", Usage = "Usage: !demo ban <player> [30m]", ArgumentError = "Give a player.")]
            [CommandTranslation(MyLanguagesEnum.German, usage: "Benutzung: !demo ban <Spieler>",
                argumentError: "Bitte einen Spieler angeben.")]
            [CommandTranslation(MyLanguagesEnum.French, "Bannir", argumentError: "Indiquez un joueur.")]
            [Permission(MyPromoteLevel.None)]
            public void Ban(string player) { }

            [Command("kick", ArgumentError = "Give a player.")]
            [Permission(MyPromoteLevel.None)]
            public void Kick(string player) { }
        }

        [Fact]
        public void CommandDefaultsApplyBetweenTranslationAndGeneratedText()
        {
            registry.RegisterModule(typeof(CommandDefaults), "other");
            const string fallback = "Give a player. Usage: !demo ban <player> [30m]";
            Assert.Equal(fallback, Run("!demo ban"));
            Report(MyLanguagesEnum.German);
            Assert.Equal("Bitte einen Spieler angeben. Benutzung: !demo ban <Spieler>", Run("!demo ban"));
            Assert.Equal("Give a player. Benutzung: !demo kick <player>", Run("!demo kick"));
            Assert.Equal(fallback, Run("!demo ban", console: true));
            Report(MyLanguagesEnum.French);
            Assert.Equal("Indiquez un joueur. Usage: !demo ban <player> [30m]", Run("!demo ban"));
            Report(MyLanguagesEnum.Japanese);
            Assert.Equal(fallback, Run("!demo ban a b"));
            Assert.Equal("Usage: !demo ban <player> [30m]", Run("!demo help ban"));
        }

        [CommandRoot("demo", "Second")]
        public sealed class SecondPlugin : CommandModule
        {
            [Command("", "Default")]
            public void Default() { }

            [Command("lines")]
            [Permission(MyPromoteLevel.None)]
            public IEnumerable<string> Lines()
            {
                Context.Respond("plain");
                Context.Respond("colour", Color.Red);
                Context.Respond(CommandReply.Ok("reply"));
                Context.Respond(CommandReply.Ok("own").WithAuthor("Own"));
                return new[] { "item" };
            }

            [Command("fail")]
            [Permission(MyPromoteLevel.None)]
            public void Fail(int number) => throw new InvalidOperationException("boom");

            [Command("admin")]
            public void Admin() { }
        }

        private string[] Authors(string message)
        {
            Run(message);
            return replies.Select(r => r.Author).Distinct().ToArray();
        }

        [Fact]
        public void RepliesAreSignedByTheModuleThatRegisteredTheCommand()
        {
            registry.RegisterModule(typeof(SecondPlugin), "other");
            registry.RegisterModule(typeof(Untranslated), "other");
            Assert.Equal(new[] { "Second", "Own" }, Authors("!demo lines"));
            foreach (string message in new[] { "!demo fail 1", "!demo fail", "!demo admin", "!demo help fail" })
                Assert.Equal(new[] { "Second" }, Authors(message));
            Assert.Equal(new[] { "Demo", "Host" }, Authors("!demo greet Sam"));

            // These belong to no module, or would reveal a hidden command's owner
            foreach (string message in new[] { "!demo nope", "!demo", "!demo help", "!demo help nope", "!demo help admin" })
                Assert.Equal(new[] { "Demo" }, Authors(message));

            // No title: the prefix, as before
            Assert.Equal(new[] { "plain" }, Authors("!plain name x"));

            var titles = new List<string>();
            MissionScreens.Bind((id, content) =>
            {
                titles.Add(content.ScreenTitle);
                return true;
            }, null, null);
            Run("!demo help fail");
            Run("!demo");
            Assert.Equal(new[] { "Second", "Demo" }, titles);
        }

        [CommandRoot("demo", "Other", "Replacement")]
        [CommandTranslation(MyLanguagesEnum.German, "Ersatz")]
        public sealed class Replacement : CommandModule
        {
            [Command("greet")]
            [CommandTranslation(MyLanguagesEnum.German, "Willkommen")]
            [Permission(MyPromoteLevel.None)]
            public void Greet() { }
        }

        [Fact]
        public void RemovingOverrideRestoresTranslationsWithTheirOwner()
        {
            Report(MyLanguagesEnum.German);
            registry.RegisterModule(typeof(Replacement), "other");
            Assert.Contains("!demo - Werkzeuge", Run("!help"));
            Assert.Contains("Willkommen", Run("!demo help greet"));
            registry.Unregister("other");
            Assert.Contains("Begrüße jemanden", Run("!demo help greet"));
            registry.RegisterModule(typeof(Replacement), "other");
            registry.Unregister("owner");
            Assert.Contains("!demo - Ersatz", Run("!help"));
        }

        [CommandRoot("demo")]
        [CommandTranslation((MyLanguagesEnum)255, "Bad")]
        public sealed class Invalid : CommandModule
        {
            [Command("greet")]
            [CommandTranslation(MyLanguagesEnum.German, "A")]
            [CommandTranslation(MyLanguagesEnum.German, "B")]
            public void Greet() { }
        }

        [Fact]
        public void InvalidAndDuplicateLanguagesRejectWholeModule()
        {
            var error = Assert.Throws<CommandRegistrationException>(() =>
                registry.RegisterModule(typeof(Invalid), "other"));
            Assert.Contains("invalid command language", error.Message);
            Assert.Contains("duplicate command translations", error.Message);
            Assert.Equal("Hello\nHello Sam", Run("!demo greet Sam"));
        }
    }
}
