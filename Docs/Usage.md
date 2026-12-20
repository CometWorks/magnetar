# Usage

Run the `MagnetarLegacy` or `MagnetarInterim` executable from the install
folder in place of `SpaceEngineersDedicated.exe`. Magnetar resolves the DS
install, applies any preloader patches, loads enabled plugins, then hands off
to the dedicated server's own `Main`. The install folder is wherever you
extracted the bundle (see [Install](Install.md)) or where a build deployed it
(see [Building](Build.md)); Magnetar is portable and the folder can live anywhere.

```sh
# Windows
<install>\MagnetarLegacy.exe
<install>\MagnetarInterim.exe

# Linux
<install>/MagnetarInterim.bin
```

See **[Configuration](Configuration.md)** for the config/install directories, DS
detection, and environment variables.

## Command-line help

Pass `-help` (also `-h` or `--help`) to print the full list of options — Magnetar's
own switches, the plugin-loader switches shared with Pulsar, the telemetry-consent
switches, and the dedicated-server arguments Magnetar passes through — then exit
without starting the server. On Linux the help screen deliberately skips loading
the bundled native libraries, so it prints cleanly without startup noise.

The plugin-loader flags (`-profile`, `-safeMode`, `-bare`, `-hardened`,
`-multiInstance`, `-useHome`, `-lazyPreload`, `-stableLogs`, `-mkCheck`,
`-debug`, `-debugMods`, `-debugCompileAll`) are Pulsar's own flags with
Pulsar's semantics. Magnetar additionally forces the headless defaults
(`-noSplash -noPrompt -lazySteam`) internally.

Magnetar parses its server options with the same command-line library as Pulsar.
Missing option values and invalid consent choices exit with status 1 before native
startup. `-profile <name-or-file>` supports a supplied profile file as well as a saved
profile name; path values are preserved literally. Server options accept `-name`,
`--name` and `/name` spellings and `-name=value` syntax.

The list is deliberately a subset of Pulsar's. Pulsar's parser still accepts
every other Pulsar flag, but the rest reach no live code path on a dedicated
server, so Magnetar does not advertise them:

* `-sources` only unlocks a button in Pulsar's plugin GUI, which a server has
  no way to show.
* `-noUpdate` and `-preRelease` only steer `Updater.TryUpdate`, which Magnetar
  never calls — Magnetar's release archives are not in the layout Pulsar's
  updater expects, so it stays disabled.
* The client-only options (`-seSplash`, `-keepIntro`, `-f12Menu`, `-continue`)
  drive a splash screen, an intro video, a debug menu and a "continue last
  game" button, none of which exist headless.
* `-bin64` is Pulsar's game-directory override; on Magnetar it is read by code
  the server never reaches. Use `-ds64` instead.

Passing any of them is harmless — it is collected and ignored, not rejected.

## Managed preparation

For fresh managed clusters, `-prepareManaged <new-directory>` exports compiled plugin
bundles and SDK configuration defaults without starting the server. See
[Managed preparation](ManagedPreparation.md) for the output contract and supported
configuration patterns.

## GitHub token

Set `PULSAR_GITHUB_TOKEN` to a GitHub personal access token. Pulsar's network
layer reads the variable and sends the token as a `Bearer` header on
`api.github.com` requests only — every hub, plugin and archive fetch goes
through that host. Without a token those calls are anonymous and capped at 60
requests per hour per IP, which a busy or shared-IP host exhausts quickly; with
one the cap is far higher and private repositories become reachable. The token
is never sent to any other host.

There is deliberately no command-line flag: on Linux `/proc/<pid>/cmdline` is
readable by every local user, so a token passed as an argument leaks to anyone
with a shell on the machine, while another user's environment does not.

Magnetar 2.0 had a `-github-token` flag and a `MAGNETAR_GITHUB_TOKEN` variable.
Both are gone. The flag and its value are still stripped from the command line
for one release, with a warning; the token itself has no effect, so GitHub calls
fall back to anonymous until you set `PULSAR_GITHUB_TOKEN`.

## Client companion mod

On standalone servers Magnetar adds the Steam Workshop mod `MagnetarMod` (id `3750200326`)
to the world's mod list. Clients download it with the world like any other mod.
It is the client-side receiver that lets server plugins built on the PluginSdk
open mission-screen popups on players' screens. Pass `-noimplicitmod` to skip
adding it and remove it from the active world mod list for that run.

Managed cluster nodes use the mod list staged with their deployment. Quasar includes
MagnetarMod as a required profile entry and pins its Workshop version for every node.

A standalone server downloads the companion when the world loads, together with the
world's other mods, into the Workshop cache in the `-path` data folder,
`content/244850/3750200326`. That cache is separate from the Steam client's
Workshop folder, and an up-to-date copy is not downloaded again. If the download
fails, the world doesn't load, as with any other world mod. Magnetar 2.4.3.6 and
older downloaded it once more before the world load, into the dedicated server's
install folder, `Content/Workshop`; newer versions don't write there, and that
leftover folder can be deleted.

Magnetar only adds the companion when Space Engineers has registered its Steam
Workshop service. Without that service, Magnetar removes the implicit mod, logs a
warning, and continues loading the server; mission-screen popups remain
unavailable for that run.

The development companion also includes a placeable player teleporter with server-configured, same-world destinations. See the [pad setup and server completion event](../MagnetarMod/README.md#place-and-link-teleporter-pads) for local staging and route configuration.

For standalone Essentials combat regions, the development companion draws a local grid or safe-zone pattern on nearby sphere and box borders. Essentials controls the per-region texture size and the server-wide visibility range (50 km by default). The updated Essentials plugin also provides HUD warnings on servers that omit the companion. See the [combat region boundary protocol](../MagnetarMod/README.md#combat-region-boundaries).

## Old dedicated server logs

Every start writes a new `SpaceEngineersDedicated_<date>.log` into the `-path`
data folder, and the game itself never deletes the old ones. Once the new log is
open, Magnetar deletes the logs older than `-logMaxAgeDays` (default 14), then
the oldest ones until all of them, the current log included, fit in
`-logMaxSizeMB` (default 1024). The current log is never deleted. `0` turns
either limit off. The deleted files are listed in the new log. With
`-stableLogs` the game overwrites one `SpaceEngineersDedicated.log` instead, and
there is nothing to delete.

## Steam login (GSLT) and startup wait

Since Magnetar 2.4.3.17.

By default the dedicated server logs its Steam game server in anonymously. To
log it in with a Steam **Game Server Login Token** (GSLT, created at
<https://steamcommunity.com/dev/managegameservers> for app 244850), set the
`MAGNETAR_STEAM_LOGIN_TOKEN` environment variable, or pass
`-loginToken <gslt>` (the same option as Torch's `-logintoken`). The option wins
when both are set. Prefer the environment variable: a command-line value is
visible to other local users in the process list. The token is never written to
a log: Magnetar logs only where it came from, and masks it as `<redacted>` in the
`Environment.CommandLine` line the server writes at start. The token applies
only to Steam networking; an EOS server never makes this login.

After the login the server waits for Steam to assign its public IP. The engine
gives up after 30 seconds with `Error: No IP assigned` and starts without Steam
networking. Magnetar raises that wait to `-steamWaitStartMs` (default 120000,
two minutes) and logs the new limit. The wait ends as soon as Steam answers, so
a healthy start is not slowed down. `-steamWaitStartMs 0` keeps the engine's 30
seconds.

## Mod plugins

A mod plugin is a Steam Workshop mod enabled as a plugin in the Magnetar profile,
not in the world's mod list. Before the world loads, Magnetar downloads or
updates the enabled mod plugins into the Workshop cache in the `-path` data
folder, `content/244850/<workshop-id>`, and loads them from there. Update
failures are reported as warnings and do not abort startup; a mod plugin that
could not be downloaded is left out for that run.

Magnetar 2.4.3.7 and older looked for mod plugins in the Steam client's Workshop
folder instead, so they loaded only when a Steam client on the same machine
had them.

## Legacy Workshop mods

Some early Space Engineers Workshop mods download as a single `*_legacy.bin`
archive instead of loose files, under the DS Workshop cache selected by `-path`
(`content/244850/<workshop-id>`). The dedicated server loads such a mod straight
from the archive, scripts included. On Linux, LinuxCompat makes the server read
the Windows paths of the scripts inside it.

If Steam fails to download such an item (some Windows servers get
`k_EResultTimeout` for them), Magnetar fetches the archive over HTTPS from
the Steam CDN address that the public Steam Web API lists for the item, saves
it where Steam would have put it, and lets the server load it. Newer Workshop
items have no such address, so their download errors stop the server as before.

## Telemetry and consent

Magnetar can send **anonymous** plugin usage statistics (the list of enabled
plugin IDs, including built-in compatibility plugins) to help prioritize
development. Nothing else is collected — no personal data, no account or Steam ID,
no IP address, no world or server content. Participation is **opt-in** and the
identity is a random anonymous instance ID stored locally (see
[Configuration → instance.id](Configuration.md#telemetry-consent-instanceid)).

On the **first interactive start**, Magnetar asks once (Y/N) and remembers the
answer. When there is no interactive terminal (e.g. running headless or under a
supervisor), telemetry stays **disabled** unless you opt in explicitly. Control it
with these flags:

| Flag | Effect |
| ---- | ------ |
| `-consent accept` | Enable sending anonymous usage statistics and remember the decision. |
| `-consent deny` | Disable sending statistics **for this run only** (does not change the stored decision). |
| `-consent withdraw` | Ask the statistics server to erase this instance's data, delete the local instance ID, record the denial, then exit without starting the server. |

Any other value is a startup error: Magnetar prints the accepted choices and
exits with status 1 rather than guessing which of the three you meant.

`-consent withdraw` is best effort: if the statistics server cannot be reached,
telemetry is still disabled locally.

Magnetar 2.0 spelled these `-consent`, `-noconsent` and `-withdraw-consent`.
The old spellings still work for one release, with a deprecation warning.

## Daemon mode

Pass `-daemon` to detach the process from its parent (typically
[Quasar](https://github.com/viktor-ferenczi/Quasar/releases)) at startup, so the
parent terminating does not take the server down with it.

* **Linux** — this is a `setsid()`: the process leaves the parent's session and
  process group (an explicit `kill -HUP <pid>` still reloads the config). When
  launched as a child it detaches in place, keeping the PID and inherited
  stdout/stderr so a managing parent keeps capturing the log stream until it
  exits. When the process is itself a process-group leader (e.g. a wrapper
  script that `exec`s it), `setsid()` is not permitted in place, so it re-execs
  a detached child and the original exits.
* **Windows** — it detaches from the inherited console. Output to a console
  handle that becomes unavailable is discarded. Working stdout and stderr
  redirections and both the Magnetar and dedicated server file logs continue.

When Magnetar detaches, it also writes `magnetar.pid` (PID + resolved data dir)
in its config dir so tools can find and verify the running instance; it is
removed on clean shutdown.

Do not combine `-daemon` with the dedicated server's `-checkAlive`: one asks the
server to survive its parent, the other to shut down when the parent exits.
Magnetar does not reject the combination, but the result depends on timing and
is not useful.

## Stopping and restarting

`!stop`, `!quit` and `!restart` in chat, SIGTERM and SIGINT on Linux, Ctrl+C
in the console and plugins such as Essentials all stop or restart the server
through the same code. See **[Stopping and restarting](ServerControl.md)** for
what each one does on Linux, on Windows and under Quasar.

## Configuring the server (MagnetarConfig)

**MagnetarConfig** is an optional terminal UI for editing and operating **one**
DS instance without hand-editing XML. Download it separately from
[config-tools releases](https://github.com/CometWorks/config-tools/releases).
When running it outside the Magnetar install folder, specify the launcher,
Magnetar configuration, and DS data directories explicitly:

```sh
# Linux
./MagnetarConfig-linux-x64.bin -magnetar "/path/to/Magnetar/MagnetarInterim.bin" \
  -config "/path/to/Magnetar/Magnetar" -path "/path/to/DS-data"
```

```powershell
# Windows PowerShell
.\MagnetarConfig-win-x64.exe -magnetar "C:\Servers\Magnetar\MagnetarInterim.exe" -config "C:\Servers\Magnetar\Magnetar" -path "C:\Servers\DS-data"
```

The tool is maintained and released in [config-tools](https://github.com/CometWorks/config-tools).
It defaults to **Sandstone**.
**Tools → Theme** also offers Graphite, Sage, Plum and the original Turbo C / Turbo Vision appearance;
the preference is stored locally for the user and shared with PulsarConfig.

It binds to a `(-config, -path)` folder pair — the same pair Magnetar itself
runs with — and edits the DS files in place (atomic writes with `.bak`
backups): the global `SpaceEngineers-Dedicated.cfg`, each world's
`Sandbox_config.sbc` (session settings and mod list) and `LastSession.sbl`
(which world loads next). From the same UI you can create a world by copying a
DS template, delete a world, manage plugins/sources/profiles
(`Profiles/`, `Sources/sources.xml`), start/stop/reload the daemonized server
(status read from `magnetar.pid`), and read the game and Magnetar logs. All
edits **save automatically**.

Key flags: `-path <dir>` (DS data dir) · `-config <dir>` (Magnetar config dir) ·
`-magnetar <file>` (launcher to start/stop) · `-ds64 <dir>` (for world
templates) · `-netdriver` (accepted for compatibility; managed terminal driver is now the default) · `-diag` (print a
headless read-only instance report and exit) · `-help`. Graceful stop and config
reload use SIGTERM/SIGHUP and are **Linux-only**; on Windows the server can only
be force-killed (with a data-loss warning). See the
[Config tool user manual](MagnetarConfig.md) for full usage, and the
[design and implementation notes](MagnetarConfigInternals.md) for internals.

Use **File → Install / update / uninstall** (or `--setup` at startup) for server
package management. Run setup outside the server target on Windows. Updating
the configuration tool is separate: its startup prompt and **Tools → Tool
updates** offer a verified download followed by **Update and close**; reopen
the tool afterwards. `--check-update` / `--self-update` work without selecting
an instance. See the [README](../README.md#tool-updates-and-appearance) for the
update process and [bundled-tool transition](../README.md#moving-from-the-bundled-tool).
