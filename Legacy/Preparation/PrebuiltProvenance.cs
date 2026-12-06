using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace Magnetar.Legacy.Preparation;

/// <summary>
/// Pins a prebuilt local plugin to its assembly bytes. Its manifest names the DLL's SHA-256 in an
/// <c>AssemblySha256</c> element, in place of a source repository and commit that nothing checks.
/// </summary>
internal static class PrebuiltProvenance
{
    private const string Element = "AssemblySha256";

    /// <summary>
    /// Returns the SHA-256 that <paramref name="manifest"/> pins, after checking that
    /// <paramref name="dll"/> has it, or null when the manifest pins none.
    /// </summary>
    /// <param name="plugin">Names the plugin in errors.</param>
    internal static string Verify(string plugin, string manifest, string dll)
    {
        XElement[] pins;
        using (
            var reader = XmlReader.Create(
                manifest,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 1024 * 1024,
                }
            )
        )
            pins = XDocument.Load(reader).Root.Elements(Element).ToArray();
        if (pins.Length == 0)
            return null;
        string pinned = pins[0].Value.Trim().ToLowerInvariant();
        if (pins.Length > 1 || pinned.Length != 64 || !pinned.All(Uri.IsHexDigit))
            throw new InvalidDataException(
                "Prebuilt plugin "
                    + plugin
                    + " needs one "
                    + Element
                    + " of 64 hexadecimal characters in "
                    + manifest
            );
        Check(plugin, dll, pinned);
        return pinned;
    }

    /// <summary>Throws unless <paramref name="dll"/> has the SHA-256 <paramref name="pinned"/>.</summary>
    internal static void Check(string plugin, string dll, string pinned)
    {
        string actual;
        using (var sha = SHA256.Create())
        using (var file = File.OpenRead(dll))
            actual = string.Concat(sha.ComputeHash(file).Select(b => b.ToString("x2")));
        if (actual != pinned)
            throw new InvalidDataException(
                "Prebuilt plugin "
                    + plugin
                    + " does not match its manifest: "
                    + dll
                    + " has SHA-256 "
                    + actual
                    + ", but its manifest pins "
                    + pinned
            );
    }
}
