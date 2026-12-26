using System.Globalization;

namespace FlexGet.Notifications
{
    /// <summary>
    /// One entry of an execution. The values are the ones a notification template can render.
    /// </summary>
    public sealed record NotificationEntry(string Id, string Title, string Decision, string Status,
        string? SeriesName = null, int? SeriesSeason = null, string? SeriesEpisode = null)
    {
        public override string ToString() => "NotificationEntry";
    }

    /// <summary>The entries of one execution and the task they belong to.</summary>
    public sealed record NotificationContext(string Task, IReadOnlyList<NotificationEntry> Entries)
    {
        public override string ToString() => "NotificationContext";
    }

    /// <summary>
    /// Delivers the notifications of one execution. The service is a secondary effect of the
    /// execution: it reports the outcome of every attempt and it never changes the outcome of the
    /// execution itself.
    /// <para>
    /// The service has two steps. The plan resolves every configured notifier into one planned
    /// notification, with a stable identity and without contacting anything. The delivery
    /// contacts one planned notification at a time. The caller owns the durable lifecycle: it
    /// persists the intent, the in-progress state and the outcome of every planned notification.
    /// </para>
    /// </summary>
    public sealed class NotificationService(INotificationTransportFactory factory)
    {
        /// <summary>The status of an entry that reached the download client.</summary>
        private static readonly string[] Delivered = ["submitted", "already-present"];

        /// <summary>
        /// Plans every configured notification. The result lists one planned notification per
        /// notifier and per message, in a deterministic order. A notifier that cannot be used is
        /// planned with its own outcome and is never contacted.
        /// <para>
        /// The identity of a planned notification is stable: it is the name of the section and
        /// the ordinal of the notifier inside it, for example <c>entries.0</c>. The identity
        /// never contains a destination, a credential or a token.
        /// </para>
        /// <para>
        /// The number of planned notifications is bounded. A configuration that asks for more
        /// outcomes than one execution can carry is refused as a whole: the requirement is
        /// reported and nothing is delivered, so a notification is never delivered partially.
        /// </para>
        /// </summary>
        public IReadOnlyList<NotificationPlanItem> Plan(NotificationConfiguration configuration, NotificationContext context)
        {
            var items = new List<NotificationPlanItem>();
            if (configuration.Code is not null)
            {
                // The configuration exists but cannot be used. The requirement is reported and
                // nothing is contacted.
                items.Add(new NotificationPlanItem("notify", NotificationConfigurationReader.PluginName, null, null, null)
                {
                    Status = NotificationStatus.Unsupported,
                    Code = configuration.Code
                });
                return items;
            }
            if (configuration.AbortRequested)
            {
                // The upstream abort section fires when a task aborts. A controlled execution has
                // no abort event, so the section is reported and never delivered. Every notifier
                // of the section is reported on its own.
                NotificationViaSpec[] abort = configuration.AbortVia ?? [];
                if (abort.Length == 0)
                    items.Add(new NotificationPlanItem("abort", NotificationConfigurationReader.PluginName, null, null, null)
                    {
                        Status = NotificationStatus.Unsupported,
                        Code = "notification-abort-unsupported"
                    });
                for (int ordinal = 0; ordinal < abort.Length; ordinal++)
                    items.Add(new NotificationPlanItem($"abort.{ordinal}", abort[ordinal].Mechanism, null, null, null)
                    {
                        Status = NotificationStatus.Unsupported,
                        Code = "notification-abort-unsupported"
                    });
            }
            foreach (NotificationSectionSpec section in configuration.Sections)
                PlanSection(section, context, items);
            if (items.Count > NotificationLimits.MaximumOutcomes)
            {
                // The execution would carry more outcomes than the contract allows. The whole
                // requirement is refused: a truncated plan would hide the outcome of a notifier.
                return [new NotificationPlanItem("notify", NotificationConfigurationReader.PluginName, null, null, null)
                {
                    Status = NotificationStatus.Unsupported,
                    Code = "notification-outcome-limit-exceeded"
                }];
            }
            return items;
        }

        /// <summary>
        /// Delivers one planned notification. The outcome is explicit: a notifier that could not
        /// be delivered is never reported as delivered, and a cancelled delivery is never
        /// reported as delivered.
        /// </summary>
        public async Task<NotificationOutcome> Deliver(NotificationPlanItem item, CancellationToken cancellation)
        {
            if (!item.IsPrepared)
                return new NotificationOutcome(item.Identity, item.Mechanism, item.Status, item.Code, item.Detail, item.EntryId);
            if (cancellation.IsCancellationRequested)
                return new NotificationOutcome(item.Identity, item.Mechanism, NotificationStatus.Failed,
                    "notification-cancelled", null, item.EntryId);
            try
            {
                NotificationTransportResult result = await item.Transport!.Deliver(item.Request!, cancellation).ConfigureAwait(false);
                return new NotificationOutcome(item.Identity, item.Mechanism, result.Status, result.Code, result.Detail, item.EntryId);
            }
            catch (OperationCanceledException)
            {
                // A cancelled delivery is never reported as delivered.
                return new NotificationOutcome(item.Identity, item.Mechanism, NotificationStatus.Failed,
                    "notification-cancelled", null, item.EntryId);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                return new NotificationOutcome(item.Identity, item.Mechanism, NotificationStatus.Failed,
                    "notification-delivery-failed", null, item.EntryId);
            }
        }

        /// <summary>
        /// Delivers every configured notification without a durable ledger. The result lists one
        /// outcome per planned notification, in the order the attempts were made. A failure never
        /// stops the remaining attempts.
        /// </summary>
        public async Task<IReadOnlyList<NotificationOutcome>> Deliver(NotificationConfiguration configuration,
            NotificationContext context, CancellationToken cancellation)
        {
            var outcomes = new List<NotificationOutcome>();
            foreach (NotificationPlanItem item in Plan(configuration, context))
                outcomes.Add(await Deliver(item, cancellation).ConfigureAwait(false));
            return outcomes;
        }

        /// <summary>Plans the notifications of one section.</summary>
        private void PlanSection(NotificationSectionSpec section, NotificationContext context, List<NotificationPlanItem> items)
        {
            if (section.UsesTemplateFile)
            {
                // The upstream template option reads a file from the template store of the
                // upstream installation. This runtime has no such store.
                for (int ordinal = 0; ordinal < section.Via.Length; ordinal++)
                    items.Add(new NotificationPlanItem($"{section.Name}.{ordinal}", section.Via[ordinal].Mechanism, null, null, null)
                    {
                        Status = NotificationStatus.Unsupported,
                        Code = "notification-template-file-unsupported"
                    });
                return;
            }
            if (section.Name == "task")
            {
                PlanTask(section, context, items);
                return;
            }
            PlanEntries(section, context, items);
        }

        /// <summary>
        /// Plans the notifications of the entry section. The upstream plugin sends one message
        /// per selected entry and per notifier.
        /// </summary>
        private void PlanEntries(NotificationSectionSpec section, NotificationContext context, List<NotificationPlanItem> items)
        {
            NotificationEntry[] selected = [.. context.Entries.Where(entry => Selected(section.What, entry))];
            if (selected.Length == 0)
            {
                for (int ordinal = 0; ordinal < section.Via.Length; ordinal++)
                    items.Add(new NotificationPlanItem($"{section.Name}.{ordinal}", section.Via[ordinal].Mechanism, null, null, null)
                    {
                        Status = NotificationStatus.Skipped,
                        Code = "notification-no-matching-entries"
                    });
                return;
            }
            foreach (NotificationEntry entry in selected)
            {
                var scope = new NotificationScope(context.Task, entry.Title, entry.SeriesName, entry.SeriesSeason, entry.SeriesEpisode);
                if (!NotificationTemplate.TryParse(section.Title ?? NotificationTemplate.DefaultEntryTitle, out var title, out string titleCode))
                {
                    // The template of the section is unusable. Every notifier of the section is
                    // reported on its own: the failure of one message never hides the outcome of
                    // another notifier.
                    PlanUnusable(section, entry.Id, titleCode, items);
                    continue;
                }
                if (!NotificationTemplate.TryParse(section.Message ?? DefaultEntryMessage(entry), out var message, out string messageCode))
                {
                    PlanUnusable(section, entry.Id, messageCode, items);
                    continue;
                }
                var request = new NotificationRequest(title.Render(scope, NotificationScopeKind.Entry),
                    message.Render(scope, NotificationScopeKind.Entry), Html: false, context.Task, entry.Id);
                for (int ordinal = 0; ordinal < section.Via.Length; ordinal++)
                    items.Add(Prepare(section, ordinal, request, entry.Id));
            }
        }

        /// <summary>Plans the notifications of the task section. The upstream plugin sends one message for the whole run.</summary>
        private void PlanTask(NotificationSectionSpec section, NotificationContext context, List<NotificationPlanItem> items)
        {
            NotificationEntry[] accepted = [.. context.Entries.Where(entry => Delivered.Contains(entry.Status, StringComparer.Ordinal))];
            NotificationEntry[] failed = [.. context.Entries.Where(entry => entry.Status == "failed")];
            // The upstream task section sends only when the task accepted or failed an entry,
            // unless "always_send" asks for the message in every case.
            if (!section.AlwaysSend && accepted.Length == 0 && failed.Length == 0)
            {
                for (int ordinal = 0; ordinal < section.Via.Length; ordinal++)
                    items.Add(new NotificationPlanItem($"{section.Name}.{ordinal}", section.Via[ordinal].Mechanism, null, null, null)
                    {
                        Status = NotificationStatus.Skipped,
                        Code = "notification-no-matching-entries"
                    });
                return;
            }
            var scope = new NotificationScope(context.Task);
            if (!NotificationTemplate.TryParse(section.Title ?? DefaultTaskTitle(context.Task, accepted.Length, failed.Length), out var title, out string titleCode))
            {
                PlanUnusable(section, null, titleCode, items);
                return;
            }
            if (!NotificationTemplate.TryParse(section.Message ?? DefaultTaskMessage(context.Task, accepted, failed), out var message, out string messageCode))
            {
                PlanUnusable(section, null, messageCode, items);
                return;
            }
            var request = new NotificationRequest(title.Render(scope, NotificationScopeKind.Task),
                message.Render(scope, NotificationScopeKind.Task), Html: false, context.Task, null);
            for (int ordinal = 0; ordinal < section.Via.Length; ordinal++)
                items.Add(Prepare(section, ordinal, request, null));
        }

        /// <summary>
        /// Reports one unusable message for every notifier of the section. The notifiers are
        /// reported one by one: a template that cannot be rendered never hides the outcome of a
        /// notifier that could have been delivered.
        /// </summary>
        private void PlanUnusable(NotificationSectionSpec section, string? entryId, string code, List<NotificationPlanItem> items)
        {
            for (int ordinal = 0; ordinal < section.Via.Length; ordinal++)
                items.Add(new NotificationPlanItem($"{section.Name}.{ordinal}", section.Via[ordinal].Mechanism, entryId, null, null)
                {
                    Status = NotificationStatus.Unsupported,
                    Code = code
                });
        }

        /// <summary>
        /// Binds one notifier and plans its message. A notifier that cannot be bound is planned
        /// with the reason of the failure; the remote service is never contacted.
        /// </summary>
        private NotificationPlanItem Prepare(NotificationSectionSpec section, int ordinal, NotificationRequest request,
            string? entryId)
        {
            NotificationViaSpec via = section.Via[ordinal];
            NotificationTransportBinding binding = factory.Bind(via.Mechanism, via.Configuration);
            if (!binding.IsUsable)
                return new NotificationPlanItem($"{section.Name}.{ordinal}", via.Mechanism, entryId, null, null)
                {
                    Status = binding.Status,
                    Code = binding.Code,
                    Detail = binding.Detail
                };
            return new NotificationPlanItem($"{section.Name}.{ordinal}", via.Mechanism, entryId, request, binding.Transport);
        }

        /// <summary>
        /// True when the entry belongs to one of the selected upstream entry containers. The
        /// upstream containers name the outcome of the filters of a run; this runtime maps them
        /// onto the outcome of the controlled execution.
        /// </summary>
        private static bool Selected(string[] what, NotificationEntry entry)
        {
            foreach (string container in what)
                switch (container)
                {
                    case "entries": return true;
                    case "accepted": if (Delivered.Contains(entry.Status, StringComparer.Ordinal)) return true; break;
                    case "failed": if (entry.Status == "failed") return true; break;
                    case "rejected": if (entry.Decision == "rejected") return true; break;
                    case "undecided": if (entry.Decision == "undecided") return true; break;
                }
            return false;
        }

        /// <summary>
        /// The default message of an entry notification. The upstream default names the series
        /// identifier and the episode name of the entry; this runtime has no such identifiers, so
        /// the default names the verified series or the title of the entry.
        /// </summary>
        internal static string DefaultEntryMessage(NotificationEntry entry) =>
            entry.SeriesName is { Length: > 0 } ? entry.SeriesName : entry.Title;

        /// <summary>
        /// The default title of a task notification. It reproduces the upstream default title,
        /// which is conditional on the number of accepted and failed entries.
        /// </summary>
        internal static string DefaultTaskTitle(string task, int accepted, int failed)
        {
            if (accepted == 0 && failed == 0) return $" Task {task} did not produce any entries.";
            string title = $" [FlexGet] {task}:";
            if (failed > 0) title += $" {failed.ToString(CultureInfo.InvariantCulture)} failed entries.";
            if (accepted > 0) title += $" {accepted.ToString(CultureInfo.InvariantCulture)} new entries downloaded.";
            return title;
        }

        /// <summary>
        /// The default message of a task notification. The upstream default template names the
        /// address of every entry; this runtime never discloses a release address, so the
        /// default names the entries themselves.
        /// </summary>
        internal static string DefaultTaskMessage(string task, IReadOnlyList<NotificationEntry> accepted, IReadOnlyList<NotificationEntry> failed)
        {
            var lines = new List<string>();
            if (accepted.Count > 0)
            {
                lines.Add($"FlexGet has just downloaded {accepted.Count.ToString(CultureInfo.InvariantCulture)} new entries for task {task}:");
                foreach (NotificationEntry entry in accepted) lines.Add($"- {entry.Title}");
            }
            if (failed.Count > 0)
            {
                lines.Add($"The following entries have failed for task {task}:");
                foreach (NotificationEntry entry in failed) lines.Add($"- {entry.Title}");
            }
            if (lines.Count == 0) lines.Add("Task did not produce any entries.");
            return string.Join("\n", lines);
        }
    }
}
