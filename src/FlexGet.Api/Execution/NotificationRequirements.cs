using FlexGet.Notifications;
using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Execution
{
    /// <summary>
    /// The notification requirements of an expanded task configuration. A notification is a
    /// declared side effect of a task: it never changes a decision, it never belongs in the
    /// Transmission settings parser, and it is never delivered by a preview or a simulation.
    /// </summary>
    public static class NotificationRequirements
    {
        /// <summary>
        /// The stable code of the former execution blocker of an unsupported notification
        /// requirement. The code is retained for the callers of the API contract; a notification
        /// is a secondary effect of an execution and never blocks one, so the code is no longer
        /// emitted.
        /// </summary>
        public const string UnsupportedCode = ExecutionBlockers.NotificationsUnsupported;

        /// <summary>
        /// True when the expanded task configuration requests notifications. The declared key is
        /// the whole requirement; its values are never inspected by this check, so no address,
        /// template or credential can leak through it.
        /// </summary>
        public static bool Required(ConfigurationValue? task) =>
            task is not null && task.Mapping.ContainsKey(NotificationConfigurationReader.PluginName);

        /// <summary>
        /// The notification configuration of an expanded task, or null when the task requests no
        /// notification. A configuration that exists but cannot be used is returned with its own
        /// diagnostic code instead of being reported as a missing requirement.
        /// </summary>
        public static NotificationConfiguration? Read(ConfigurationValue? task) =>
            NotificationConfigurationReader.Read(task);
    }
}
