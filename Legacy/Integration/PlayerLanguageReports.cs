using System;
using System.Collections.Concurrent;
using VRage;

namespace Magnetar.Legacy.Integration;

internal sealed class PlayerLanguageReports
{
    internal const ushort Channel = 48735;
    private const byte Version = 1;
    private readonly ConcurrentDictionary<ulong, MyLanguagesEnum> languages = new();
    private readonly Func<ulong, bool> connected;

    internal PlayerLanguageReports(Func<ulong, bool> connected) => this.connected = connected;

    // Secure callbacks and disconnects run on the game thread. SDK readers may run elsewhere.
    internal void Receive(ushort channel, byte[] data, ulong sender, bool sentFromServer)
    {
        if (channel != Channel || sentFromServer || sender == 0 || data == null
            || data.Length != 2 || data[0] != Version || !connected(sender))
            return;

        var language = (MyLanguagesEnum)data[1];
        if (Enum.IsDefined(typeof(MyLanguagesEnum), language))
            languages[sender] = language;
    }

    internal MyLanguagesEnum? Get(ulong steamId) =>
        languages.TryGetValue(steamId, out var language) ? language : null;

    internal void Remove(ulong steamId) => languages.TryRemove(steamId, out _);
}
