---
name: se-dev-plugin-sdk
description: Handbook for plugin developers using Magnetar's PluginSdk to declare configuration variables, the UI layout Quasar renders remotely, server-side chat commands, client mission-screen popups, server lifecycle control (save/reload/quit/restart), cluster node-link services, case-insensitive paths, environment-agnostic logging, and self-describing runtime statistics.
license: MIT
---

# Magnetar PluginSdk — Developer Handbook

> **C# 14 syntax.** All examples in this handbook use the C# 14 `field`
> contextual keyword in property accessors (no explicit private backing
> field). `PluginSdk.csproj` sets `<LangVersion>latest</LangVersion>`; consumer
> plugins should do the same. The library still targets `netstandard2.0` — the
> `field` keyword is a compile-time feature and does not change runtime
> compatibility.

`PluginSdk` is the small .NET Standard 2.0 library a Magnetar plugin uses to
declare its configuration. The same declaration drives three things at once:

1. **Local XML config** — sparse, on-disk, only non-default values, with
   each option's description and default in comments.
2. **Remote JSON envelope** — schema + defaults + current values, consumed by
   the Quasar control plane.
3. **Web UI layout** — Quasar renders the editor from the schema; the plugin
   never ships any UI code.

You only write a `PluginConfig`-derived class with attribute-decorated
properties. Everything else (validation hints, UI tree, change notifications,
storage) is derived from those attributes by reflection.

The library also lets a plugin declare **server-side chat commands**
(`!prefix cmd args`) with attribute-decorated methods — no parsing or
dispatch boilerplate. [Commands.md](Commands.md) also covers
[localized commands](Commands.md#localized-commands) and looking up the
client language through `PlayerLanguages`.

The library also exposes **mission-screen popups** through `MissionScreens`, so
server-side plugins can show longer client UI text through the companion
`MagnetarMod` world mod. See [MissionScreens.md](MissionScreens.md).

The library also gives a plugin a single **`Logger`** that writes to the game
log when running standalone and to structured JSON when managed by Quasar —
the plugin logs the same way in both. See [Logging.md](Logging.md).

The library also exposes a **`PathResolver`** facade so file-handling code
resolves paths case-insensitively on Linux and stays a cheap no-op on Windows —
the plugin writes one code path that works on both. See [Paths.md](Paths.md).

The library also exposes a **`ServerControl`** facade so a plugin can drive the
dedicated server's lifecycle — save the world, reload the dedicated config, and
quit or restart the process — through static calls, and a `Terminating` event so
a plugin can react to an admin-driven shutdown or restart before the process
goes down. See [ServerControl.md](ServerControl.md).

The library also lets a plugin **publish runtime statistics** — counters, gauges
and discrete values declared on a plain annotated class — as self-describing
snapshots that a consumer (such as the Quasar Agent) can collect, roll up and
chart without knowing the plugin's types. See [Stats.md](Stats.md).

Cluster infrastructure plugins can share the authenticated Gateway data link
through the single-provider `PluginSdk.Clustering` contract. See
[Clustering.md](Clustering.md).

The same cluster boundary routes plugin and in-game shutdown/restart requests
through one typed, correlated lifecycle request/ack provider. See
[Clustering.md](Clustering.md).

When Magnetar compiles a plugin it defines a **platform preprocessor symbol**
(`PLATFORM_WINDOWS` or `PLATFORM_LINUX`) for the OS the server runs on, so a
plugin can pick platform-specific code paths and know which SDK behaviour to
expect. See [Platform.md](Platform.md).

## Third-party interfaces

For the plugin exception, use the `PluginSdk` types and members this handbook
documents for plugins to call or implement. These include
[`PluginCluster.ForPlugin` and the shared-state API](SharedState.md#consumer-api)
and [`RegisterGridHandover` and `IPluginGridHandover`](GridHandover.md).

The [shipped API list](../../PluginSdk/PublicAPI.Shipped.txt) and
[unshipped API list](../../PluginSdk/PublicAPI.Unshipped.txt) give the signatures
for this revision. This handbook identifies which members plugins can use.

## When to read what

| Document | When you need it |
|---|---|
| [Config.md](Config.md) | Writing the config class itself — base class contract, property pattern, change notification (incl. the list/dict/struct in-place mutation pitfall). |
| [Discovery.md](Discovery.md) | Making the config visible to Quasar — the public `PluginConfig`-typed property your `IPlugin` class must expose, and the pitfalls that leave it unregistered. |
| [Options.md](Options.md) | Picking the right attribute for a value (bool, ranges, strings, lists, dicts, structs), and `[Lookup]` + `ConfigLookups` for a live search box on string values. |
| [Layout.md](Layout.md) | Grouping options into tabs, sections and columns for the Web UI. |
| [Storage.md](Storage.md) | Loading and saving — XML on disk, JSON over the wire. |
| [Mutation.md](Mutation.md) | **Critical reading** before editing a list, dictionary or struct option at runtime — why in-place mutations need `NotifyChanged`. |
| [Example.md](Example.md) | Complete annotated config class to copy-paste from. |
| [Commands.md](Commands.md) | Adding server chat commands (`!prefix cmd`) with `[CommandRoot]` / `[Command]` modules. |
| [MissionScreens.md](MissionScreens.md) | Showing client mission-screen popups from server-side plugins through the bundled `MagnetarMod` receiver. |
| [Logging.md](Logging.md) | Logging through one environment-agnostic `Logger` — game log when standalone, JSON when managed by Quasar. |
| [Paths.md](Paths.md) | Resolving filesystem paths case-insensitively via `PathResolver` so file handling works on both Windows and Linux. |
| [ServerControl.md](ServerControl.md) | Driving the server lifecycle — save, reload config, quit, restart — via the static `ServerControl` facade, and reacting to admin shutdown/restart via its `Terminating` event. |
| [Stats.md](Stats.md) | Publishing self-describing telemetry — counters / gauges / discrete values on an annotated POCO — for the Quasar Agent or another plugin to collect, roll up and chart. |
| [Clustering.md](Clustering.md) | Wiring the transport-owned Gateway node link to the cluster runtime through a single process-local provider. |
| [Platform.md](Platform.md) | Using the `PLATFORM_WINDOWS` / `PLATFORM_LINUX` compile symbols Magnetar defines to branch on the OS the server runs on. |

See also [SharedState.md](SharedState.md) for opt-in durable records, ownership fences,
and bounded requests in standalone and cluster mode.
[SharedDirectory.md](SharedDirectory.md) gives each plugin a folder shared by every process of
the server - local on a plain server, cluster-wide on every node and the World Authority.
[SharedStore.md](SharedStore.md) is the same data behind an asynchronous API of records and blobs, for
plugins that must also work on cluster hosts without a common filesystem.
[Broadcast.md](Broadcast.md) sends one message to a plugin's topic handler on every node and the
World Authority - delivered once, locally, on a plain server.
[ClusterViews.md](ClusterViews.md) lists online players and their positions cluster-wide, says
whether this process may change an entity (`LocateEntity`), and which partition covers a point in
space (`LocatePointAsync`).
[GridHandover.md](GridHandover.md) tells a plugin when a grid moves between cluster nodes and carries
a per-grid state blob across the move.
[OfflineBlockers.md](OfflineBlockers.md) keeps a partition online while the plugin has work there
with no player near.
[ClusterClock.md](ClusterClock.md) gives the cluster-wide game time and a never-stepping clock that
compares across nodes.
[ClusterEvents.md](ClusterEvents.md) raises node up/down, World Authority change and partition
acquired/lost events, and lists the live nodes.
[GlobalCommands.md](GlobalCommands.md) runs a plugin command on the World Authority exactly once per
operation id, from any node, and tells when its outcome is in a global save.

## Minimal example

```csharp
using PluginSdk.Config;

public class MyPluginConfig : PluginConfig
{
    [BoolOption("Enable the feature")]
    public bool Enabled { get; set => SetField(ref field, value); } = true;

    [IntOption(1, 240, "Ticks per second")]
    public int TickRate { get; set => SetField(ref field, value); } = 60;
}
```

That is enough for Quasar to render a usable editor with a checkbox and a
bounded integer field, and for `ConfigStorage` to round-trip the values.

One more step is required before Quasar can *find* this config at runtime: your
`IPlugin` class must expose the instance through a public `PluginConfig`-typed
property. Declaring the class alone leaves it unregistered. See
[Discovery.md](Discovery.md).

## What PluginSdk does *not* do

- It does not load, save, or watch files on its own — the plugin host calls
  `ConfigStorage.SaveXml` / `LoadXml` at appropriate moments.
- It does not push changes to Quasar — the host transports the JSON envelope.
  The host (Quasar agent) discovers the config by reflecting over your `IPlugin`
  class for a public `PluginConfig`-typed property; PluginSdk provides no
  registration call. See [Discovery.md](Discovery.md).
- It does not render UI. The schema is metadata; the UI lives elsewhere.
- It does not expose a fluent builder or runtime registration API.
  Configuration is declared statically with attributes; reflection at
  `ConfigSchema.Build(typeof(MyPluginConfig))` produces the schema.
