using System;
using Sandbox.ModAPI;
using VRage;

namespace PluginSdk
{
    /// <summary>Client-reported game languages for this session. Use only for presentation.</summary>
    public static class PlayerLanguages
    {
        internal static volatile Func<ulong, MyLanguagesEnum?> Lookup;

        /// <summary>Returns null until the client reports a language or after disconnect.</summary>
        public static MyLanguagesEnum? GetBySteamId(ulong steamId) =>
            steamId == 0 ? null : Lookup?.Invoke(steamId);

        /// <summary>Resolves the current identity on the game thread. Unknown identities return null.</summary>
        public static MyLanguagesEnum? GetByIdentityId(long identityId) =>
            identityId == 0 ? null : GetBySteamId(MyAPIGateway.Players?.TryGetSteamId(identityId) ?? 0);
    }
}
