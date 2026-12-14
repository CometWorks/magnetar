using System;
using PluginSdk.Commands;
using VRage.Game;
using VRageMath;

namespace Magnetar.Legacy.Commands;

/// <summary>
/// Game-independent decisions behind <see cref="ServerCommandResponder"/>:
/// which client a private reply goes to, and which text colour it gets.
/// Kept free of session state so the unit tests can compile it directly.
/// </summary>
internal static class CommandReplyRouting
{
    /// <summary>
    /// Steam id of the only client allowed to receive a private reply to
    /// <paramref name="caller"/>, or <c>0</c> when there is no such client
    /// (server console, the server's own id, or a caller without a Steam id
    /// and identity). A <c>0</c> result means the reply must not be sent to
    /// any client.
    /// </summary>
    public static ulong ResolvePrivateTarget(
        in CommandCaller caller,
        ulong serverSteamId,
        Func<long, ulong> steamIdOfIdentity
    )
    {
        if (caller.IsConsole)
            return 0;

        ulong steamId = caller.SteamId;
        if (steamId == 0 && caller.IdentityId != 0)
            steamId = steamIdOfIdentity(caller.IdentityId);

        return steamId == serverSteamId ? 0 : steamId;
    }

    /// <summary>
    /// Message text colour for a private reply. The explicit
    /// <see cref="CommandReply.Color"/> wins; otherwise the font's colour
    /// (from the game's <c>Fonts.sbc</c> colour masks), or <c>null</c> for
    /// the default white text.
    /// </summary>
    public static Color? TextColor(in CommandReply reply) => reply.Color ?? FontColor(reply.Font);

    /// <summary>The colour mask of a chat font, or <c>null</c> for white and
    /// unknown fonts.</summary>
    public static Color? FontColor(string font) =>
        font switch
        {
            MyFontEnum.Red => new Color(227, 65, 65),
            MyFontEnum.Green => new Color(101, 182, 93),
            MyFontEnum.Blue => new Color(220, 244, 252),
            MyFontEnum.DarkBlue => new Color(94, 115, 127),
            _ => null,
        };
}
