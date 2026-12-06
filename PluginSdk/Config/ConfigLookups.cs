using System;
using System.Collections.Generic;
using System.Text.Json;

namespace PluginSdk.Config
{
    /// <summary>
    /// Answers one search on a lookup source: up to <paramref name="limit"/>
    /// values matching <paramref name="query"/>, best match first. An empty
    /// query asks for the first values the source offers.
    /// </summary>
    public delegate IEnumerable<LookupItem> ConfigLookupHandler(string query, int limit);

    /// <summary>One value a lookup offers.</summary>
    public sealed class LookupItem
    {
        /// <summary>The string stored in the config when the user picks this item.</summary>
        public string Value { get; }

        /// <summary>What the UI shows for the item. Defaults to <see cref="Value"/>.</summary>
        public string Caption { get; }

        /// <summary>Optional second line, such as where the value comes from.</summary>
        public string Detail { get; }

        public LookupItem(string value, string caption = null, string detail = null)
        {
            Value = value ?? throw new ArgumentNullException(nameof(value));
            Caption = string.IsNullOrEmpty(caption) ? value : caption;
            Detail = detail;
        }
    }

    /// <summary>
    /// The live sources behind <see cref="LookupAttribute"/> members. A plugin
    /// registers one handler per source of its config class once the values
    /// exist (for game definitions, after the session loads). The host calls
    /// the handler off the game thread while a user types in the UI, so it must
    /// be thread-safe and quick: read from a snapshot, not live game state.
    /// </summary>
    public static class ConfigLookups
    {
        /// <summary>The most items one search returns.</summary>
        public const int MaxLimit = 200;

        private static readonly object Sync = new object();
        private static readonly Dictionary<Type, Dictionary<string, ConfigLookupHandler>> Handlers =
            new Dictionary<Type, Dictionary<string, ConfigLookupHandler>>();

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        /// <summary>Registers, or replaces, the handler of <paramref name="source"/> on <typeparamref name="TConfig"/>.</summary>
        public static void Register<TConfig>(string source, ConfigLookupHandler handler)
            where TConfig : PluginConfig => Register(typeof(TConfig), source, handler);

        /// <summary>Registers, or replaces, the handler of <paramref name="source"/> on <paramref name="configType"/>.</summary>
        public static void Register(Type configType, string source, ConfigLookupHandler handler)
        {
            CheckKey(configType, source);
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            lock (Sync)
            {
                if (!Handlers.TryGetValue(configType, out var sources))
                    Handlers[configType] = sources = new Dictionary<string, ConfigLookupHandler>(
                        StringComparer.OrdinalIgnoreCase
                    );
                sources[source] = handler;
            }
        }

        /// <summary>Removes the handler of <paramref name="source"/>; <c>false</c> when none was registered.</summary>
        public static bool Unregister(Type configType, string source)
        {
            CheckKey(configType, source);
            lock (Sync)
                return Handlers.TryGetValue(configType, out var sources) && sources.Remove(source);
        }

        /// <summary>Whether <paramref name="source"/> has a handler on <paramref name="configType"/>.</summary>
        public static bool IsRegistered(Type configType, string source)
        {
            CheckKey(configType, source);
            lock (Sync)
                return Handlers.TryGetValue(configType, out var sources) && sources.ContainsKey(source);
        }

        /// <summary>
        /// Runs one search. <paramref name="limit"/> is clamped to 1..<see cref="MaxLimit"/>,
        /// and items beyond it, or without a value, are dropped.
        /// </summary>
        /// <exception cref="KeyNotFoundException">No handler is registered for the source.</exception>
        public static IReadOnlyList<LookupItem> Query(
            Type configType,
            string source,
            string query,
            int limit
        )
        {
            CheckKey(configType, source);
            ConfigLookupHandler handler = null;
            lock (Sync)
                if (Handlers.TryGetValue(configType, out var sources))
                    sources.TryGetValue(source, out handler);
            if (handler == null)
                throw new KeyNotFoundException(
                    $"{configType.Name} has no lookup handler for '{source}'."
                );

            limit = Math.Max(1, Math.Min(MaxLimit, limit));
            var items = new List<LookupItem>();
            foreach (var item in handler(query?.Trim() ?? string.Empty, limit) ?? Array.Empty<LookupItem>())
            {
                if (item == null)
                    continue;
                items.Add(item);
                if (items.Count >= limit)
                    break;
            }
            return items;
        }

        /// <summary>
        /// <see cref="Query"/> for hosts that relay searches without referencing
        /// <see cref="LookupItem"/>: returns <c>{"items":[{"value","caption","detail"}]}</c>.
        /// </summary>
        public static string QueryJson(Type configType, string source, string query, int limit) =>
            JsonSerializer.Serialize(
                new LookupResult { Items = Query(configType, source, query, limit) },
                JsonOptions
            );

        private static void CheckKey(Type configType, string source)
        {
            if (configType == null)
                throw new ArgumentNullException(nameof(configType));
            if (!typeof(PluginConfig).IsAssignableFrom(configType))
                throw new ArgumentException(
                    $"{configType} does not derive from {nameof(PluginConfig)}",
                    nameof(configType)
                );
            if (string.IsNullOrWhiteSpace(source))
                throw new ArgumentException("Lookup source is required.", nameof(source));
        }

        private sealed class LookupResult
        {
            public IReadOnlyList<LookupItem> Items { get; set; }
        }
    }
}
