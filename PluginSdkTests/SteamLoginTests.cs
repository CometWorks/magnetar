using System;
using Magnetar.Legacy;
using Magnetar.Legacy.Arguments;
using Xunit;

namespace PluginSdkTests;

public class SteamLoginTests
{
    private const string Token = "0123456789ABCDEF0123456789ABCDEF";

    [Fact]
    public void ArgumentWinsOverEnvironment()
    {
        Assert.Equal(Token, SteamLogin.ResolveToken(Token, "other", out string source));
        Assert.Equal("-loginToken", source);
        Assert.Equal(Token, SteamLogin.ResolveToken(null, $" {Token} ", out source));
        Assert.Equal(SteamLogin.TokenEnvironmentVariable, source);
        Assert.Null(SteamLogin.ResolveToken("  ", "", out source));
        Assert.Null(source);
    }

    [Fact]
    public void RedactsEveryOccurrence()
    {
        string line = $"MagnetarInterim -loginToken {Token} -path /srv -x={Token}";
        string redacted = SteamLogin.Redact(line, Token);
        Assert.DoesNotContain(Token, redacted);
        Assert.Equal("MagnetarInterim -loginToken <redacted> -path /srv -x=<redacted>", redacted);
        Assert.Equal(line, SteamLogin.Redact(line, null));
    }

    [Fact]
    public void WaitStartOverride()
    {
        Assert.Equal(120000, SteamLogin.EffectiveWaitStart(30000, SteamLogin.DefaultWaitStartMs));
        Assert.Equal(30000, SteamLogin.EffectiveWaitStart(30000, 0));
        Assert.True(SteamLogin.DefaultWaitStartMs > 30000);
    }

    [Fact]
    public void PatchedEngineMethodsExist()
    {
        // Same lookup as Patch_SteamLogin: a Keen rename must fail here, not at server start.
        Type server = Type.GetType("VRage.Steam.MySteamGameServer, VRage.Steam", throwOnError: true);
        Assert.NotNull(server.GetMethod("LogOnAnonymous", Type.EmptyTypes));
        var waitStart = server.GetMethod("WaitStart", [typeof(int)]);
        Assert.NotNull(waitStart);
        Assert.Equal("timeOut", waitStart.GetParameters()[0].Name);
    }

    [Fact]
    public void OptionsDefaultAndParse()
    {
        var defaults = ServerArguments.Parse([]);
        Assert.Null(defaults.LoginToken);
        Assert.Equal(SteamLogin.DefaultWaitStartMs, defaults.SteamWaitStartMs);

        var set = ServerArguments.Parse(["-logintoken", Token, "-steamWaitStartMs=0"]);
        Assert.Equal(Token, set.LoginToken);
        Assert.Equal(0, set.SteamWaitStartMs);
        // Neither the option nor the token reaches Pulsar's parser.
        Assert.DoesNotContain(set.PulsarArguments, arg => arg.Contains(Token));
        Assert.DoesNotContain(
            set.PulsarArguments,
            arg => arg.IndexOf("steamWaitStart", StringComparison.OrdinalIgnoreCase) >= 0
        );

        Assert.Equal(Token, ServerArguments.Parse([$"-loginToken={Token}"]).LoginToken);
        Assert.Throws<ArgumentException>(() => ServerArguments.Parse(["-steamWaitStartMs", "-5"]));
        Assert.Throws<ArgumentException>(() => ServerArguments.Parse(["-loginToken"]));
    }
}
