using System;
using ProtoBuf;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;

namespace MagnetarMod
{
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public sealed class MagnetarModSession : MySessionComponentBase
    {
        private const ushort ChannelId = 48731;
        private const byte ProtocolVersion = 1;
        private const byte ShowMissionScreenPacket = 1;

        private const ushort LanguageChannel = 48735;
        private const byte LanguageVersion = 1;
        private const int LanguageCheckInterval = 300;
        private int ticksUntilLanguageCheck;
        private byte? reportedLanguage;
        private bool registered;

        public override void LoadData()
        {
            if (MyAPIGateway.Multiplayer == null)
                return;

            MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(ChannelId, OnMessage);
            registered = true;
        }

        public override void UpdateAfterSimulation()
        {
            if (ticksUntilLanguageCheck-- > 0)
                return;
            ticksUntilLanguageCheck = LanguageCheckInterval - 1;

            var multiplayer = MyAPIGateway.Multiplayer;
            if (multiplayer == null || multiplayer.IsServer || !multiplayer.MultiplayerActive)
                return;

            var config = MyAPIGateway.Session?.Config;
            if (config == null)
                return;

            byte language = (byte)config.Language;
            if (language == reportedLanguage)
                return;

            var report = new byte[] { LanguageVersion, language };
            if (multiplayer.SendMessageToServer(LanguageChannel, report, true))
                reportedLanguage = language;
        }

        protected override void UnloadData()
        {
            if (!registered || MyAPIGateway.Multiplayer == null)
                return;

            MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(ChannelId, OnMessage);
            registered = false;
        }

        private void OnMessage(ushort handlerId, byte[] data, ulong sender, bool sentFromServer)
        {
            if (!sentFromServer || data == null || data.Length == 0)
                return;

            MissionScreenPacket packet;
            if (!TryDeserialize(data, out packet))
                return;

            if (MyAPIGateway.Utilities == null)
                return;

            MyAPIGateway.Utilities.InvokeOnGameThread(
                delegate
                {
                    if (MyAPIGateway.Utilities == null)
                        return;

                    MyAPIGateway.Utilities.ShowMissionScreen(
                        EmptyToNull(packet.ScreenTitle),
                        EmptyToNull(packet.CurrentObjectivePrefix),
                        EmptyToNull(packet.CurrentObjective),
                        EmptyToNull(packet.ScreenDescription),
                        null,
                        EmptyToNull(packet.OkButtonCaption)
                    );
                },
                "MagnetarMod.ShowMissionScreen"
            );
        }

        private static bool TryDeserialize(byte[] data, out MissionScreenPacket packet)
        {
            packet = null;

            try
            {
                if (MyAPIGateway.Utilities == null)
                    return false;

                packet = MyAPIGateway.Utilities.SerializeFromBinary<MissionScreenPacket>(data);
                return packet != null
                    && packet.ProtocolVersion == ProtocolVersion
                    && packet.PacketType == ShowMissionScreenPacket;
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLine(
                    "[MagnetarMod] Failed to decode mission screen packet: " + e
                );
                return false;
            }
        }

        private static string EmptyToNull(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }

        [ProtoContract]
        public sealed class MissionScreenPacket
        {
            [ProtoMember(1)]
            public byte ProtocolVersion;

            [ProtoMember(2)]
            public byte PacketType;

            [ProtoMember(3)]
            public string ScreenTitle;

            [ProtoMember(4)]
            public string CurrentObjectivePrefix;

            [ProtoMember(5)]
            public string CurrentObjective;

            [ProtoMember(6)]
            public string ScreenDescription;

            [ProtoMember(7)]
            public string OkButtonCaption;
        }
    }
}
