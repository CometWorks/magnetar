using PluginSdk;
using Sandbox.Game.Multiplayer;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Game.ModAPI;

namespace Magnetar.Legacy.Integration;

// MySession scans the assembly of each MyPlugins entry, including Magnetar's PluginLoader.
[MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
internal sealed class PlayerLanguageSession : MySessionComponentBase
{
    private IMyMultiplayer multiplayer;
    private MyClientCollection clients;
    private PlayerLanguageReports reports;

    public override void LoadData()
    {
        multiplayer = MyAPIGateway.Multiplayer;
        clients = Sync.Clients;
        if (multiplayer == null || !multiplayer.IsServer || clients == null)
            return;

        reports = new PlayerLanguageReports(clients.HasClient);
        clients.ClientRemoved += reports.Remove;
        multiplayer.RegisterSecureMessageHandler(PlayerLanguageReports.Channel, reports.Receive);
        PlayerLanguages.Lookup = reports.Get;
    }

    protected override void UnloadData()
    {
        if (reports == null)
            return;

        PlayerLanguages.Lookup = null;
        clients.ClientRemoved -= reports.Remove;
        multiplayer.UnregisterSecureMessageHandler(PlayerLanguageReports.Channel, reports.Receive);
        reports = null;
    }
}
