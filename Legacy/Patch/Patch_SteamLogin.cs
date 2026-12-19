using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Magnetar.Legacy.Arguments;
using Sandbox;
using Steamworks;
using VRage.Utils;

namespace Magnetar.Legacy.Patch;

// Steam game server login, as Torch's SteamLoginPatch does it.
// MyDedicatedServerBase.StartSteamServer logs the game server in anonymously,
// then waits a hard-coded 30000 ms for Steam to assign the public IP.
// -loginToken / MAGNETAR_STEAM_LOGIN_TOKEN swaps the anonymous login for a
// GSLT login; -steamWaitStartMs replaces the wait.

[HarmonyPatchCategory("Early")]
[HarmonyPatch]
internal static class Patch_SteamLogOn
{
    public static MethodBase TargetMethod() =>
        AccessTools.Method(SteamGameServerType.Get(), "LogOnAnonymous");

    public static bool Prefix()
    {
        string token = ServerFlags.LoginToken;
        if (token is null)
            return true;
        MyLog.Default?.WriteLineAndConsole(
            $"Magnetar: logging the Steam game server in with a Game Server Login Token (from {ServerFlags.LoginTokenSource})"
        );
        SteamGameServer.LogOn(token);
        return false;
    }
}

[HarmonyPatchCategory("Early")]
[HarmonyPatch]
internal static class Patch_SteamWaitStart
{
    public static MethodBase TargetMethod() =>
        AccessTools.Method(SteamGameServerType.Get(), "WaitStart", [typeof(int)]);

    public static void Prefix(ref int timeOut)
    {
        int effective = SteamLogin.EffectiveWaitStart(timeOut, ServerFlags.SteamWaitStartMs);
        if (effective == timeOut)
            return;
        MyLog.Default?.WriteLineAndConsole(
            $"Magnetar: waiting up to {effective} ms for the Steam game server to start (engine default {timeOut} ms, -steamWaitStartMs)"
        );
        timeOut = effective;
    }
}

// VRage.Steam.MySteamGameServer is internal, so it is looked up by name.
internal static class SteamGameServerType
{
    public static Type Get() =>
        Type.GetType("VRage.Steam.MySteamGameServer, VRage.Steam", throwOnError: true);
}

// The DS writes Environment.CommandLine into its log at startup. Mask the
// GSLT there when it came from -loginToken.
[HarmonyPatchCategory("Early")]
[HarmonyPatch(typeof(MyInitializer), nameof(MyInitializer.InvokeBeforeRun))]
internal static class Patch_RedactCommandLine
{
    private static readonly MethodInfo CommandLineGetter = AccessTools.PropertyGetter(
        typeof(Environment),
        nameof(Environment.CommandLine)
    );

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        foreach (CodeInstruction instruction in code)
        {
            if (instruction.Calls(CommandLineGetter))
                instruction.operand = AccessTools.Method(
                    typeof(Patch_RedactCommandLine),
                    nameof(CommandLine)
                );
            yield return instruction;
        }
    }

    private static string CommandLine() =>
        SteamLogin.Redact(Environment.CommandLine, ServerFlags.LoginToken);
}
