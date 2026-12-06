using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using PluginSdk.Config;
using Xunit;

namespace PluginSdk.Tests
{
    /// <summary>
    /// Tests for <see cref="LookupAttribute"/> in the schema and the
    /// <see cref="ConfigLookups"/> registry the host relays searches to.
    /// </summary>
    public class LookupTests
    {
        public struct Rule
        {
            [StructMember, StructCaption]
            public string Name { get; set; }

            [StructMember("Blocks"), Lookup("blocks")]
            public List<string> Blocks { get; set; }

            [StructMember, Lookup("factions")]
            public string Faction;

            [StructMember]
            public string Note { get; set; }
        }

        public class LookupConfig : PluginConfig
        {
            [StringOption(description: "Block"), Lookup("blocks")]
            public string Block
            {
                get;
                set => SetField(ref field, value);
            } = "";

            [ListOption(description: "Blocks"), Lookup("blocks")]
            public List<string> Blocks
            {
                get;
                set => SetField(ref field, value);
            } = new List<string>();

            [StringOption(description: "Plain")]
            public string Plain
            {
                get;
                set => SetField(ref field, value);
            } = "";

            [ListOption(description: "Rules")]
            public List<Rule> Rules
            {
                get;
                set => SetField(ref field, value);
            } = new List<Rule>();
        }

        public class OtherConfig : PluginConfig { }

#pragma warning disable CS0649
        private struct IntLookup
        {
            [StructMember, Lookup("numbers")]
            public int Bad;
        }
#pragma warning restore CS0649

        private class IntLookupConfig : PluginConfig
        {
            [ListOption]
            public List<IntLookup> Values
            {
                get;
                set => SetField(ref field, value);
            } = new List<IntLookup>();
        }

        private class IntOptionLookupConfig : PluginConfig
        {
            [IntOption, Lookup("numbers")]
            public int Value
            {
                get;
                set => SetField(ref field, value);
            }
        }

        [Fact]
        public void Build_EmitsLookupOnOptionsAndStructMembers()
        {
            var schema = ConfigSchema.Build(typeof(LookupConfig));

            Assert.Equal("blocks", schema.Properties.Single(p => p.Name == "Block").Lookup);
            Assert.Equal("blocks", schema.Properties.Single(p => p.Name == "Blocks").Lookup);
            Assert.Null(schema.Properties.Single(p => p.Name == "Plain").Lookup);

            var members = schema.Structs[nameof(Rule)].Members;
            Assert.Equal("blocks", members.Single(m => m.Name == "Blocks").Lookup);
            Assert.Equal("factions", members.Single(m => m.Name == "Faction").Lookup);
            Assert.Null(members.Single(m => m.Name == "Note").Lookup);
        }

        [Fact]
        public void SaveJson_CarriesLookupInSchemaOnly()
        {
            var json = ConfigStorage.SaveJson(new LookupConfig());
            using var doc = JsonDocument.Parse(json);
            var block = doc
                .RootElement.GetProperty("schema")
                .GetProperty("properties")
                .EnumerateArray()
                .Single(p => p.GetProperty("name").GetString() == "Block");
            Assert.Equal("blocks", block.GetProperty("lookup").GetString());

            // Options without a lookup leave the field out entirely.
            var plain = doc
                .RootElement.GetProperty("schema")
                .GetProperty("properties")
                .EnumerateArray()
                .Single(p => p.GetProperty("name").GetString() == "Plain");
            Assert.False(plain.TryGetProperty("lookup", out _));
        }

        [Fact]
        public void Build_LookupOnNonStringStructMember_Throws()
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                ConfigSchema.Build(typeof(IntLookupConfig))
            );
            Assert.Contains("must be a string or a List<string>", ex.Message);
        }

        [Fact]
        public void Build_LookupOnNonStringOption_Throws()
        {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                ConfigSchema.Build(typeof(IntOptionLookupConfig))
            );
            Assert.Contains("must be a string or a List<string>", ex.Message);
        }

        [Fact]
        public void Query_RunsTheHandlerOfTheConfigTypeAndSource()
        {
            ConfigLookups.Register<LookupConfig>(
                "blocks",
                (query, limit) =>
                    new[] { "LargeBlockArmorBlock", "SmallBlockArmorBlock", "LargeBlockBatteryBlock" }
                        .Where(v => v.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        .Select(v => new LookupItem(v, detail: "CubeBlock"))
            );
            try
            {
                var items = ConfigLookups.Query(typeof(LookupConfig), "BLOCKS", " armor ", 10);
                Assert.Equal(
                    new[] { "LargeBlockArmorBlock", "SmallBlockArmorBlock" },
                    items.Select(i => i.Value)
                );
                Assert.Equal("LargeBlockArmorBlock", items[0].Caption);
                Assert.Equal("CubeBlock", items[0].Detail);

                Assert.Single(ConfigLookups.Query(typeof(LookupConfig), "blocks", "", 1));
                Assert.Throws<KeyNotFoundException>(() =>
                    ConfigLookups.Query(typeof(OtherConfig), "blocks", "", 10)
                );
            }
            finally
            {
                Assert.True(ConfigLookups.Unregister(typeof(LookupConfig), "blocks"));
            }
            Assert.False(ConfigLookups.IsRegistered(typeof(LookupConfig), "blocks"));
        }

        [Fact]
        public void Query_ClampsTheLimitAndSkipsNullItems()
        {
            int asked = 0;
            ConfigLookups.Register<OtherConfig>(
                "many",
                (query, limit) =>
                {
                    asked = limit;
                    return Enumerable
                        .Range(0, 1000)
                        .Select(i => i % 2 == 0 ? null : new LookupItem("v" + i));
                }
            );
            try
            {
                var items = ConfigLookups.Query(typeof(OtherConfig), "many", null, 100000);
                Assert.Equal(ConfigLookups.MaxLimit, asked);
                Assert.Equal(ConfigLookups.MaxLimit, items.Count);
                Assert.All(items, i => Assert.NotNull(i));
            }
            finally
            {
                ConfigLookups.Unregister(typeof(OtherConfig), "many");
            }
        }

        [Fact]
        public void QueryJson_ReturnsItemsWithCamelCaseFields()
        {
            ConfigLookups.Register<OtherConfig>(
                "json",
                (query, limit) => new[] { new LookupItem("Value", "Caption", "Detail") }
            );
            try
            {
                using var doc = JsonDocument.Parse(
                    ConfigLookups.QueryJson(typeof(OtherConfig), "json", "", 5)
                );
                var item = doc.RootElement.GetProperty("items")[0];
                Assert.Equal("Value", item.GetProperty("value").GetString());
                Assert.Equal("Caption", item.GetProperty("caption").GetString());
                Assert.Equal("Detail", item.GetProperty("detail").GetString());
            }
            finally
            {
                ConfigLookups.Unregister(typeof(OtherConfig), "json");
            }
        }

        [Fact]
        public void Register_RejectsNonConfigTypes()
        {
            Assert.Throws<ArgumentException>(() =>
                ConfigLookups.Register(typeof(string), "x", (q, l) => null)
            );
            Assert.Throws<ArgumentException>(() => new LookupAttribute(" "));
        }
    }
}
