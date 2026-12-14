using System;
using System.Reflection;
using PluginSdk.Commands;
using Pulsar.Shared;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game;
using VRage.GameServices;
using VRage.Network;
using VRageMath;

namespace Magnetar.Legacy.Commands;

/// <summary>
/// Delivers command replies to chat.
///
/// <para>
/// Broadcast replies go to every player through the game's scripted-message
/// API (<c>SendChatMessageColored</c> when the reply has an explicit colour,
/// otherwise <c>SendChatMessage</c> with the font driving the colour).
/// </para>
///
/// <para>
/// Private (non-broadcast) replies are sent only to the caller's client via
/// the per-client <c>MyMultiplayerBase.OnChatMessageReceived_SingleTarget</c>
/// event, the same way vanilla delivers its anti-spam notices. The scripted
/// API is not used for them because its <c>OnScriptedChatMessageReceived</c>
/// event is a broadcast: every client would receive every private reply and
/// only hide the ones not meant for it. A private reply is shown as a
/// <see cref="ChatChannel.GlobalScripted"/> message with the reply's author
/// name. Its message text takes <see cref="CommandReply.Color"/>, or else the
/// font's colour (<see cref="CommandReplyRouting.TextColor"/>); the author
/// label uses the game's own colour for server messages, because this chat
/// event cannot carry a font or author colour. When no client can be resolved
/// (server console, missing Steam id) the reply is written to the log and
/// never sent to anyone else.
/// </para>
///
/// <para>
/// Without a multiplayer session (<c>MyMultiplayer.Static == null</c>) the
/// scripted API only shows the reply locally, so it is used as before.
/// </para>
/// </summary>
public sealed class ServerCommandResponder : ICommandResponder
{
    public static readonly ServerCommandResponder Instance = new();

    // OnChatMessageReceived_SingleTarget is a private [Client] event; the
    // replication layer resolves it by MethodInfo, so a reflected delegate
    // raises the same network event. The getter is cached because the
    // replication layer also caches call sites by the getter object.
    private static readonly Action<ChatMsg> SingleTargetEvent = CreateSingleTargetEvent();
    private static readonly Func<IMyEventOwner, Action<ChatMsg>> SingleTargetGetter = _ => SingleTargetEvent;

    public void Send(in CommandReply reply, in CommandCaller caller)
    {
        if (!reply.HasContent)
            return;

        string author = string.IsNullOrEmpty(reply.Author) ? "Server" : reply.Author;
        string font = string.IsNullOrEmpty(reply.Font) ? MyFontEnum.White : reply.Font;

        if (reply.Broadcast)
        {
            SendScripted(reply, author, 0L, font);
            return;
        }

        if (MyMultiplayer.Static == null)
        {
            SendScripted(reply, author, caller.IdentityId, font);
            return;
        }

        SendPrivate(reply, caller, author);
    }

    private static void SendScripted(in CommandReply reply, string author, long target, string font)
    {
        if (reply.Color.HasValue)
        {
            Color color = reply.Color.Value;
            MyVisualScriptLogicProvider.SendChatMessageColored(reply.Text, color, author, target, font);
        }
        else
        {
            MyVisualScriptLogicProvider.SendChatMessage(reply.Text, author, target, font);
        }
    }

    private static void SendPrivate(in CommandReply reply, in CommandCaller caller, string author)
    {
        ulong steamId = CommandReplyRouting.ResolvePrivateTarget(
            caller,
            Sync.MyId,
            identityId => MySession.Static?.Players.TryGetSteamId(identityId) ?? 0UL
        );

        if (steamId == 0 || SingleTargetEvent == null)
        {
            LogFile.WriteLine($"Command reply to {caller.Name} (not sent to a client): {reply.Text}");
            return;
        }

        var msg = new ChatMsg
        {
            Text = reply.Text,
            Author = Sync.MyId,
            Channel = (byte)ChatChannel.GlobalScripted,
            TargetId = caller.IdentityId,
            CrossChatEnabled = true,
            CustomData = new ChatMessageCustomData
            {
                AuthorName = author,
                TextColor = CommandReplyRouting.TextColor(reply),
            },
        };

        MyMultiplayer.RaiseStaticEvent(SingleTargetGetter, msg, new EndpointId(steamId));
    }

    private static Action<ChatMsg> CreateSingleTargetEvent()
    {
        MethodInfo method = typeof(MyMultiplayerBase).GetMethod(
            "OnChatMessageReceived_SingleTarget",
            BindingFlags.Static | BindingFlags.NonPublic,
            null,
            new[] { typeof(ChatMsg) },
            null
        );

        if (method == null)
        {
            LogFile.Error(
                "MyMultiplayerBase.OnChatMessageReceived_SingleTarget not found; private command replies will only be logged"
            );
            return null;
        }

        return (Action<ChatMsg>)Delegate.CreateDelegate(typeof(Action<ChatMsg>), method);
    }
}
