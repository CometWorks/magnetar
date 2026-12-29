using System;
using System.Collections.Generic;
using System.Reflection;
using VRage;

namespace PluginSdk.Commands
{
    /// <summary>
    /// Translates a root description or a command's description, help, usage line and argument error.
    /// Use once per language. Command names and parameter binding stay unchanged.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
    public sealed class CommandTranslationAttribute : Attribute
    {
        public MyLanguagesEnum Language { get; }
        public string Description { get; }
        public string HelpText { get; }
        public string Usage { get; }
        public string ArgumentError { get; }

        public CommandTranslationAttribute(
            MyLanguagesEnum language,
            string description = null,
            string helpText = null,
            string usage = null,
            string argumentError = null
        )
        {
            Language = language;
            Description = description;
            HelpText = helpText;
            Usage = usage;
            ArgumentError = argumentError;
        }
    }

    // Built before taking the registry lock. Each owner keeps its own translations.
    internal sealed class CommandText
    {
        private readonly string description;
        private readonly string helpText;
        private readonly Dictionary<MyLanguagesEnum, CommandTranslationAttribute> translations;

        internal CommandText(MemberInfo member, string description, string helpText, List<string> errors)
        {
            this.description = description;
            this.helpText = string.IsNullOrEmpty(helpText) ? description : helpText;
            foreach (var text in member.GetCustomAttributes<CommandTranslationAttribute>(false))
            {
                translations ??= new Dictionary<MyLanguagesEnum, CommandTranslationAttribute>();
                if (!Enum.IsDefined(typeof(MyLanguagesEnum), text.Language))
                    errors.Add($"{member.Name} has an invalid command language '{text.Language}'");
                else if (translations.ContainsKey(text.Language))
                    errors.Add($"{member.Name} has duplicate command translations for {text.Language}");
                else
                    translations.Add(text.Language, text);
            }
        }

        private CommandTranslationAttribute Find(MyLanguagesEnum? language) =>
            language.HasValue && translations != null && translations.TryGetValue(language.Value, out var text)
                ? text
                : null;

        internal string Description(MyLanguagesEnum? language) =>
            Find(language)?.Description ?? description;

        internal string Help(MyLanguagesEnum? language)
        {
            var text = Find(language);
            return text?.HelpText ?? text?.Description ?? helpText;
        }

        internal string Usage(MyLanguagesEnum? language, string syntax, string bindError = null)
        {
            var text = Find(language);
            string usage = text?.Usage ?? CommandMessages.Format(language, CommandMessage.Usage, syntax);
            if (bindError == null)
                return usage;

            string error = text?.ArgumentError ?? bindError + CommandMessages.SentenceEnd(language);
            return $"{error} {usage}";
        }
    }
}
