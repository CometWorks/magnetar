# Preparing a managed deployment

Introduced in **Magnetar 2.4.2.2**, `MagnetarInterim -prepareManaged <directory>` compiles and exports a selected plugin
profile without starting a temporary dedicated server. This command currently targets
Linux/CoreCLR. Use a separate preparation configuration directory; normal source-list
loading, compiler caches and logs are written there.

Consumers must also check that `-help` advertises `-prepareManaged` before invoking
it: older launchers ignore unknown options and may start the dedicated server.
Use the PluginSdk binary shipped in the actual Magnetar release when rebuilding
the cluster runtime package. Managed admission compares its exact SHA-256; matching
SDK source or API versions do not imply identical DLL bytes across builds. Rebuild
the cluster package against that released SDK and refresh its recorded SDK hash
before activating a deployment prepared with the new release.

```sh
./MagnetarInterim.bin -config /srv/preparation/config \
  -ds64 /srv/SpaceEngineers/DedicatedServer64 \
  -profile Managed -prepareManaged /srv/preparation/export
```

The output directory must not exist. The command publishes it atomically after all
plugins export successfully, and exits nonzero on failure. It resolves the selected
profile, its transitive declared dependencies, implicit compatibility plugins, and
`direct-transport`. Missing plugins, unsupported runtime/platforms and failed builds
abort the export. Workshop mods, development source folders with uncommitted changes,
cluster role plugins, and unpinned source references are unsupported. `-daemon`, `-bare`, `-safeMode`,
`-debugCompileAll`, and execution inside a managed cluster process are refused.

### Existing profiles and argument parsing

`-profile <name-or-file>` remains the existing Pulsar profile selector. Preparation
uses that selected profile through `ConfigManager.Instance.Profiles.Current`; when
the option is omitted, it uses `Profiles/Current.xml` under the chosen `-config`
directory. A caller can therefore supply its own profile file or write `Current.xml`
in an isolated configuration directory. No additional profile format is introduced.

A loader profile selects plugin IDs and alternate source versions. It does not
contain the plugins' SDK configuration schemas/defaults or export their compiled
binaries, dependencies and native assets. `-prepareManaged` adds that export step
and exits without starting the server; `-profile` alone still follows normal startup.
The two options work together.

Both Magnetar's server options and Pulsar's shared loader options use the existing
`McMaster.Extensions.CommandLineUtils` library. Magnetar's `ServerArguments` parses
server options once, then forwards shared options to Pulsar's parser. Profile path
values remain literal across both parsers, including paths with spaces or names such
as `/debug`. Dedicated-server arguments still reach the game unchanged.

The assembly resolver is installed before parsing. Invalid server options fail with
exit status 1 before native bootstrap; help, version and preparation also skip native
initialization. The `Legacy` directory contains the shared source for both
MagnetarInterim and MagnetarLegacy.

Preparation uses the existing source compiler, NuGet restore and asset resolver.
It does not invoke Steam initialization, native-library bootstrap, preloader
constructors/hooks, `IPlugin` constructors or `Init`, or the game entry point. Plugin
assemblies are loaded for reflection. Configuration constructors run to obtain SDK
defaults, just as they do during `ConfigStorage.SaveJson`; plugins remain trusted code.
No usage telemetry is sent by the preparation path.

## Export format

The resulting directory contains:

* `CommonPlugins/<id>/<id>.dll`, `<id>.xml`, dependencies and local assets.
* `DirectTransport/DirectTransport.dll`, `DirectTransport.xml`,
  `DirectTransport.dll.xml`, dependencies and local assets.
* `preparation.json`, the machine-readable result below.

Both remote source plugins and metadata-backed local binary plugins must declare a
repository and exact 40-character source commit, unless a local binary plugin is pinned
by its assembly hash instead (prebuilt plugins, below). Alternate profile versions resolve
to their actual repository and commit. Each local plugin must occupy a separate
directory containing its DLL, dependencies and `PluginData`/`GitHubPlugin` XML metadata
next to the DLL. The DLL must be named `plugin.dll` or match its directory name
(for example `Local/quasar-agent/quasar-agent.dll` with `quasar-agent.xml`); the
metadata's ID is the profile's `Local` entry. Local provenance is the supplied metadata's assertion; preparation
does not reconstruct or attest the original local build.

Pulsar prefers a local plugin over a hub plugin with the same ID, and finds local
plugins in nested folders too. Since Magnetar 2.4.3.16, preparation therefore exports a
local plugin only when its ID is in the profile's `Local` list and not in its `GitHub`
or `DevFolder` lists, and is not a core plugin or `direct-transport`. Its folder must
sit directly in `Local/` and must not hold another plugin (a `plugin.dll`, or a DLL
named after its folder) in a nested folder. These checks run before any plugin
assembly loads. A local DLL that fails them is refused, not left out: remove it, or
if it should be exported, list its ID only under `Local`. An ID listed only under
`Local` exports the local DLL even if a hub also lists that ID, as Pulsar loads it on
a single server: Pulsar's plugin list keeps only the local plugin, so preparation
can't see the hub entry.

Since Magnetar 2.4.3.16, a local binary plugin can be exported as a prebuilt plugin
instead: its metadata pins the SHA-256 of its DLL in an `AssemblySha256` element and
needs no repository or commit. This suits plugins whose source is private or not
built by Pulsar, which would otherwise have to name a repository and commit that
nothing checks. The metadata is the same `GitHubPlugin` XML with one more element,
which the loader ignores:

```xml
<?xml version="1.0"?>
<PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin">
  <Id>example</Id>
  <FriendlyName>Example</FriendlyName>
  <AssemblySha256>64 hexadecimal characters</AssemblySha256>
  <Runtimes>CoreCLR</Runtimes>
  <Platforms>Linux</Platforms>
</PluginData>
```

The element appears once, as a child of `PluginData` with no namespace, and holds
the SHA-256 of the plugin's DLL as 64 hexadecimal characters. Case and surrounding
whitespace don't matter; `sha256sum example.dll` prints it. A prebuilt plugin's DLL
must be `Local/<id>/<id>.dll`, and its ID must start and end with a letter or digit.
Its manifest must not also have a `RepoId` or `Commit`. Any local plugin's manifest
with an element whose name contains `sha256` but isn't exactly `AssemblySha256` is
refused as a misspelt pin. Preparation refuses a local plugin's DLL behind a symbolic
link. It hashes a prebuilt DLL before loading it,
refuses the export if the hash differs, and checks the exported copy again. It logs
the plugin's ID, folder and hash.

The pin covers only `<id>.dll`. Other files in its folder are exported as they are,
and `files` records their hashes; a consumer that wants them pinned compares those
hashes with its own list. The pin is also no review of the build: preparation still
runs the pinned build's configuration constructors to capture its defaults, as for
any plugin.

The exported `CommonPlugins/<id>/<id>.xml` and `source-metadata.xml` carry the pin as
`AssemblySha256` in lowercase, and no `RepoId` or `Commit`. `preparation.json`
reports `repository` and `commit` as `null`. A local plugin without `AssemblySha256`
keeps the `local-metadata` rules above, and its export is unchanged.

Since Magnetar 2.4.3.4, a development source folder (a `LocalPlugin` entry in
`Sources/sources.xml` enabled by the profile's `DevFolder` list) is compiled as usual
and pinned to its git checkout. Earlier releases refuse it. The repository holding the folder must be clean: `git status --porcelain`
lists nothing, so no modified, staged or untracked files anywhere in the repository,
not just in the plugin folder. Ignored files don't count. The exported metadata is
the dev folder's manifest (its `<File>`), with `RepoId` taken from the manifest and
`Commit` set to the checkout's HEAD; a `Commit` in the manifest is ignored. The
manifest's `RepoId` is used rather than the `origin` remote, because a remote URL can
be SSH, a mirror or a local path and does not always name a GitHub `owner/repo`.
Preparation does not check that the commit was pushed. A dirty repository fails the
export with an error naming the plugin and up to ten of the changed paths. The
check runs again after the build and fails the export if HEAD moved meanwhile.
Nodes run the exported binary, so the cluster keeps the commit that was HEAD at
preparation time; deploying a newer commit means preparing again.

Binary directories are copied completely, preserving runtime dependencies and native
libraries. Named assets outside that directory are copied under `Assets/<name>`.
`source-metadata.xml` preserves the source manifest, including original asset pins;
an existing local bundle's source manifest is retained. The result also records
`magnetarVersion` and `runtimeIdentifier` for build provenance.
Exported loader metadata uses relative local asset paths and contains no asset download URLs.
Symbolic links and unsafe plugin/asset names are refused. Plugin source caches remain
rebuildable caches; the exported file hashes identify the frozen deployment bytes.

```json
{
  "schemaVersion": 1,
  "gameVersion": "1208015",
  "pluginSdkSha256": "64 hexadecimal characters",
  "pluginConfigurations": {
    "example": {
      "configType": "Example.Configuration",
      "configuration": { "schema": {}, "defaults": {}, "values": {} }
    },
    "without-config": { "configurations": [] }
  },
  "plugins": [
    {
      "id": "example",
      "repository": "owner/repository",
      "commit": "40 hexadecimal characters",
      "source": "github",
      "assemblySha256": "64 hexadecimal characters"
    }
  ],
  "files": {
    "CommonPlugins/example/example.dll": {
      "sha256": "64 hexadecimal characters",
      "bytes": 1234
    }
  }
}
```

`gameVersion` is the dedicated server's numeric build-version value, expressed as a
string. `source` is `github`, `local-metadata`, `dev-folder` or `prebuilt`. A
`prebuilt` plugin has `repository` and `commit` set to `null`; its `assemblySha256`
is the verified pin. `files` hashes every exported bundle
file; it excludes `preparation.json` itself. Consumers must verify hashes and copy the
bundles into their approved immutable package before deployment.

Multiple configuration types use a `configurations` array of objects containing
`configType` and the complete `configuration` envelope. The consumer combines this
map with the frozen assembly hashes and deployment revision to create the canonical
[managed plugin configuration](ManagedPluginConfiguration.md).

## Configuration discovery and limits

For each plugin's single concrete `IPlugin` entry point, preparation inspects public
readable instance properties declared as concrete `PluginConfig` subclasses. It
constructs those configuration types directly and calls the SDK's own `SaveJson`.
It never calls plugin property getters. Multiple properties sharing the same type
produce one envelope. Fresh defaults become initial approved values; existing XML
configuration files are not imported.

Every concrete SDK configuration type declared by the plugin assembly must be exposed
through such a property. Private/static-only configurations, unused configuration
types, abstract/base-typed properties, foreign-assembly configurations and defaults
requiring game initialization produce an explicit error. This deliberately avoids
claiming runtime configuration discovery from a server that never initialized.
Plugins using arbitrary serializers remain outside the SDK configuration guarantee.

Preparation proves compilation and captures default schemas; runtime managed readiness
still verifies actual loaded configuration instances and values. A plugin that changes
its defaults during initialization can therefore fail readiness. Configuration types
loaded dynamically from dependencies also require a separately verified deployment.

Validation: `dotnet test PluginSdkTests/PluginSdkTests.csproj --filter
FullyQualifiedName~PreparationDefaultsTests` covers multiple complete envelopes,
constructor/getter exclusion, ambiguous/private configuration refusal and unavailable
game-dependent defaults. `FullyQualifiedName~DevFolderProvenanceTests` covers the
clean-checkout HEAD pin and the refusal of modified, untracked and non-git folders.
`FullyQualifiedName~PrebuiltProvenanceTests` covers a matching `AssemblySha256`, a
manifest without one, and the refusal of another build, of malformed, repeated,
misspelt or namespaced pins, of a pin beside a `RepoId` or `Commit`, and of a prebuilt
DLL outside `Local/<id>/<id>.dll`. It runs the export's own metadata path through
Pulsar's loader types: the exported metadata carries the pin and no `RepoId` or
`Commit`, and an unpinned plugin's export is byte for byte unchanged. It also covers
the refusal of a local plugin missing from the `Local` list, standing in for a core
or hub plugin, placed directly in `Local/`, or holding a nested plugin.
