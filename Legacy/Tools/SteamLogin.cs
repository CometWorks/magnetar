namespace Magnetar.Legacy;

/// <summary>
/// Steam game server login settings: an optional Game Server Login Token
/// (GSLT) used instead of the engine's anonymous login, and the time the
/// server waits for Steam to assign its public IP at startup. Pure helpers,
/// kept apart from the Harmony patch so tests can cover them.
/// </summary>
internal static class SteamLogin
{
    /// <summary>Environment variable holding the GSLT. Keeps it off the command line.</summary>
    public const string TokenEnvironmentVariable = "MAGNETAR_STEAM_LOGIN_TOKEN";

    /// <summary>
    /// The engine waits 30000 ms (MyDedicatedServerBase.StartSteamServer) and
    /// gives up with "Error: No IP assigned", leaving the server without Steam
    /// networking. WaitStart returns as soon as Steam answers, so a longer
    /// limit costs nothing on a healthy start; it only lets a slow Steam login
    /// (a fresh GSLT, Steam backend hiccups) finish instead of failing.
    /// </summary>
    public const int DefaultWaitStartMs = 120000;

    public const string Redacted = "<redacted>";

    /// <summary>
    /// Picks the token: <c>-loginToken</c> wins over the environment variable.
    /// Blank values count as unset. <paramref name="source"/> names where it
    /// came from, for the log (never the value itself).
    /// </summary>
    public static string ResolveToken(string argument, string environment, out string source)
    {
        if (!string.IsNullOrWhiteSpace(argument))
        {
            source = "-loginToken";
            return argument.Trim();
        }
        if (!string.IsNullOrWhiteSpace(environment))
        {
            source = TokenEnvironmentVariable;
            return environment.Trim();
        }
        source = null;
        return null;
    }

    /// <summary>Replaces every occurrence of <paramref name="token"/> in <paramref name="text"/>.</summary>
    public static string Redact(string text, string token)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token))
            return text;
        return text.Replace(token, Redacted);
    }

    /// <summary>The WaitStart timeout to use: the configured one, or the engine's when 0.</summary>
    public static int EffectiveWaitStart(int engineTimeoutMs, int configuredMs) =>
        configuredMs > 0 ? configuredMs : engineTimeoutMs;
}
