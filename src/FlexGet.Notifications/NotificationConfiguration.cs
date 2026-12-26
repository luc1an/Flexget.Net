using FlexGet.TemplateCompiler;

namespace FlexGet.Notifications
{
    /// <summary>One configured notifier of a notification section.</summary>
    public sealed record NotificationViaSpec(string Mechanism, ConfigurationValue Configuration)
    {
        public override string ToString() => "NotificationViaSpec";
    }

    /// <summary>
    /// One section of the upstream <c>notify</c> configuration. The section names are the
    /// upstream ones: <c>entries</c> notifies about the entries of a run, <c>task</c> notifies
    /// about the whole run.
    /// </summary>
    public sealed record NotificationSectionSpec(string Name, string? Title, string? Message,
        string[] What, bool AlwaysSend, NotificationViaSpec[] Via, bool UsesTemplateFile)
    {
        public override string ToString() => "NotificationSectionSpec";
    }

    /// <summary>
    /// The notification configuration of a task. <paramref name="Code"/> is set when the
    /// configuration exists but cannot be used; the code never names a value or a credential.
    /// <paramref name="AbortVia"/> names the notifiers of the abort section, so every one of them
    /// is reported on its own.
    /// </summary>
    public sealed record NotificationConfiguration(NotificationSectionSpec[] Sections, bool AbortRequested, string? Code,
        NotificationViaSpec[]? AbortVia = null)
    {
        /// <summary>True when the configuration can be delivered.</summary>
        public bool IsValid => Code is null;

        /// <summary>True when at least one section asks for a notification.</summary>
        public bool HasSections => Sections.Length > 0;

        public override string ToString() => "NotificationConfiguration";
    }

    /// <summary>
    /// Reads the upstream <c>notify</c> configuration of an expanded task. The reader follows the
    /// upstream schema of FlexGet 3.22.6: the same sections, the same options, the same defaults
    /// and the same closed set of properties.
    /// </summary>
    public static class NotificationConfigurationReader
    {
        /// <summary>The upstream plugin name of the notification configuration.</summary>
        public const string PluginName = "notify";

        /// <summary>The upstream entry containers a notification can select.</summary>
        public static readonly string[] EntryContainers = ["entries", "accepted", "rejected", "failed", "undecided"];

        /// <summary>
        /// The notification configuration of an expanded task, or null when the task requests no
        /// notification at all.
        /// </summary>
        public static NotificationConfiguration? Read(ConfigurationValue? task)
        {
            if (task is null) return null;
            if (!task.Mapping.TryGetValue(PluginName, out var notify)) return null;
            // A "notify" that is not a mapping is not an upstream notification configuration. The
            // requirement exists and is reported, but nothing is delivered.
            if (notify.Kind != ConfigurationValueKind.Mapping)
                return new([], false, "notification-configuration-invalid");
            if (notify.Mapping.Keys.Any(key => key is not ("entries" or "task" or "abort")))
                return new([], false, "notification-configuration-invalid");
            if (notify.Mapping.Count == 0)
                return new([], false, "notification-configuration-invalid");

            var sections = new List<NotificationSectionSpec>();
            bool abort = false;
            NotificationViaSpec[]? abortViaSpec = null;
            if (notify.Mapping.TryGetValue("entries", out var entries))
            {
                var section = ReadSection(entries, "entries");
                if (section.Code is not null) return new([], false, section.Code);
                sections.Add(section.Section!);
            }
            if (notify.Mapping.TryGetValue("task", out var taskSection))
            {
                var section = ReadSection(taskSection, "task");
                if (section.Code is not null) return new([], false, section.Code);
                sections.Add(section.Section!);
            }
            if (notify.Mapping.TryGetValue("abort", out var abortSection))
            {
                // The abort section of the upstream plugin fires when a task aborts. A controlled
                // execution has no abort event, so the section is reported and never delivered.
                if (abortSection.Kind != ConfigurationValueKind.Mapping) return new([], false, "notification-configuration-invalid");
                if (abortSection.Mapping.Keys.Any(key => key is not ("title" or "message" or "via")))
                    return new([], false, "notification-configuration-invalid");
                if (!abortSection.Mapping.TryGetValue("via", out var abortVia)) return new([], false, "notification-configuration-invalid");
                var abortNotifiers = ReadVia(abortVia);
                if (abortNotifiers.Code is not null) return new([], false, abortNotifiers.Code);
                abortViaSpec = abortNotifiers.Notifiers!;
                abort = true;
            }
            return new([.. sections], abort, null, abortViaSpec);
        }

        private static (NotificationSectionSpec? Section, string? Code) ReadSection(ConfigurationValue value, string name)
        {
            if (value.Kind != ConfigurationValueKind.Mapping) return (null, "notification-configuration-invalid");
            string[] allowed = name == "entries"
                ? ["title", "message", "template", "what", "via"]
                : ["title", "message", "template", "always_send", "via"];
            if (value.Mapping.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
                return (null, "notification-configuration-invalid");
            // The upstream schema requires "via" in every section.
            if (!value.Mapping.TryGetValue("via", out var via)) return (null, "notification-configuration-invalid");
            var notifiers = ReadVia(via);
            if (notifiers.Code is not null) return (null, notifiers.Code);

            string? title = null, message = null;
            bool template = false, alwaysSend = false;
            string[] what = ["accepted"];
            if (value.Mapping.TryGetValue("title", out var titleValue))
            {
                if (titleValue.Kind != ConfigurationValueKind.String || titleValue.StringValue is null)
                    return (null, "notification-configuration-invalid");
                title = titleValue.StringValue;
            }
            if (value.Mapping.TryGetValue("message", out var messageValue))
            {
                if (messageValue.Kind != ConfigurationValueKind.String || messageValue.StringValue is null)
                    return (null, "notification-configuration-invalid");
                message = messageValue.StringValue;
            }
            if (value.Mapping.TryGetValue("template", out var templateValue))
            {
                if (templateValue.Kind != ConfigurationValueKind.String || templateValue.StringValue is null)
                    return (null, "notification-configuration-invalid");
                // A template file is read from the upstream template store, which this runtime does
                // not have. The section is reported as unsupported and never delivered.
                template = true;
            }
            if (name == "entries" && value.Mapping.TryGetValue("what", out var whatValue))
            {
                string[] selected = whatValue.Kind == ConfigurationValueKind.Sequence
                    ? whatValue.Items.Select(item => item.Kind == ConfigurationValueKind.String ? item.StringValue ?? "" : "").ToArray()
                    : [whatValue.Kind == ConfigurationValueKind.String ? whatValue.StringValue ?? "" : ""];
                if (selected.Length is 0 or > 8 || selected.Any(item => !EntryContainers.Contains(item, StringComparer.Ordinal)))
                    return (null, "notification-configuration-invalid");
                what = selected;
            }
            if (name == "task" && value.Mapping.TryGetValue("always_send", out var alwaysValue))
            {
                if (alwaysValue.Kind != ConfigurationValueKind.Boolean) return (null, "notification-configuration-invalid");
                alwaysSend = alwaysValue.BooleanValue!.Value;
            }
            return (new NotificationSectionSpec(name, title, message, what, alwaysSend, notifiers.Notifiers!, template), null);
        }

        private static (NotificationViaSpec[]? Notifiers, string? Code) ReadVia(ConfigurationValue value)
        {
            if (value.Kind != ConfigurationValueKind.Sequence) return (null, "notification-configuration-invalid");
            if (value.Items.Count is 0 or > NotificationLimits.MaximumNotifiersPerSection) return (null, "notification-configuration-invalid");
            var notifiers = new List<NotificationViaSpec>();
            foreach (ConfigurationValue item in value.Items)
            {
                // The upstream schema allows exactly one notifier per list item.
                if (item.Kind != ConfigurationValueKind.Mapping || item.Mapping.Count != 1) return (null, "notification-configuration-invalid");
                var pair = item.Mapping.Single();
                // Unknown mechanisms still get an unsupported outcome. Keep their names within
                // the receipt's identifier contract instead of emitting arbitrary configuration text.
                if (!IsMechanismName(pair.Key))
                    return (null, "notification-configuration-invalid");
                notifiers.Add(new NotificationViaSpec(pair.Key, pair.Value));
            }
            return ([.. notifiers], null);
        }

        /// <summary>A bounded mechanism identifier that is safe to retain in an execution receipt.</summary>
        public static bool IsMechanismName(string? name) => name is { Length: > 0 and <= 64 } &&
            name[0] is >= 'a' and <= 'z' &&
            name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');
    }
}
