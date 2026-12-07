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
    internal const string Element = "AssemblySha256";

    /// <summary>
    /// Returns the SHA-256 that <paramref name="manifest"/> pins, after checking that
    /// <paramref name="dll"/> has it, or null when the manifest pins none.
    /// </summary>
    /// <param name="plugin">The plugin's ID.</param>
    /// <param name="localRoot">The <c>Local</c> folder; a prebuilt plugin is <c>Local/&lt;id&gt;/&lt;id&gt;.dll</c>.</param>
    internal static string Verify(string plugin, string manifest, string dll, string localRoot)
    {
        XElement root;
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
            root = XDocument.Load(reader).Root;
        // A misspelt pin would otherwise leave the plugin unpinned without a word.
        if (
            root.Elements()
                .Any(element =>
                    element.Name != Element
                    && element.Name.LocalName.IndexOf("sha256", StringComparison.OrdinalIgnoreCase)
                        >= 0
                )
        )
            throw new InvalidDataException(
                "Plugin " + plugin + " has a misspelt " + Element + " element in " + manifest
            );
        XElement[] pins = root.Elements(Element).ToArray();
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
        if (root.Element("RepoId") != null || root.Element("Commit") != null)
            throw new InvalidDataException(
                "Prebuilt plugin "
                    + plugin
                    + " pins its assembly, so its manifest must not also name a RepoId or Commit: "
                    + manifest
            );
        // The ID names the folder, so it starts and ends with a letter or digit.
        if (
            !char.IsLetterOrDigit(plugin[0])
            || !char.IsLetterOrDigit(plugin[plugin.Length - 1])
            || Path.GetFullPath(dll)
                != Path.Combine(Path.GetFullPath(localRoot), plugin, plugin + ".dll")
        )
            throw new InvalidDataException(
                "Prebuilt plugin "
                    + plugin
                    + " must be Local/"
                    + plugin
                    + "/"
                    + plugin
                    + ".dll, with an ID that starts and ends with a letter or digit: "
                    + dll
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
