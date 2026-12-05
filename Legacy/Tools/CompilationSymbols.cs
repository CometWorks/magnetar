using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using PluginSdk.Storage;
using Pulsar.Shared;

namespace Magnetar.Legacy;

/// <summary>
/// Magnetar's counterpart of <see cref="Tools.GetCompilationSymbols"/>.
///
/// Pulsar yields PULSAR as its last trusted symbol to mark the loader that
/// compiled the code. Magnetar replaces it with MAGNETAR: the two are
/// mutually exclusive loader identities, not a hierarchy, so code compiled
/// here must never see PULSAR. Plugins rely on that to tell the dedicated
/// server apart from the game client — the dotnet-compat and linux-compat
/// repositories share one Shared/ tree between their client and server
/// plugins and select between them with #if MAGNETAR, down to the namespace
/// their rewriter lives in and the set of game assemblies they publicize.
///
/// The platform and runtime symbols upstream yields (NETCOREAPP, NETFRAMEWORK,
/// LINUX) are passed through unchanged, so a submodule bump that adds one is
/// picked up automatically.
///
/// The symbol is trusted-only, like PULSAR upstream: mod and in-game script
/// compilation (trusted: false) must not be able to branch on it.
///
/// Plugins are compiled from source on the server that loads them, so a plugin
/// that names a PluginSdk type an older Magnetar lacks does not compile there
/// and is skipped. The PLUGIN_SDK_&lt;major&gt;_&lt;minor&gt; symbols let it
/// keep that code behind #if: one symbol for every minor of the running
/// PluginSdk contract up to its own, so contract 1.2 defines PLUGIN_SDK_1_0,
/// PLUGIN_SDK_1_1 and PLUGIN_SDK_1_2. A Magnetar older than the first one with
/// these symbols defines none of them.
/// </summary>
internal static class CompilationSymbols
{
    private const string PulsarSymbol = "PULSAR";

    /// <summary>
    /// The loader identity symbol. Also added to the game's own script
    /// compiler by Patch_MyScriptManager while client mod scripts load.
    /// </summary>
    public const string MagnetarSymbol = "MAGNETAR";

    public static IEnumerable<string> Get(bool trusted)
    {
        foreach (string symbol in Tools.GetCompilationSymbols(trusted))
            if (symbol != PulsarSymbol)
                yield return symbol;

        if (!trusted)
            yield break;
        yield return MagnetarSymbol;
        foreach (string symbol in SdkContractSymbols(SdkContract))
            yield return symbol;
    }

    /// <summary>The running PluginSdk's contract, major.minor (PluginSdk/Properties/Contract.cs).</summary>
    private static string SdkContract =>
        typeof(PluginStorage)
            .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "PluginSdkContract")
            ?.Value;

    internal static IEnumerable<string> SdkContractSymbols(string contract)
    {
        string[] parts = (contract ?? "").Split('.');
        if (
            parts.Length != 2
            || !int.TryParse(parts[0], out int major)
            || !int.TryParse(parts[1], out int minor)
        )
            yield break;
        for (int n = 0; n <= minor; n++)
            yield return $"PLUGIN_SDK_{major}_{n}";
    }
}
