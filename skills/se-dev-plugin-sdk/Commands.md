# Chat Commands: Declarative Server Commands

`PluginSdk.Commands` lets a plugin add server-side chat commands — the
`!something` lines players type in chat — by writing attribute-decorated
methods, with no parsing, dispatching or reply boilerplate. It mirrors the
ergonomics of Torch's command system but is namespaced per plugin and runs on
Magnetar's host.

Every command a plugin adds lives under one short **prefix** (the "root"), so a
plugin called Essentials might own `!ess`:

```
!ess               → overview of the plugin's commands
!ess help [cmd]    → usage for the root, or one command
!ess save          → a command
!ess tp Bob 10     → a command with arguments
```

The plugin **registers its command modules explicitly** (usually from `Init()`)
— there is no silent assembly discovery. This mirrors calling
`Harmony.PatchAll()`: the host intercepts global chat and dispatches matching
`!`-lines (suppressing them from normal chat so other players never see the
command text), but the set of command modules is whatever the plugin hands
over. See [Registration](#registration) below.

## A command module

```csharp
using PluginSdk.Commands;
using VRage.Game.ModAPI;   // MyPromoteLevel
using VRageMath;           // Color

[CommandRoot("ess", "Essentials", "core admin tools")]
public sealed class EssentialsCommands : CommandModule
{
    [Command("save", "Saves the world")]
    [Permission(MyPromoteLevel.Admin)]
    public string Save()
    {
        // ... trigger a save ...
        return "World saved.";          // returned text is sent to the caller
    }

    [Command("tp", "Teleport to a player")]
    [Permission(MyPromoteLevel.Moderator)]
    public CommandReply Teleport(string target, int distance = 5)
    {
        // Context exposes who called and the parsed args.
        if (string.IsNullOrEmpty(target))
            return CommandReply.Error("No target given.");
        return CommandReply.Ok($"Teleported {Context.Caller.Name} to {target}.");
    }

    [Command("broadcast", "Announce to everyone")]
    [Permission(MyPromoteLevel.Admin)]
    public CommandReply Announce(params string[] words)
        => CommandReply.Announce(string.Join(" ", words), Color.Yellow);
}
```

This exposes `!ess`, `!ess help`, `!ess save`, `!ess tp` and `!ess broadcast`.
A plugin may declare several modules sharing one prefix; their commands merge
under the same root.

## Registration

Command modules are **registered explicitly** through the static
`ServerCommands` facade — analogous to calling `Harmony.PatchAll()`. You always
pass your **own assembly**; the host uses it to attribute ownership of the
registered prefixes, so you never pass an id:

```csharp
using System.Reflection;   // Assembly
using PluginSdk.Commands;
using VRage.Plugins;       // IPlugin

public sealed class EssentialsPlugin : IPlugin
{
    public void Init(object gameInstance)
    {
        // Scan this plugin's assembly for [CommandRoot] modules:
        ServerCommands.Register(Assembly.GetExecutingAssembly());

        // ...or name the module types explicitly (no scan, compiler-checked):
        // ServerCommands.Register(Assembly.GetExecutingAssembly(),
        //                         typeof(EssentialsCommands), typeof(InfoCommands));
    }

    public void Update() { }
    public void Dispose() { }
}
```

| Call | What it does |
|---|---|
| `ServerCommands.Register(assembly)` | Registers every `[CommandRoot]` `CommandModule` in the assembly. The usual one-liner. |
| `ServerCommands.Register(assembly, params Type[])` | Registers the named module types only — prefer this when you want the set to be obvious and compiler-checked. |

Registration is **explicit**: the host never silently discovers command
classes. Because ownership comes from the assembly you pass — not from a host
time window — you may register from `Init()` or at any later point (e.g. when a
feature is enabled). `Init()` is the natural place, since it runs once at
startup and the registry persists for the host's lifetime. Registration is safe
from any thread, including while commands run.

`Register(assembly)` is all or nothing: if any module in the assembly is invalid
(for example it defines a `help` command or has a bad prefix), none of that
assembly's commands are registered and every problem found is logged in one
message, so you can fix them all at once. With
`Register(assembly, params Type[])` each named module is registered on its own, so
a bad one is logged and skipped while the others still register. Neither overload
throws for an invalid module. Calling `Register` with no host present (no
registrar installed) throws `InvalidOperationException`.

## The pieces

| Type | Role |
|---|---|
| `[CommandRoot(prefix, title?, description?)]` | Class attribute on a `CommandModule`. Chooses the `!prefix` and the overview title, which also signs every reply to the module's commands. |
| `[Command("path", description?, helpText?)]` | Method attribute. The path is split on spaces into a nested command (`"grid list"` → `!ess grid list`). Optional properties: `Usage`, `ArgumentError`. |
| `[Permission(MyPromoteLevel)]` | Minimum level to run the command. **Absent ⇒ `Admin`** — forgetting it fails safe, not open. |
| `CommandModule` | Base class. A fresh instance is created per call; `Context` is set before the handler runs. Keep modules stateless. |
| `CommandContext Context` | Per-call environment: `Caller`, `Args`, `RawArgs`, `Prefix`, and `Respond(...)`. |
| `CommandReply` | A reply with optional `Color`, `Font`, `Author`, and a `Broadcast` flag. |

## Command paths and sub-namespaces

`[Command("grid list")]` and `[Command("grid delete")]` create a `grid`
sub-namespace automatically. `!ess grid list` resolves the deepest matching
path; remaining words become arguments. Intermediate words with no handler of
their own simply act as grouping.

## Default command

`[Command("")]` is the root's default command. A bare `!prefix` runs it, and
so does `!prefix <args>` when the first word names no subcommand, so a module
rooted at `restart` with `Restart(int seconds = 10)` answers both `!restart`
and `!restart 30`. Subcommand names win over arguments. The default only takes
as many words as it has parameters (any number with a trailing `params`
array); with more, the caller gets "Unknown command", so `!stop typo` does
not run a parameterless `!stop`. A root without a default shows its overview
for a bare `!prefix`. A root with nothing but a default has no overview:
`!prefix help` and `!help prefix` show the default's usage, and a caller below
its level gets the "no permission" reply for those and for a bare `!prefix`.

## Arguments

Handler parameters are bound positionally from the words after the command
path:

- Supported types: `string`, the integer and floating-point primitives,
  `bool` (`true/false`, `yes/no`, `on/off`, `1/0`), and any `enum`
  (case-insensitive by name).
- Parameters with a C# default value are **optional**.
- A trailing `params string[]` captures **all** remaining words.
- Quote `"multi word"` arguments to keep spaces; `\` escapes the next char.

If a required argument is missing, a value does not parse, or there are more
words than parameters, the caller automatically gets an error with the
generated usage line, e.g. `!ess tp <target> [distance]` — the handler is not
called. A handler taking one `string name` refuses `Big Ship` rather than run
on `Big`: take a name of several words with a trailing `params string[]`, or
let players quote it.

## Localized commands

Magnetar 2.4.3.18 introduces localized commands in PluginSdk contract 1.5.
For compatibility with older hosts, guard these APIs with
[`#if PLUGIN_SDK_1_5`](Platform.md#pluginsdk-contract-symbols).

`Context.Caller.Language` captures the player's configured Space Engineers
language (`VRage.MyLanguagesEnum?`) when the command starts.
It is null for the console, before the first report and when the client lacks
an updated [MagnetarMod](../../MagnetarMod/README.md#player-language).
English is a real reported value, distinct from null. The setting is a
client preference. Never use it to identify or authorize a player.

Use `[CommandTranslation]` once per language on a module for its root
description and on a method for its command text. Keep the usual attributes
as defaults. The same text appears in chat and mission-screen help.

```csharp
using System.Collections.Generic;
using PluginSdk.Commands;
using VRage;
using VRage.Game.ModAPI;

[CommandRoot("demo", "Demo", "Tools")]
[CommandTranslation(MyLanguagesEnum.German, "Werkzeuge")]
public sealed class Greetings : CommandModule
{
    private static readonly Dictionary<MyLanguagesEnum, string> Hello = new()
    {
        [MyLanguagesEnum.German] = "Hallo",
        [MyLanguagesEnum.French] = "Bonjour"
    };

    [Command("greet", "Greet", "Greet someone")]
    [CommandTranslation(MyLanguagesEnum.German, "Grüßen",
        helpText: "Begrüße jemanden",
        usage: "Benutzung: !demo greet <Name>",
        argumentError: "Bitte einen Namen angeben.")]
    [Permission(MyPromoteLevel.None)]
    public CommandReply Greet(string name)
    {
        string greeting = Context.Localize("Hello", Hello);
        return CommandReply.Info($"{greeting} {name}!");
    }
}
```

- `!help` and `!demo` show translated descriptions. `!demo help greet`
  uses translated help, then the translated description, then the usual
  help or description. Paths, aliases, permissions and binding stay the same.
- `usage` supplies the complete usage line for help and binding errors.
  `argumentError` replaces the binder's explanation for this command.
  Omit either to use the command's own default, then the generated text.
- `Usage` and `ArgumentError` on `[Command]` are those defaults, for players
  whose language has no translation and for the console. They replace the
  generated text in every such language, so set them only when the generated
  text would mislead. New in PluginSdk contract 1.6 (Magnetar 2.4.3.20); guard
  them with `#if PLUGIN_SDK_1_6` when the plugin must build on older hosts:

  ```csharp
  [Command("ban", "Ban a player",
      Usage = "Usage: !demo ban <player> [30m|2h|7d] [reason]",
      ArgumentError = "Give a player, then an optional duration.")]
  ```

- Since Magnetar 2.4.3.19 the host translates its own messages into every game
  language: unknown command, missing permission, argument errors, the generated
  `Usage:` line, help headings and footers. This needs no attribute, so set
  `argumentError` only for wording specific to the command. The console and
  players without a reported language get English.
- `Context.Localize` accepts an `IReadOnlyDictionary<MyLanguagesEnum, string>`.
  Supply it in code or populate it from plugin resources. A missing entry,
  null translation or unknown language returns the first argument. Pass
  the result to `Context.Respond`, return it directly or use any
  `CommandReply` factory. A broadcast uses the caller's language for everyone.
- Invalid language values or duplicate translations on one member fail
  registration under the same rules as other command errors.

Outside a command, call `PluginSdk.PlayerLanguages.GetBySteamId(steamId)`
from any thread or `PluginSdk.PlayerLanguages.GetByIdentityId(identityId)`
on the game thread. Both return a nullable game language. Identity lookup
uses the current game mapping. Reports are local to the connected server
and expire on disconnect or session unload.

## Replying

The simplest reply is the **return value**:

| Return type | Effect |
|---|---|
| `void` | Sends nothing. Call `Context.Respond(...)` yourself if needed. |
| `string` | Sent privately to the caller (white). |
| `CommandReply` | Full control: colour, font, author, broadcast. |
| `IEnumerable` | One reply per item: `string` items are sent privately, `CommandReply` items with their full formatting; empty items are skipped. |

Or reply explicitly through the context at any point:

```csharp
Context.Respond("plain line to the caller");
Context.Respond("warning", Color.Orange);
Context.Respond(CommandReply.Announce("server restarting", Color.Red));
```

### Formatting

Space Engineers chat supports a **font** and an arbitrary **RGB colour** per
message, plus the **author** label shown as the sender.

- `CommandReply.Ok` (white), `CommandReply.Info` (blue) and `CommandReply.Error`
  (red) set the font; the client renders the matching colour.
- Set an explicit `Color` (via `CommandReply.Announce(text, color)` or
  `WithColor`) for any RGB value.
- `Font` accepts a `VRage.Game.MyFontEnum` constant (`White`, `Red`, `Green`,
  `Blue`, `DarkBlue`, ...).
- `Author` is the sender label. When you don't set it, a reply to a command is
  signed with the **title** of the module that registered it (e.g. `Essentials`),
  or the prefix when the module has no title. This covers your handler's replies
  and the built-in usage, argument, permission and failure replies, also when
  several plugins share the prefix. Overviews and unknown-command replies belong
  to no single module and use the title of the first plugin registered on the
  prefix. Override per reply with `WithAuthor`. Before Magnetar 2.4.3.20,
  handler replies were signed with the prefix.

`Broadcast` replies go to every player; otherwise the reply is private to the
caller. Set it fluently with `AsBroadcast()` (defaults to `true`).

How the host delivers them:

- **Broadcast** replies use the game's scripted chat message: the font colours
  the author label, and an explicit `Color` tints it.
- **Private** replies are sent only to the caller's client (the per-client chat
  event vanilla uses for its anti-spam notices), so other clients never receive
  them. That event cannot carry a font or an author colour: the author label
  shows in the game's colour for server messages, and the reply's `Color`, or
  else its font's colour (red for `Error`, light blue for `Info`), colours the
  message text instead. `Ok`/white replies keep white text.
- A private reply with no player client to receive it (the server console, a
  caller without a Steam id) is written to the Magnetar log, never sent to
  other players.

Build replies fluently:

```csharp
return CommandReply.Ok("done").WithColor(Color.LightGreen).WithAuthor("Ess");
return CommandReply.Info("server restarting").AsBroadcast();
```

Return `CommandReply.None` to send nothing — a silent success when the command
already replied through `Context.Respond(...)` or has no user-facing output.

## Permissions and visibility

Levels are Keen's `MyPromoteLevel`: `None`, `Scripter`, `Moderator`,
`SpaceMaster`, `Admin`, `Owner`. A caller below a command's level gets a short
"no permission" reply, and the command is **hidden** from that caller's
`!prefix` overview and `help` — so permission also controls discoverability.

## What the host does for you

- Registers the modules you hand it (see [Registration](#registration)),
  attributing ownership to the assembly you pass.
- Intercepts global chat, parses the `!prefix ...` line, checks permission,
  binds arguments, runs the handler on the game thread, and sends replies.
- Suppresses recognised command lines from being broadcast to other players.
- Generates `!prefix` overview and `!prefix help [cmd]` automatically — do not
  define a `help` command yourself (the name is reserved). When the
  `MissionScreens` host sender is available, generated help opens as a mission
  screen through `MagnetarMod`; otherwise it falls back to chat.
- Several modules — even from different plugins — may share one prefix; their
  commands merge under the same root. If two commands resolve to the same path,
  the **last registration wins**, so a plugin can deliberately override another's
  command. Overriding is not a lock-down: the host keeps the overridden command,
  and once plugins can be unloaded, removing the overriding plugin brings it back
  at its own permission level.

## Running a command from your own console

A plugin with a console of its own (Quasar.Agent runs the lines typed into
Quasar's Chat page) runs a line through every registered command with
`ServerCommands.Execute`, on the game thread:

```csharp
var console = new CommandCaller(0UL, 0L, "Quasar", MyPromoteLevel.Owner, isConsole: true);
bool handled = ServerCommands.Execute("!ess playerlist", console, myResponder);
```

Replies go to `myResponder`, not chat; a reply with `Broadcast` set is still
yours to send to the players. It returns `false` when the line names no
registered command. A host older than this method (Magnetar 2.4.3.4 and
earlier) has no `ServerCommands.Execute`, so the call throws
`MissingMethodException` there; call it from a separate non-inlined method and
catch that. A plugin built against an older PluginSdk looks it up by reflection
instead, as Quasar.Agent does.

## Notes and limits

- Commands are accepted on the global, faction and private chat channels.
- A line may also start with the full-width `！` (U+FF01), which Chinese and
  other CJK input methods type by default; it is handled exactly like `!`.
  Only the first character counts: a `！` later in a line is ordinary text.
- Modules are instantiated per invocation; persistent state belongs in your
  plugin, reachable via static members the plugin sets up.
- The whole pipeline (`CommandRegistry` → `CommandDispatcher`) is independent of
  the game session, so command logic can be unit-tested against a fake
  `ICommandResponder`.

## Administrator command aliases

A control plane can replace the host's alias snapshot on the game thread with
`ServerCommands.SetAliases(IEnumerable<KeyValuePair<string, string>>)`. The host
implements the optional `ICommandAliasConfigurator` capability alongside its registrar.
Unsupported hosts throw `InvalidOperationException`; this API requires PluginSdk
contract **1.1**. Magnetar's command service forwards it to the existing dispatcher.
The control plane owns persistence. Quasar stores aliases per configuration profile
and applies them through Quasar.Agent configuration, including canonical cluster
configuration. Plugins should continue to register their own namespaced commands.

For example, mapping `!grids list` to `!ess grids list` lets a player type
`!grids list "Big Ship"`. The dispatcher expands the longest matching whole-token
prefix, ignoring case, then appends the already-tokenized remaining arguments.
Quotes and escapes retain their argument grouping. Alias matching takes precedence
over registered command paths, so an admin can intentionally override a collision.
An empty snapshot removes all aliases.

Paths start with `!` and contain ASCII letters, digits, underscores or hyphens,
separated by spaces or tabs. A snapshot supports at most 64 entries, each path at
most 512 characters. Duplicate sources (including case/whitespace variants), exact
self aliases and sources rooted at `!help` are rejected. Validation rejects the
whole update before replacing the previous snapshot.

Expansion happens once. Aliases do not chain, so cycles cannot recurse. A missing
target root consumes the alias and replies privately with an error. A missing
subcommand receives the normal command error. The dispatcher preserves the
original `CommandCaller` and `ICommandResponder`; the target command's normal
permission checks and reply rules still apply. Player aliases never gain console
identity or Owner privileges. Aliases are not added to generated `!help` listings;
the target commands remain visible according to their permissions.
