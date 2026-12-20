using PluginSdk.Clustering;
using Xunit;

namespace PluginSdk.Tests
{
    /// <summary>Contract 1.5 (SE-2945): units beside the deprecated partition members.</summary>
    public sealed class PluginUnitContractTests
    {
        [Fact]
        public void An_online_unit_targets_the_unit()
        {
            var target = new PluginPointPlacement
            {
                Coverage = PluginPointCoverage.Online,
                Unit = 42,
                Partition = 42,
            }.Target;
            Assert.Equal(PluginTargetKind.Unit, target.Kind);
            Assert.Equal(42, target.Unit);
        }

        [Fact]
        public void An_online_partition_still_targets_the_partition()
        {
            var target = new PluginPointPlacement
            {
                Coverage = PluginPointCoverage.Online,
                Partition = 7,
            }.Target;
            Assert.Equal(PluginTargetKind.Partition, target.Kind);
            Assert.Equal(7UL, target.Partition);
        }

        [Fact]
        public void Offline_coverage_has_no_target()
        {
            Assert.Null(
                new PluginPointPlacement
                {
                    Coverage = PluginPointCoverage.Offline,
                    Unit = 42,
                }.Target
            );
        }

        [Fact]
        public void New_kinds_keep_the_old_values()
        {
            // Plugins built before 1.5 compiled the old enum values in: they must not move.
            Assert.Equal(2, (int)PluginTargetKind.Partition);
            Assert.Equal(3, (int)PluginTargetKind.Unit);
            Assert.Equal(3, (int)PluginClusterEventKind.PartitionAcquired);
            Assert.Equal(4, (int)PluginClusterEventKind.PartitionLost);
            Assert.Equal(5, (int)PluginClusterEventKind.UnitAcquired);
            Assert.Equal(6, (int)PluginClusterEventKind.UnitLost);
            Assert.Contains(
                "unit=9",
                new PluginClusterEvent
                {
                    Kind = PluginClusterEventKind.UnitAcquired,
                    Unit = 9,
                }.ToString()
            );
            Assert.Empty(new NodeContext().OwnedUnits);
        }
    }
}
