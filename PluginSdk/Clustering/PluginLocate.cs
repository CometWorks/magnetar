#nullable disable
using System.Threading;
using System.Threading.Tasks;
using VRageMath;

namespace PluginSdk.Clustering
{
    /// <summary>What covers a point in space.</summary>
    public enum PluginPointCoverage
    {
        /// <summary>No answer: the lookup failed (see <see cref="PluginPointPlacement.Code"/>).</summary>
        Unknown,

        /// <summary>No partition is known to cover it: a regular node (not the World Authority) may act there.</summary>
        None,

        /// <summary>An online partition covers it: its owner node simulates the space around the point.</summary>
        Online,

        /// <summary>An offline partition covers it: no node simulates that space now.</summary>
        Offline,
    }

    /// <summary>Which partition covers a point in space, as the cluster last saw its partitions.</summary>
    public sealed class PluginPointPlacement
    {
        /// <summary>Success when the lookup answered, covered or not; otherwise why it could not (Unavailable,
        /// Unsupported, Timeout, Fenced, Capacity, Invalid for a non-finite position or a negative or
        /// non-finite radius), Coverage is Unknown and the rest is empty.</summary>
        public PluginResultCode Code { get; set; }
        public PluginPointCoverage Coverage { get; set; }

        /// <summary>The covering partition; 0 when none covers the point (always 0 on a plain server). A cluster with
        /// units gives a covering unit's id here too.</summary>
        public ulong Partition { get; set; }

        /// <summary>Contract 1.5: the covering unit, 0 when none or when a partition covers the point.</summary>
        public long Unit { get; set; }

        /// <summary>The covering partition's owner node when Online ("standalone" on a plain server), else null.</summary>
        public string Node { get; set; }

        /// <summary>The covering partition as a <see cref="PluginClusterClient.RequestAsync"/> target when Online,
        /// else null.</summary>
        public PluginTarget Target =>
            Coverage != PluginPointCoverage.Online ? null
            : Unit != 0 ? new PluginTarget { Kind = PluginTargetKind.Unit, Unit = Unit }
            : new PluginTarget { Kind = PluginTargetKind.Partition, Partition = Partition };

        public static PluginPointPlacement Failure(PluginResultCode code) =>
            new PluginPointPlacement { Code = code };
    }

    /// <summary>
    /// Optional provider capability: which partition covers a sphere in space, for the calling plugin (by id).
    /// A provider without it answers <see cref="PluginResultCode.Unsupported"/>. The provider defines a
    /// partition's extent, and may ask a remote service (the cluster's partition registry), hence asynchronous.
    /// The position is finite and the radius finite and not negative.
    /// </summary>
    public interface IPluginClusterLocateProvider
    {
        Task<PluginPointPlacement> LocatePointAsync(
            string plugin,
            Vector3D position,
            double radius,
            CancellationToken cancellationToken
        );
    }
}
