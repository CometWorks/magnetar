using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using PluginSdk.Config;
using Pulsar.Shared;
using Pulsar.Shared.Assets;
using Pulsar.Shared.Config;
using Pulsar.Shared.Data;
using VRage.Plugins;

namespace Magnetar.Legacy.Preparation;

/// <summary>One-shot compiler/exporter. Never constructs plugins or invokes preload hooks.</summary>
internal static class ManagedPreparation
{
    internal static void Export(string output, string[] corePlugins)
    {
#if NETFRAMEWORK
        throw new PlatformNotSupportedException(
            "Managed preparation requires MagnetarInterim on Linux."
        );
#else
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException(
                "Managed preparation currently targets Linux/CoreCLR."
            );
        if (
            ManagedPluginConfiguration.Required
            || PluginSdk.Clustering.PluginCluster.IsClusterProcess
        )
            throw new InvalidOperationException(
                "Run preparation outside a managed cluster process."
            );
        var manager = ConfigManager.Instance;
        var selected = new SortedDictionary<string, PluginData>(StringComparer.Ordinal);
        foreach (
            string id in manager
                .Profiles.Current.GetPluginIDs()
                .Concat(corePlugins)
                .Concat(new[] { "direct-transport" })
        )
            Add(id);
        void Add(string id)
        {
            SafeName(id);
            if (selected.ContainsKey(id))
                return;
            if (!manager.List.TryGetPlugin(id, out var data))
                throw new InvalidDataException("Selected plugin is unavailable: " + id);
            if (data is ModPlugin)
                throw new InvalidDataException(
                    "Managed preparation does not export Workshop mods: " + id
                );
            if (id is "cluster-node" or "cluster-wa")
                throw new InvalidDataException(
                    "Cluster role plugins belong to the cluster runtime package: " + id
                );
            CheckLocal(data, manager.Profiles.Current, corePlugins, LocalRoot(manager));
            selected.Add(id, data);
            foreach (string dependency in data.DependencyIds ?? [])
                Add(dependency);
        }

        var loaded =
            new List<(PluginData Data, Assembly Assembly, GitHubPlugin Metadata, string Pinned)>();
        foreach (var data in selected.Values)
        {
            GitHubPlugin metadata = ReadMetadata(
                data,
                manager.Profiles.Current,
                LocalRoot(manager),
                out string pinned
            );
            if (!data.TryLoadAssembly(out var assembly))
                throw new InvalidDataException("Failed to prepare plugin: " + data.Id);
            // The checkout may have moved while the build read it.
            if (
                data is LocalFolderPlugin folder
                && DevFolderProvenance.CleanHead(Name(data), folder.Folder) != metadata.Commit
            )
                throw new InvalidDataException(
                    "Dev folder "
                        + Name(data)
                        + " moved off commit "
                        + metadata.Commit
                        + " during preparation."
                );
            if (loaded.Any(item => item.Assembly == assembly))
                throw new InvalidDataException("Ambiguous assembly ownership: " + data.Id);
            loaded.Add((data, assembly, metadata, pinned));
        }
        foreach (var item in loaded.Where(item => item.Data is LocalPlugin))
            if (
                loaded.Any(other =>
                    other.Data.Id != item.Data.Id
                    && Path.GetDirectoryName(other.Assembly.Location)
                        == Path.GetDirectoryName(item.Assembly.Location)
                )
            )
                throw new InvalidDataException(
                    "Local plugins require separate bundle directories: " + item.Data.Id
                );
        string outputParent = Path.GetDirectoryName(output);
        foreach (
            string source in loaded
                .Select(item => Path.GetDirectoryName(item.Assembly.Location))
                .Concat(
                    loaded
                        .SelectMany(item => item.Data.GetNamedAssets().Values)
                        .Where(Directory.Exists)
                )
        )
        {
            string fullSource = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
            if (
                outputParent == fullSource
                || outputParent.StartsWith(
                    fullSource + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal
                )
            )
                throw new InvalidDataException(
                    "Preparation output must be outside plugin and asset source directories."
                );
        }

        // Publish only after every file, schema and default was captured successfully.
        string staging = output + ".preparing-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, "CommonPlugins"));
            var configurations = new SortedDictionary<string, object>(StringComparer.Ordinal);
            var provenance = new List<object>();
            foreach (var (data, assembly, metadata, pinned) in loaded)
            {
                Type[] types = assembly.GetTypes();
                Type[] plugins = types
                    .Where(type =>
                        !type.IsAbstract
                        && !type.IsInterface
                        && typeof(IPlugin).IsAssignableFrom(type)
                    )
                    .ToArray();
                if (plugins.Length > 1)
                    throw new InvalidDataException("Ambiguous IPlugin entry points: " + data.Id);
                var defaults = ConfigurationDefaults.Export(types, plugins);
                configurations.Add(
                    data.Id,
                    defaults.Count == 1
                        ? (object)
                            new
                            {
                                configType = defaults.First().Key,
                                configuration = Parse(defaults.First().Value),
                            }
                        : new
                        {
                            configurations = defaults
                                .Select(pair => new
                                {
                                    configType = pair.Key,
                                    configuration = Parse(pair.Value),
                                })
                                .ToArray(),
                        }
                );

                bool transport = data.Id == "direct-transport";
                string name = transport ? "DirectTransport" : data.Id;
                string bundle = Path.Combine(
                    staging,
                    transport ? "DirectTransport" : "CommonPlugins/" + name
                );
                string bin = Path.GetDirectoryName(assembly.Location);
                Directory.CreateDirectory(bundle);
                CopyTree(bin, bundle, assembly.Location);
                CopyFile(assembly.Location, Path.Combine(bundle, name + ".dll"));
                // Nodes run the exported copy, so it must still be the pinned build.
                if (pinned != null)
                {
                    PrebuiltProvenance.Check(data.Id, Path.Combine(bundle, name + ".dll"), pinned);
                    Console.WriteLine(
                        "Prebuilt plugin " + data.Id + " from " + bin + ": SHA-256 " + pinned
                    );
                }
                // A prebuilt plugin's folder may ship any source-metadata.xml; write the pinned one.
                string sourceMetadata = Path.Combine(bundle, "source-metadata.xml");
                if (pinned != null || !File.Exists(sourceMetadata))
                    WriteMetadata(metadata, pinned, sourceMetadata);
                var assets = new List<PluginAsset>();
                foreach (
                    var asset in data.GetNamedAssets()
                        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                )
                {
                    SafeName(asset.Key);
                    string source = Path.GetFullPath(asset.Value);
                    string relative = Path.GetRelativePath(bin, source);
                    if (
                        relative == ".."
                        || relative.StartsWith("../", StringComparison.Ordinal)
                        || Path.IsPathRooted(relative)
                    )
                    {
                        relative = "Assets/" + asset.Key;
                        string target = Path.Combine(bundle, relative);
                        if (Directory.Exists(source))
                            CopyTree(source, target);
                        else
                            CopyFile(source, target);
                    }
                    assets.Add(
                        new PluginAsset { Name = asset.Key, Path = relative.Replace('\\', '/') }
                    );
                }
                metadata.Assets = assets.ToArray();
                metadata.Runtimes = "CoreCLR";
                metadata.Platforms = "Linux";
                metadata.AlternateVersions = null;
                metadata.NuGetReferences = null;
                WriteMetadata(metadata, pinned, Path.Combine(bundle, name + ".xml"));
                if (transport)
                    File.Copy(
                        Path.Combine(bundle, name + ".xml"),
                        Path.Combine(bundle, name + ".dll.xml"),
                        true
                    );
                provenance.Add(
                    new
                    {
                        id = data.Id,
                        repository = pinned == null ? metadata.RepoId : null,
                        commit = pinned == null ? metadata.Commit : null,
                        source = data switch
                        {
                            LocalPlugin when pinned != null => "prebuilt",
                            LocalPlugin => "local-metadata",
                            LocalFolderPlugin => "dev-folder",
                            _ => "github",
                        },
                        assemblySha256 = pinned ?? Tools.GetFileHash(assembly.Location),
                    }
                );
            }
            var version = manager.GameVersion;
            string gameVersion = checked(
                version.Major * 1000000 + version.Minor * 1000 + version.Build
            ).ToString(CultureInfo.InvariantCulture);
            var files = Directory
                .GetFiles(staging, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToDictionary(
                    path => Path.GetRelativePath(staging, path).Replace('\\', '/'),
                    path => new
                    {
                        sha256 = Tools.GetFileHash(path),
                        bytes = new FileInfo(path).Length,
                    }
                );
            File.WriteAllText(
                Path.Combine(staging, "preparation.json"),
                JsonSerializer.Serialize(
                    new
                    {
                        schemaVersion = 1,
                        gameVersion,
                        pluginSdkSha256 = Tools.GetFileHash(typeof(PluginConfig).Assembly.Location),
                        magnetarVersion = Assembly
                            .GetExecutingAssembly()
                            .GetName()
                            .Version.ToString(),
                        runtimeIdentifier = Tools.RuntimeIdentifier,
                        pluginConfigurations = configurations,
                        plugins = provenance,
                        files,
                    },
                    new JsonSerializerOptions { WriteIndented = true }
                )
            );
            Directory.Move(staging, output);
            Console.WriteLine("Managed preparation exported: " + output);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, true);
        }
#endif
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string LocalRoot(ConfigManager manager) =>
        Path.Combine(manager.PulsarDir, "Local");

    /// <summary>
    /// Refuses a local DLL that stands in for a plugin the profile doesn't select as local, or whose
    /// folder would carry other plugins to every host. Runs before any plugin assembly loads.
    /// </summary>
    internal static void CheckLocal(
        PluginData data,
        Profile profile,
        string[] corePlugins,
        string localRoot
    )
    {
        if (data is not LocalPlugin local)
            return;
        // Pulsar prefers a local plugin over any other with its ID.
        if (
            !profile.Local.Contains(data.Id)
            || profile.GitHub.Any(config => config.Id == data.Id)
            || profile.DevFolder.Any(config => config.Id == data.Id)
            || corePlugins.Contains(data.Id)
            || data.Id == "direct-transport"
        )
            throw new InvalidDataException(
                "Local plugin "
                    + data.Id
                    + " at "
                    + local.Dll
                    + " would replace another plugin. Export a local plugin only when its ID is in the profile's Local list and is no core, hub or dev folder plugin; otherwise remove the DLL."
            );
        string folder = Path.GetDirectoryName(Path.GetFullPath(local.Dll));
        if (!Tools.PathsEqual(Path.GetDirectoryName(folder), localRoot))
            throw new InvalidDataException(
                "Local plugin " + data.Id + " needs its own folder directly in Local: " + local.Dll
            );
        // Pulsar finds plugins in nested folders too, so a nested one would load on every host.
        string nested = Directory
            .EnumerateDirectories(folder, "*", SearchOption.AllDirectories)
            .FirstOrDefault(directory =>
                Tools.IsManagedDll(Path.Combine(directory, "plugin.dll"))
                || Tools.IsManagedDll(Path.Combine(directory, Path.GetFileName(directory) + ".dll"))
            );
        if (nested != null)
            throw new InvalidDataException(
                "Local plugin " + data.Id + " holds another plugin in a nested folder: " + nested
            );
    }

    /// <summary>Writes loader metadata; a pinned plugin's carries the pin and no source claims.</summary>
    internal static void WriteMetadata(GitHubPlugin metadata, string pinned, string path)
    {
        if (pinned == null)
        {
            using var file = File.Create(path);
            new XmlSerializer(typeof(PluginData)).Serialize(file, metadata);
            return;
        }
        // Pulsar writes a RepoId even when the manifest has none: it falls back to the ID.
        var document = new XDocument();
        using (var writer = document.CreateWriter())
            new XmlSerializer(typeof(PluginData)).Serialize(writer, metadata);
        document.Root.Elements().Where(e => e.Name == "RepoId" || e.Name == "Commit").Remove();
        document.Root.Add(new XElement(PrebuiltProvenance.Element, pinned));
        document.Save(path);
    }

    internal static GitHubPlugin ReadMetadata(
        PluginData data,
        Profile profile,
        string localRoot,
        out string pinned
    )
    {
        GitHubPlugin metadata;
        pinned = null;
        if (data is GitHubPlugin remote)
        {
            metadata = Tools.DeepCopy(remote);
            if (
                profile.GetData(data.Id) is GitHubPluginConfig settings
                && !string.IsNullOrWhiteSpace(settings.SelectedVersion)
            )
            {
                var alternate =
                    remote.AlternateVersions?.SingleOrDefault(version =>
                        version.Name.Equals(
                            settings.SelectedVersion,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    ?? throw new InvalidDataException(
                        "Unknown selected plugin version: " + data.Id
                    );
                metadata.RepoId = alternate.Repo ?? remote.RepoId;
                metadata.Commit = alternate.Commit ?? remote.Commit;
            }
        }
        else if (data is LocalPlugin local)
        {
            string path = Path.ChangeExtension(local.Dll, ".xml");
            if (!File.Exists(path))
                path = local.Dll + ".xml";
            // RefuseLink reads the file's attributes; a missing file must name the plugin and where
            // its metadata was expected, not crash.
            if (!File.Exists(path))
                throw new InvalidDataException(
                    "Local plugin needs GitHubPlugin provenance metadata: "
                        + data.Id
                        + " (no metadata file at "
                        + Path.ChangeExtension(local.Dll, ".xml")
                        + " or "
                        + path
                        + ")"
                );
            metadata = ReadGitHubPlugin(
                path,
                "Local plugin needs GitHubPlugin provenance metadata: " + data.Id
            );
            // A prebuilt plugin pins its assembly bytes instead of a source repository and commit.
            RefuseLink(local.Dll);
            pinned = PrebuiltProvenance.Verify(data.Id, path, local.Dll, localRoot);
            if (pinned != null)
            {
                if (metadata.Id != data.Id)
                    throw new InvalidDataException(
                        "Prebuilt plugin provenance requires its exact ID: " + data.Id
                    );
                return metadata;
            }
        }
        else if (data is LocalFolderPlugin folder)
        {
            // Same lookup as PluginList.AddLocalPlugin: the last enabled source for the folder wins.
            string file = ConfigManager
                .Instance.Sources.LocalPluginSources.LastOrDefault(source =>
                    source.Enabled
                    && source.Folder != null
                    && Path.GetFullPath(source.Folder) == folder.Folder
                )
                ?.File;
            string path =
                file == null ? null
                : Path.IsPathRooted(file) ? file
                : Path.Combine(folder.Folder, file);
            if (path == null || !File.Exists(path))
                throw new InvalidDataException(
                    "Dev folder needs a GitHubPlugin manifest with its RepoId: "
                        + Name(data)
                        + " (no manifest file"
                        + (path == null ? " in its source" : " at " + path)
                        + ")"
                );
            metadata = ReadGitHubPlugin(
                path,
                "Dev folder needs a GitHubPlugin manifest with its RepoId: " + Name(data)
            );
            metadata.Commit = DevFolderProvenance.CleanHead(Name(data), folder.Folder);
        }
        else
            throw new InvalidDataException(
                "Managed preparation requires pinned GitHub source, a metadata-backed local binary or a clean dev folder: "
                    + data.Id
            );
        if (
            metadata.Id != data.Id
            || metadata.Commit?.Length != 40
            || !metadata.Commit.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(metadata.RepoId)
            || metadata.RepoId.Split('/').Length != 2
        )
            throw new InvalidDataException(
                "Plugin provenance requires its exact ID, repository and 40-character commit: "
                    + data.Id
            );
        return metadata;
    }

    private static string Name(PluginData data) =>
        string.IsNullOrEmpty(data.FriendlyName) || data.FriendlyName == data.Id
            ? data.Id
            : data.FriendlyName + " (" + data.Id + ")";

    private static GitHubPlugin ReadGitHubPlugin(string path, string error)
    {
        RefuseLink(path);
        using var reader = XmlReader.Create(
            path,
            new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024,
            }
        );
        return new XmlSerializer(typeof(PluginData)).Deserialize(reader) as GitHubPlugin
            ?? throw new InvalidDataException(
                error + " (" + path + " does not describe a GitHubPlugin)"
            );
    }

    private static void SafeName(string name)
    {
        if (
            string.IsNullOrWhiteSpace(name)
            || name == "."
            || name == ".."
            || name.Any(character =>
                !(
                    character
                    is >= 'A'
                        and <= 'Z'
                        or >= 'a'
                        and <= 'z'
                        or >= '0'
                        and <= '9'
                        or '-'
                        or '_'
                        or '.'
                )
            )
        )
            throw new InvalidDataException("Unsafe plugin or asset name: " + name);
    }

    private static void RefuseLink(string path)
    {
        for (
            string current = Path.GetFullPath(path);
            current != null;
            current = Path.GetDirectoryName(current)
        )
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(
                    "Preparation does not follow symbolic links: " + current
                );
    }

    private static void CopyTree(string source, string destination, string skip = null)
    {
        RefuseLink(source);
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            if (file != skip)
                CopyFile(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (string directory in Directory.GetDirectories(source))
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)), skip);
    }

    private static void CopyFile(string source, string destination)
    {
        RefuseLink(source);
        Directory.CreateDirectory(Path.GetDirectoryName(destination));
        File.Copy(source, destination, false);
    }
}
