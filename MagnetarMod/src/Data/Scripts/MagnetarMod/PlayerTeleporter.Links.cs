using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Sandbox.ModAPI;
using VRage;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace MagnetarMod
{
    public sealed partial class PlayerTeleporter
    {
        private const ushort LinkCommandChannel = 48734;
        private const long ReadPadLinkMessage = 0x4D47545000000005;
        private const long EditPadLinkMessage = 0x4D47545000000006;
        private const string LinkCommand = "!teleporter";
        private const int PageSize = 10;

        private readonly Dictionary<long, PadSelection> selections = new Dictionary<long, PadSelection>();
        private readonly Dictionary<long, long> lastLinkCommand = new Dictionary<long, long>();
        private readonly HashSet<long> linkEdits = new HashSet<long>();

        private sealed class PadSelection
        {
            public long Source;
            public long[] Targets;
        }

        private static long ManagedTarget(long source, out bool ready)
        {
            long target = 0;
            bool available = true;
            MyAPIGateway.Utilities.SendModMessage(ReadPadLinkMessage,
                new MyTuple<long, Action<long, bool>>(source, (id, current) =>
                {
                    target = id;
                    available = current;
                }));
            ready = available;
            return target;
        }

        private static bool MayManageLinks(IMyPlayer player)
        {
            bool allowed = false;
            MyAPIGateway.Utilities.SendModMessage(EditPadLinkMessage,
                new MyTuple<ulong, Action>(player.SteamUserId, () => allowed = true));
            return allowed;
        }

        private void OnLinkCommandEntered(ulong sender, string text, ref bool sendToOthers)
        {
            if (!sendToOthers || !IsLinkCommand(text))
                return;
            sendToOthers = false;
            if (text.Length > 64)
            {
                MyAPIGateway.Utilities.ShowMessage("Teleporter", "Use !teleporter for command help.");
                return;
            }
            if (MyAPIGateway.Multiplayer.IsServer)
                HandleLinkCommand(MyAPIGateway.Session.Player, text);
            else
                MyAPIGateway.Multiplayer.SendMessageToServer(LinkCommandChannel, Encoding.UTF8.GetBytes(text));
        }

        private static bool IsLinkCommand(string text) =>
            string.Equals(text, LinkCommand, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(LinkCommand + " ", StringComparison.OrdinalIgnoreCase);

        private void ReceiveLinkCommand(ushort channel, byte[] data, ulong sender, bool fromServer)
        {
            bool server = MyAPIGateway.Multiplayer.IsServer;
            if (server == fromServer || data == null || data.Length == 0 || data.Length > (server ? 64 : 4096))
                return;
            MyAPIGateway.Utilities.InvokeOnGameThread(delegate
            {
                if (server)
                    HandleLinkCommand(PlayerFor(sender), Encoding.UTF8.GetString(data));
                else
                    ShowLinkReply(Encoding.UTF8.GetString(data, 1, data.Length - 1), data[0] == 1);
            }, "MagnetarMod.Teleporter.LinkCommand");
        }

        private void HandleLinkCommand(IMyPlayer player, string text)
        {
            if (player == null || !IsLinkCommand(text))
                return;
            long last;
            if (lastLinkCommand.TryGetValue(player.IdentityId, out last) && frame - last < 30)
                return;
            lastLinkCommand[player.IdentityId] = frame;
            if (!MayManageLinks(player))
            {
                LinkReply(player, "Link commands require a cluster administrator and updated cluster plugins.");
                return;
            }
            var args = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int number = 1;
            var verb = args.Length > 1 ? args[1].ToLowerInvariant() : "";
            if (args.Length > 3 || (args.Length == 3 && (!int.TryParse(args[2], out number) || number < 1))
                || (verb != "list" && !(verb == "link" && args.Length == 3) && !(verb == "unlink" && args.Length == 2)))
            {
                LinkReply(player, "Look at a pad. Use !teleporter list [page], !teleporter link <number>, or !teleporter unlink.");
                return;
            }
            if (!routesLoaded)
            {
                LinkReply(player, "Fix the teleporter route file before editing links.");
                return;
            }
            if (verb == "list")
                selections.Remove(player.IdentityId);
            var source = AimedPad(player);
            if (source == null)
            {
                LinkReply(player, "Look directly at a teleporter pad within 12 m.");
                return;
            }
            bool ready;
            long linked = ManagedTarget(source.EntityId, out ready);
            if (!ready)
            {
                LinkReply(player, "Waiting for the cluster's teleporter links. Try again shortly.");
                return;
            }
            if (verb == "unlink")
            {
                if (linked != 0)
                    EditLink(player, source.EntityId, linked, true);
                else
                    LinkReply(player, "This pad has no link created in game.");
                return;
            }
            if (UsesXmlRoute(source.EntityId) || linked != 0)
            {
                var target = linked == 0 ? null : FindPadById(linked);
                LinkReply(player, linked == 0
                    ? "This pad is in TeleporterRoutes.xml. Edit that file to remove its route."
                    : (target == null ? "Linked pad is unavailable." : "Linked to " + Label(target) + ".")
                        + " Use !teleporter unlink to remove the link.");
                return;
            }
            if (verb == "list")
                ListTargets(player, source, number);
            else
                LinkSelectedTarget(player, source, number);
        }

        private static IMyFunctionalBlock AimedPad(IMyPlayer player)
        {
            if (!OnFoot(player))
                return null;
            var head = player.Character.GetHeadMatrix(true);
            var hits = new List<IHitInfo>();
            MyAPIGateway.Physics.CastRay(head.Translation, head.Translation + 12 * head.Forward, hits);
            var hit = hits.OrderBy(h => h.Fraction)
                .FirstOrDefault(h => h.HitEntity != player.Character);
            var grid = hit?.HitEntity?.GetTopMostParent() as IMyCubeGrid;
            if (grid == null)
                return null;
            var cell = grid.WorldToGridInteger(hit.Position - hit.Normal * 0.02f);
            return Pad(grid.GetCubeBlock(cell)?.FatBlock);
        }

        private static IMyFunctionalBlock FindPadById(long id)
        {
            IMyEntity entity;
            MyAPIGateway.Entities.TryGetEntityById(id, out entity);
            return Pad(entity);
        }

        private bool UsesXmlRoute(long id) => routes.ContainsKey(id) || arrivals.Contains(id);

        private bool CanLinkTo(IMyFunctionalBlock source, IMyFunctionalBlock target)
        {
            if (target == null || target.CubeGrid.EntityId == source.CubeGrid.EntityId || UsesXmlRoute(target.EntityId))
                return false;
            bool ready;
            return ManagedTarget(target.EntityId, out ready) == 0 && ready;
        }

        private void ListTargets(IMyPlayer player, IMyFunctionalBlock source, int page)
        {
            var entities = new HashSet<IMyEntity>();
            MyAPIGateway.Entities.GetEntities(entities, entity =>
                entity is IMyCubeGrid && entity.EntityId != source.CubeGrid.EntityId && !entity.MarkedForClose);
            var origin = source.GetPosition();
            var pads = entities.OfType<IMyCubeGrid>()
                .SelectMany(grid => grid.GetFatBlocks<IMyFunctionalBlock>())
                .Where(block => block.BlockDefinition.SubtypeName == Subtype && CanLinkTo(source, Pad(block)))
                .OrderBy(block => Vector3D.DistanceSquared(origin, block.GetPosition()))
                .ThenBy(block => block.EntityId)
                .ToArray();
            if (pads.Length == 0)
            {
                LinkReply(player, "No unlinked pads are loaded on other grids on this node.");
                return;
            }
            int pages = (pads.Length - 1) / PageSize + 1;
            if (page > pages)
            {
                LinkReply(player, "Choose a page from 1 to " + pages + ".");
                return;
            }
            var targets = pads.Skip((page - 1) * PageSize).Take(PageSize).ToArray();
            selections[player.IdentityId] = new PadSelection
            {
                Source = source.EntityId,
                Targets = targets.Select(pad => pad.EntityId).ToArray()
            };
            var list = new StringBuilder("From ").Append(Label(source)).AppendLine().AppendLine();
            for (int i = 0; i < targets.Length; i++)
                list.Append(i + 1).Append(". ").Append(Label(targets[i])).Append(" · ")
                    .Append(Math.Round(Vector3D.Distance(origin, targets[i].GetPosition()))).AppendLine(" m");
            list.AppendLine().AppendLine("Keep looking at the source pad and type !teleporter link <number>.");
            if (pages > 1)
                list.Append("Page ").Append(page).Append(" of ").Append(pages)
                    .Append(". Use !teleporter list <page> to browse.");
            LinkReply(player, list.ToString(), true);
        }

        private void LinkSelectedTarget(IMyPlayer player, IMyFunctionalBlock source, int number)
        {
            PadSelection selection;
            if (!selections.TryGetValue(player.IdentityId, out selection) || selection.Source != source.EntityId
                || number > selection.Targets.Length)
            {
                LinkReply(player, "Use !teleporter list while looking at the source pad, then choose a number from that list.");
                return;
            }
            var target = FindPadById(selection.Targets[number - 1]);
            if (!CanLinkTo(source, target))
            {
                LinkReply(player, "That pad is no longer available. Run !teleporter list again.");
                return;
            }
            EditLink(player, source.EntityId, target.EntityId, false);
        }

        private void EditLink(IMyPlayer player, long source, long target, bool unlink)
        {
            long identity = player.IdentityId;
            if (!linkEdits.Add(identity))
            {
                LinkReply(player, "A link change is already pending.");
                return;
            }
            selections.Remove(identity);
            LinkReply(player, "Saving the teleporter link with the World Authority.");
            MyAPIGateway.Utilities.SendModMessage(EditPadLinkMessage,
                new MyTuple<ulong, long, long, bool, Action<string>>(player.SteamUserId, source, target, unlink, error =>
                {
                    linkEdits.Remove(identity);
                    var current = PlayerFor(player.SteamUserId);
                    if (current != null && current.IdentityId == identity && MayManageLinks(current))
                        LinkReply(current, error ?? (unlink ? "Teleporter link removed." : "Pads linked in both directions."));
                }));
        }

        private static string Label(IMyFunctionalBlock pad) =>
            ShortName(pad.CubeGrid.DisplayName) + " / " + ShortName(pad.CustomName);

        private static string ShortName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "(unnamed)";
            name = name.Replace('\n', ' ').Replace('\r', ' ').Trim();
            return name.Length <= 40 ? name : name.Substring(0, 40);
        }

        private static void LinkReply(IMyPlayer player, string text, bool screen = false)
        {
            if (player == MyAPIGateway.Session.Player)
                ShowLinkReply(text, screen);
            else
            {
                var data = new byte[Encoding.UTF8.GetByteCount(text) + 1];
                data[0] = screen ? (byte)1 : (byte)0;
                Encoding.UTF8.GetBytes(text, 0, text.Length, data, 1);
                MyAPIGateway.Multiplayer.SendMessageTo(LinkCommandChannel, data, player.SteamUserId);
            }
        }

        private static void ShowLinkReply(string text, bool screen)
        {
            if (screen)
                MyAPIGateway.Utilities.ShowMissionScreen("Teleporter links", screenDescription: text);
            else
                MyAPIGateway.Utilities.ShowMessage("Teleporter", text);
        }
    }
}
