using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Magnetar.Legacy.Preparation;
using Xunit;

namespace PluginSdkTests;

public sealed class PrebuiltProvenanceTests : IDisposable
{
    private readonly string folder = Path.Combine(
        Path.GetTempPath(),
        "prebuilt-provenance-" + Guid.NewGuid().ToString("N")
    );
    private readonly string dll;
    private readonly string manifest;
    private readonly string sha256;

    public PrebuiltProvenanceTests()
    {
        Directory.CreateDirectory(folder);
        dll = Path.Combine(folder, "example.dll");
        manifest = Path.Combine(folder, "example.xml");
        File.WriteAllBytes(dll, [0x4d, 0x5a, 0x90, 0x00]);
        using var sha = SHA256.Create();
        sha256 = string.Concat(
            sha.ComputeHash(File.ReadAllBytes(dll)).Select(b => b.ToString("x2"))
        );
    }

    public void Dispose() => Directory.Delete(folder, true);

    private void Manifest(string elements) =>
        File.WriteAllText(
            manifest,
            "<?xml version=\"1.0\"?>\n"
                + "<PluginData xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"GitHubPlugin\">\n"
                + "  <Id>example</Id>\n"
                + elements
                + "</PluginData>\n"
        );

    [Fact]
    public void ManifestWithoutPinIsNotPrebuilt()
    {
        Manifest("  <RepoId>owner/repo</RepoId>\n  <Commit>" + new string('a', 40) + "</Commit>\n");

        Assert.Null(PrebuiltProvenance.Verify("example", manifest, dll));
    }

    [Fact]
    public void MatchingPinIsReturnedInLowerCase()
    {
        Manifest("  <AssemblySha256> " + sha256.ToUpperInvariant() + " </AssemblySha256>\n");

        Assert.Equal(sha256, PrebuiltProvenance.Verify("example", manifest, dll));
    }

    [Fact]
    public void RefusesAnotherBuild()
    {
        Manifest("  <AssemblySha256>" + sha256 + "</AssemblySha256>\n");
        File.AppendAllText(dll, "rebuilt");

        var error = Assert.Throws<InvalidDataException>(() =>
            PrebuiltProvenance.Verify("example", manifest, dll)
        );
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

        var error = Assert.Throws<InvalidDataException>(() =>
            PrebuiltProvenance.Verify("example", manifest, dll)
        );
        Assert.Contains("64 hexadecimal characters", error.Message);
    }
}
