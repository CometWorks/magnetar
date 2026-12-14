using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Xml.Linq;
using System.Xml.Serialization;
using Magnetar.Legacy.Preparation;
using PluginSdk.Config;
using Pulsar.Shared.Config;
using Pulsar.Shared.Data;
using Xunit;

namespace PluginSdkTests;

public sealed class PrebuiltProvenanceTests : IDisposable
{
    // Not the system temp folder: preparation refuses symbolic links anywhere in a path, and on
    // macOS that folder lies behind one.
    private readonly string root = Path.Combine(
        AppContext.BaseDirectory,
        "prebuilt-provenance-" + Guid.NewGuid().ToString("N")
    );
    private readonly string local;
    private readonly string dll;
    private readonly string manifest;
    private readonly string sha256;

    public PrebuiltProvenanceTests()
    {
        local = Path.Combine(root, "Local");
        dll = Plugin("example");
        manifest = Path.ChangeExtension(dll, ".xml");
        sha256 = Hash(dll);
    }

    public void Dispose() => Directory.Delete(root, true);

    // Any real managed assembly will do; Pulsar reads it to find its runtime.
    private string Plugin(string folder, string name = null)
    {
        string path = Path.Combine(local, folder, (name ?? folder) + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.Copy(typeof(PluginConfig).Assembly.Location, path);
        return path;
    }

    private static string Hash(string file)
    {
        using var sha = SHA256.Create();
        return string.Concat(
            sha.ComputeHash(File.ReadAllBytes(file)).Select(b => b.ToString("x2"))
        );
    }

    private void Manifest(string elements, string id = "example", string path = null) =>
        File.WriteAllText(
            path ?? manifest,
            "<?xml version=\"1.0\"?>\n"
                + "<PluginData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"GitHubPlugin\">\n"
                + "  <Id>"
                + id
                + "</Id>\n"
                + elements
                + "</PluginData>\n"
        );

    private string Pin => "  <AssemblySha256>" + sha256 + "</AssemblySha256>\n";

    private static Profile Profile(params string[] local)
    {
        var profile = new Profile("Test");
        profile.Local.UnionWith(local);
        return profile;
    }

    private string Verify() => PrebuiltProvenance.Verify("example", manifest, dll);

    [Fact]
    public void ManifestWithoutPinIsNotPrebuilt()
    {
        Manifest("  <RepoId>owner/repo</RepoId>\n  <Commit>" + new string('a', 40) + "</Commit>\n");

        Assert.Null(Verify());
    }

    [Fact]
    public void MatchingPinIsReturnedInLowerCase()
    {
        Manifest("  <AssemblySha256> " + sha256.ToUpperInvariant() + " </AssemblySha256>\n");

        Assert.Equal(sha256, Verify());
    }

    [Fact]
    public void RefusesAnotherBuild()
    {
        Manifest(Pin);
        File.AppendAllText(dll, "rebuilt");

        var error = Assert.Throws<InvalidDataException>(Verify);
        Assert.Contains("example", error.Message);
        Assert.Contains("pins " + sha256, error.Message);
    }

    [Theory]
    [InlineData("  <AssemblySha256>abc</AssemblySha256>\n")]
    [InlineData("  <AssemblySha256></AssemblySha256>\n")]
    [InlineData(
        "  <AssemblySha256>zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz</AssemblySha256>\n"
    )]
    [InlineData(
        "  <AssemblySha256>"
            + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            + "</AssemblySha256>\n  <AssemblySha256>"
            + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
            + "</AssemblySha256>\n"
    )]
    public void RefusesMalformedPin(string pin)
    {
        Manifest(pin);

        var error = Assert.Throws<InvalidDataException>(Verify);
        Assert.Contains("64 hexadecimal characters", error.Message);
    }

    [Theory]
    [InlineData("assemblysha256")]
    [InlineData("AssemblySHA256")]
    [InlineData("Sha256")]
    public void RefusesMisspeltPin(string element)
    {
        Manifest("  <" + element + ">" + sha256 + "</" + element + ">\n");

        var error = Assert.Throws<InvalidDataException>(Verify);
        Assert.Contains("misspelt", error.Message);
    }

    [Fact]
    public void RefusesPinInANamespace()
    {
        Manifest("  <AssemblySha256 xmlns=\"urn:example\">" + sha256 + "</AssemblySha256>\n");

        var error = Assert.Throws<InvalidDataException>(Verify);
        Assert.Contains("misspelt", error.Message);
    }

    [Theory]
    [InlineData("  <RepoId>owner/repo</RepoId>\n")]
    [InlineData("  <Commit>0123456789abcdef0123456789abcdef01234567</Commit>\n")]
    public void RefusesPinWithSourceClaims(string claim)
    {
        Manifest(Pin + claim);

        var error = Assert.Throws<InvalidDataException>(Verify);
        Assert.Contains("RepoId or Commit", error.Message);
    }

    [Theory]
    [InlineData("example", "other")]
    [InlineData("other", "example")]
    public void RefusesPinOutsideItsOwnFolder(string folder, string name)
    {
        string elsewhere = Plugin(folder, name);
        Manifest(Pin, path: Path.ChangeExtension(elsewhere, ".xml"));

        var error = Assert.Throws<InvalidDataException>(() =>
            PrebuiltProvenance.Verify("example", Path.ChangeExtension(elsewhere, ".xml"), elsewhere)
        );
        Assert.Contains("Local/example/example.dll", error.Message);
    }

    [Fact]
    public void RefusesIdEndingInAPunctuationMark()
    {
        string trailing = Plugin("example-");
        Manifest(
            "  <AssemblySha256>" + Hash(trailing) + "</AssemblySha256>\n",
            "example-",
            Path.ChangeExtension(trailing, ".xml")
        );

        var error = Assert.Throws<InvalidDataException>(() =>
            PrebuiltProvenance.Verify("example-", Path.ChangeExtension(trailing, ".xml"), trailing)
        );
        Assert.Contains("starts and ends with a letter or digit", error.Message);
    }

    // The export path itself: Pulsar's loader reads the manifest, preparation reads and writes
    // the metadata, and the loader reads the exported file again.
    [Fact]
    public void ExportCarriesThePinAndNoSourceClaims()
    {
        Manifest("  <FriendlyName>Example</FriendlyName>\n" + Pin);
        var plugin = new LocalPlugin(dll, local);
        Profile profile = Profile("example");

        ManagedPreparation.CheckLocal(plugin, profile, [], local);
        GitHubPlugin metadata = ManagedPreparation.ReadMetadata(plugin, profile, out string pinned);
        string bundle = Path.Combine(root, "CommonPlugins", "example");
        Directory.CreateDirectory(bundle);
        File.Copy(dll, Path.Combine(bundle, "example.dll"));
        ManagedPreparation.WriteMetadata(metadata, pinned, Path.Combine(bundle, "example.xml"));

        XElement exported = XDocument.Load(Path.Combine(bundle, "example.xml")).Root;
        Assert.Null(exported.Element("RepoId"));
        Assert.Null(exported.Element("Commit"));
        Assert.Equal(sha256, exported.Element("AssemblySha256").Value);
        Assert.Equal("example", new LocalPlugin(Path.Combine(bundle, "example.dll"), root).Id);
    }

    [Fact]
    public void PrebuiltManifestWithAnotherIdSinceLoadingIsRefused()
    {
        Manifest(Pin);
        var plugin = new LocalPlugin(dll, local);
        Manifest(Pin, "other");

        var error = Assert.Throws<InvalidDataException>(() =>
            ManagedPreparation.ReadMetadata(plugin, Profile("example"), out _)
        );
        Assert.Contains("exact ID", error.Message);
    }

    [Fact]
    public void UnpinnedExportIsUnchanged()
    {
        Manifest(
            "  <RepoId>owner/repo</RepoId>\n  <Commit>0123456789abcdef0123456789abcdef01234567</Commit>\n"
        );
        var plugin = new LocalPlugin(dll, local);
        GitHubPlugin metadata = ManagedPreparation.ReadMetadata(
            plugin,
            Profile("example"),
            out string pinned
        );
        string written = Path.Combine(root, "written.xml");
        ManagedPreparation.WriteMetadata(metadata, pinned, written);

        var expected = new MemoryStream();
        new XmlSerializer(typeof(PluginData)).Serialize(expected, metadata);
        Assert.Null(pinned);
        Assert.Equal(expected.ToArray(), File.ReadAllBytes(written));
    }

    [Theory]
    [InlineData("example", false)]
    [InlineData("linux-compat", true)]
    [InlineData("direct-transport", true)]
    public void RefusesLocalPluginStandingInForAnother(string id, bool listed)
    {
        string path = id == "example" ? dll : Plugin(id);
        Manifest(Pin, id, Path.ChangeExtension(path, ".xml"));
        var plugin = new LocalPlugin(path, local);
        Profile profile = listed ? Profile(id) : Profile("other");

        var error = Assert.Throws<InvalidDataException>(() =>
            ManagedPreparation.CheckLocal(plugin, profile, ["linux-compat"], local)
        );
        Assert.Contains("would replace another plugin", error.Message);
    }

    [Fact]
    public void RefusesLocalPluginAlsoSelectedFromAHub()
    {
        Manifest(Pin);
        Profile profile = Profile("example");
        profile.GitHub.Add(new GitHubPluginConfig { Id = "example" });

        var error = Assert.Throws<InvalidDataException>(() =>
            ManagedPreparation.CheckLocal(new LocalPlugin(dll, local), profile, [], local)
        );
        Assert.Contains("would replace another plugin", error.Message);
    }

    [Fact]
    public void RefusesLocalPluginAlsoSelectedAsADevFolder()
    {
        Manifest(Pin);
        Profile profile = Profile("example");
        profile.DevFolder.Add(new LocalFolderConfig { Id = "example" });

        var error = Assert.Throws<InvalidDataException>(() =>
            ManagedPreparation.CheckLocal(new LocalPlugin(dll, local), profile, [], local)
        );
        Assert.Contains("would replace another plugin", error.Message);
    }

    [Fact]
    public void RefusesNestedPluginFolder()
    {
        Manifest(Pin);
        Plugin(Path.Combine("example", "sub"), "sub");

        var error = Assert.Throws<InvalidDataException>(() =>
            ManagedPreparation.CheckLocal(
                new LocalPlugin(dll, local),
                Profile("example"),
                [],
                local
            )
        );
        Assert.Contains("nested folder", error.Message);
    }

    [Fact]
    public void RefusesPluginDirectlyInLocal()
    {
        string loose = Path.Combine(local, "loose.dll");
        File.Copy(dll, loose);

        var error = Assert.Throws<InvalidDataException>(() =>
            ManagedPreparation.CheckLocal(
                new LocalPlugin(loose, local),
                Profile("loose.dll"),
                [],
                local
            )
        );
        Assert.Contains("directly in Local", error.Message);
    }
}
