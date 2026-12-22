using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Serialization;
using PluginSdk.Storage;

namespace PluginSdk.Config
{
    /// <summary>
    /// Save and load <see cref="PluginConfig"/>-derived instances.
    ///
    /// <para><b>XML</b> — local on-disk format. Atomic write via temp file.
    /// Only properties whose value differs from the default are written
    /// (driven by <see cref="PluginConfig"/>'s
    /// <see cref="System.Xml.Serialization.IXmlSerializable"/> impl).
    /// Missing properties stay at their defaults when loaded back. Comments
    /// before each option show its description and its default as a
    /// commented-out element.</para>
    ///
    /// <para><b>JSON</b> — remote management wire format. The document is a
    /// three-part envelope:</para>
    /// <code>
    /// {
    ///   "schema":   { layout, properties, structs, enums },
    ///   "defaults": { ... all options at default values ... },
    ///   "values":   { ... all options at current values  ... }
    /// }
    /// </code>
    /// <para>
    /// Loading reads only the <c>values</c> section; the schema and defaults
    /// are regenerated on every save. For backward compatibility a flat
    /// values-only document is also accepted.
    /// </para>
    /// </summary>
    public static class ConfigStorage
    {
        private static readonly JsonSerializerOptions JsonOptions = BuildJsonOptions();

        private static JsonSerializerOptions BuildJsonOptions()
        {
            var options = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DictionaryKeyPolicy = null,
                IncludeFields = true,
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            };
            // Persist enum config values by member name, never as integers, so
            // renumbering an enum does not silently change stored values. Also
            // covers VRageMath.Base6Directions.Direction.
            options.Converters.Add(new JsonStringEnumConverter());
            // VRage value types — Color (hex string), Vector2D/3D, Vector2I/3I
            // and MyPositionAndOrientation — need bespoke JSON shapes.
            foreach (var converter in TypeSerialization.JsonConverters)
                options.Converters.Add(converter);
            return options;
        }

        private static readonly Dictionary<Assembly, List<WeakReference>> LoadedConfigurations =
            new Dictionary<Assembly, List<WeakReference>>();

        /// <summary>Live configurations loaded through this SDK, including private/static plugin storage.
        /// Returned instances belong to the plugin; observers must not retain them beyond a snapshot.</summary>
        public static IReadOnlyList<PluginConfig> GetLoadedConfigurations(Assembly assembly)
        {
            if (assembly == null)
                throw new ArgumentNullException(nameof(assembly));
            lock (LoadedConfigurations)
            {
                var result = new List<PluginConfig>();
                if (!LoadedConfigurations.TryGetValue(assembly, out var values))
                    return result;
                for (int index = values.Count - 1; index >= 0; index--)
                {
                    if (values[index].Target is PluginConfig value)
                    {
                        if (!result.Exists(existing => ReferenceEquals(existing, value)))
                            result.Add(value);
                    }
                    else
                        values.RemoveAt(index);
                }
                return result;
            }
        }

        private static T Loaded<T>(T value)
            where T : PluginConfig
        {
            if (value == null)
                return value;
            lock (LoadedConfigurations)
            {
                var assembly = value.GetType().Assembly;
                if (!LoadedConfigurations.TryGetValue(assembly, out var values))
                    LoadedConfigurations[assembly] = values = new List<WeakReference>();
                values.RemoveAll(reference => !reference.IsAlive);
                if (!values.Exists(reference => ReferenceEquals(reference.Target, value)))
                    values.Add(new WeakReference(value));
            }
            return value;
        }

        // -------- XML ---------------------------------------------------

        /// <summary>
        /// Writes <paramref name="config"/> to <paramref name="path"/> as XML
        /// via a temporary file, flushed to disk and then swapped in for
        /// <paramref name="path"/> in one step, so a crash or kill at any
        /// point leaves either the old config or the new one. Only non-default
        /// values are emitted; each option's description and default go into
        /// comments.
        /// </summary>
        public static void SaveXml<T>(T config, string path)
            where T : PluginConfig
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));
            if (path == null)
                throw new ArgumentNullException(nameof(path));

            if (ManagedPluginConfiguration.Required)
            {
                ManagedPluginConfiguration.ValidateEnvelope(config.GetType(), SaveJson(config));
                return; // The deployment owns storage; matching plugin saves are harmless no-ops.
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var serializer = new XmlSerializer(typeof(T));
            // A filesystem that can't sync a folder does not fail a config save,
            // which never synced one before.
            DurableFile.Write(
                path,
                output => serializer.Serialize(output, config),
                directorySyncRequired: false
            );
        }

        /// <summary>
        /// Reads a <typeparamref name="T"/> from <paramref name="path"/>. If
        /// the file does not exist a default-constructed instance is returned.
        /// Missing elements in the file leave the corresponding property at
        /// its default value.
        /// </summary>
        public static T LoadXml<T>(string path)
            where T : PluginConfig, new()
        {
            if (path == null)
                throw new ArgumentNullException(nameof(path));
            string canonical = ManagedPluginConfiguration.Resolve(typeof(T));
            if (canonical != null)
                return Loaded(LoadCanonical<T>(canonical));
            if (!File.Exists(path))
                return Loaded(new T());

            var serializer = new XmlSerializer(typeof(T));
            // Windows can't replace a file that is open, so a load waits for a save to the same file.
            return Loaded(DurableFile.Read(path, input => (T)serializer.Deserialize(input)));
        }

        // -------- JSON --------------------------------------------------

        /// <summary>
        /// Serialises <paramref name="config"/> to a JSON document carrying
        /// the layout schema, the default values and the current values.
        /// Every option is present in the <c>values</c> section even when
        /// its current value equals the default.
        /// </summary>
        public static string SaveJson<T>(T config)
            where T : PluginConfig => SerializeEnvelope(config, typeof(T));

        internal static string SerializeEnvelope(PluginConfig config, Type type)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            var defaults = Activator.CreateInstance(type);
            var schema = ConfigSchema.Build(type);

            var schemaEl = JsonSerializer.SerializeToElement(schema, JsonOptions);
            var defaultsEl = JsonSerializer.SerializeToElement(defaults, type, JsonOptions);
            var valuesEl = JsonSerializer.SerializeToElement(config, type, JsonOptions);

            var envelope = new ConfigEnvelope
            {
                Schema = schemaEl,
                Defaults = defaultsEl,
                Values = valuesEl,
            };

            return JsonSerializer.Serialize(envelope, JsonOptions);
        }

        /// <summary>
        /// Deserialises a <typeparamref name="T"/> from a JSON document.
        /// Reads only the <c>values</c> section; <c>schema</c> and
        /// <c>defaults</c> (if present) are ignored. A flat values-only
        /// document is also accepted as a fallback.
        /// </summary>
        public static T LoadJson<T>(string json)
            where T : PluginConfig, new()
        {
            if (json == null)
                throw new ArgumentNullException(nameof(json));
            string canonical = ManagedPluginConfiguration.Resolve(typeof(T));
            return Loaded(canonical == null ? LoadJsonCore<T>(json) : LoadCanonical<T>(canonical));
        }

        private static T LoadCanonical<T>(string json)
            where T : PluginConfig, new()
        {
            T value = LoadJsonCore<T>(json);
            ManagedPluginConfiguration.ValidateEnvelope(typeof(T), SaveJson(value));
            return value;
        }

        private static T LoadJsonCore<T>(string json)
            where T : PluginConfig, new()
        {
            using (var doc = JsonDocument.Parse(json))
            {
                if (
                    doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("values", out var values)
                )
                {
                    return JsonSerializer.Deserialize<T>(values.GetRawText(), JsonOptions);
                }
            }

            // Fallback: treat the whole document as a flat values dump.
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }

        private sealed class ConfigEnvelope
        {
            public JsonElement Schema { get; set; }
            public JsonElement Defaults { get; set; }
            public JsonElement Values { get; set; }
        }
    }
}
