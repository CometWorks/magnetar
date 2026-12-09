using System;
using Magnetar.Legacy.Commands;
using PluginSdk.Commands;
using VRage.Game;
using VRage.Game.ModAPI;
using VRageMath;
using Xunit;

namespace PluginSdkTests;

public sealed class CommandReplyRoutingTests
{
    private const ulong ServerSteamId = 90000000000000001UL;
    private const ulong PlayerSteamId = 76561198000000001UL;

    private static ulong NoLookup(long identityId) =>
        throw new InvalidOperationException("identity lookup not expected");

    [Fact]
    public void PlayerWithSteamIdIsTheOnlyTarget()
    {
        var caller = new CommandCaller(PlayerSteamId, 144L, "Alice", MyPromoteLevel.None);
        Assert.Equal(PlayerSteamId, CommandReplyRouting.ResolvePrivateTarget(caller, ServerSteamId, NoLookup));
    }

    [Fact]
    public void PlayerWithoutIdentityStillGetsTheReply()
    {
        // Before the fix a 0 identity made the scripted reply show on every client.
        var caller = new CommandCaller(PlayerSteamId, 0L, "Alice", MyPromoteLevel.None);
        Assert.Equal(PlayerSteamId, CommandReplyRouting.ResolvePrivateTarget(caller, ServerSteamId, NoLookup));
    }

    [Fact]
    public void MissingSteamIdFallsBackToTheIdentity()
    {
        var caller = new CommandCaller(0UL, 144L, "Alice", MyPromoteLevel.None);
        ulong target = CommandReplyRouting.ResolvePrivateTarget(
            caller,
            ServerSteamId,
            id => id == 144L ? PlayerSteamId : 0UL
        );
        Assert.Equal(PlayerSteamId, target);
    }

    [Fact]
    public void ConsoleCallerHasNoClient()
    {
        var caller = new CommandCaller(PlayerSteamId, 144L, "Console", MyPromoteLevel.Owner, isConsole: true);
        Assert.Equal(0UL, CommandReplyRouting.ResolvePrivateTarget(caller, ServerSteamId, NoLookup));
    }

    [Fact]
    public void ServerOwnIdHasNoClient()
    {
        var caller = new CommandCaller(ServerSteamId, 0L, "Server", MyPromoteLevel.Owner);
        Assert.Equal(0UL, CommandReplyRouting.ResolvePrivateTarget(caller, ServerSteamId, NoLookup));
    }

    [Fact]
    public void CallerWithoutSteamIdOrIdentityHasNoClient()
    {
        var caller = new CommandCaller(0UL, 0L, "Nobody", MyPromoteLevel.None);
        Assert.Equal(0UL, CommandReplyRouting.ResolvePrivateTarget(caller, ServerSteamId, NoLookup));
    }

    [Fact]
    public void UnknownIdentityHasNoClient()
    {
        var caller = new CommandCaller(0UL, 144L, "Alice", MyPromoteLevel.None);
        Assert.Equal(0UL, CommandReplyRouting.ResolvePrivateTarget(caller, ServerSteamId, _ => 0UL));
    }

    [Fact]
    public void ExplicitColourWinsOverFont()
    {
        var color = new Color(1, 2, 3);
        CommandReply reply = CommandReply.Error("x").WithColor(color);
        Assert.Equal(color, CommandReplyRouting.TextColor(reply));
    }

    [Fact]
    public void FontDrivesColourWithoutExplicitColour()
    {
        Assert.Equal(new Color(227, 65, 65), CommandReplyRouting.TextColor(CommandReply.Error("x")));
        Assert.Equal(new Color(220, 244, 252), CommandReplyRouting.TextColor(CommandReply.Info("x")));
    }

    [Theory]
    [InlineData(MyFontEnum.White)]
    [InlineData(null)]
    [InlineData("SomeModFont")]
    public void WhiteAndUnknownFontsKeepDefaultText(string font)
    {
        Assert.Null(CommandReplyRouting.FontColor(font));
    }
}
