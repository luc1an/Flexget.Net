using System.Globalization;
using System.Net;
using System.Net.Sockets;
using FlexGet.ConfigurationPreview;
using FlexGet.Notifications;
using FlexGet.TemplateCompiler;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    /// <summary>
    /// The notification configuration of a task follows the upstream FlexGet 3.22.6 notification
    /// framework: the same sections, the same options, the same defaults and the same closed set
    /// of properties. A mechanism that this runtime does not deliver is reported as unsupported
    /// and is never counted as delivered.
    /// </summary>
    public sealed class NotificationConfigurationTests
    {
        /// <summary>Expands the configuration of the first task of a YAML document.</summary>
        private static ConfigurationValue Expand(string yaml)
        {
            var (_, expansion) = TaskPreviewReader.Select(yaml, "T1", default);
            Assert.Equal(CompilationStatus.Success, expansion.Status);
            return expansion.Configuration!;
        }

        /// <summary>The notification configuration of an expanded task.</summary>
        private static NotificationConfiguration Read(string notify) =>
            NotificationConfigurationReader.Read(Expand("tasks:\n  fixture_task:\n    " + notify + "\n"))!;

        /// <summary>The configuration of one notifier of a notification section.</summary>
        private static ConfigurationValue Via(string yaml, string name = "entries")
        {
            NotificationConfiguration configuration = Read(yaml);
            return configuration.Sections.Single(section => section.Name == name).Via[0].Configuration;
        }

        [Fact]
        public void TheNotifySectionUsesTheUpstreamSectionsAndDefaults()
        {
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n      task:\n        via:\n          - email:\n              to: someone@example.com\n");
            Assert.Null(configuration.Code);
            Assert.True(configuration.IsValid);
            Assert.Equal(["entries", "task"], configuration.Sections.Select(section => section.Name));
            // The upstream default of the entry section selects the accepted entries.
            Assert.Equal(["accepted"], configuration.Sections[0].What);
            Assert.False(configuration.Sections[0].AlwaysSend);
            Assert.False(configuration.Sections[1].AlwaysSend);
            Assert.Equal("email", configuration.Sections[0].Via[0].Mechanism);
            Assert.False(configuration.AbortRequested);
        }

        [Fact]
        public void ATaskWithoutANotificationSectionHasNoNotificationConfiguration()
        {
            Assert.Null(NotificationConfigurationReader.Read(Expand("tasks:\n  fixture_task:\n    rss: 'https://fixture.invalid/feed'\n")));
        }

        [Fact]
        public void AnUnknownNotifyKeyIsRefused()
        {
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n      unknown:\n        via:\n          - email:\n              to: someone@example.com\n");
            Assert.Equal("notification-configuration-invalid", configuration.Code);
            Assert.Empty(configuration.Sections);
        }

        [Fact]
        public void EverySectionRequiresItsViaList()
        {
            Assert.Equal("notification-configuration-invalid", Read("notify:\n      entries:\n        title: 'A title'\n").Code);
            Assert.Equal("notification-configuration-invalid", Read("notify:\n      task:\n        title: 'A title'\n").Code);
            Assert.Equal("notification-configuration-invalid", Read("notify:\n      abort:\n        title: 'A title'\n").Code);
        }

        [Fact]
        public void AViaItemMustNameExactlyOneNotifier()
        {
            Assert.Equal("notification-configuration-invalid", Read("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n            flexget_webhook:\n              url: 'https://hook.invalid/notify'\n").Code);
            Assert.Equal("notification-configuration-invalid", Read("notify:\n      entries:\n        via:\n          - 'email'\n").Code);
            Assert.Null(Read("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n").Code);
        }

        [Theory]
        [InlineData("Custom Notifier")]
        [InlineData("bad@notifier")]
        [InlineData("a-notifier-name-that-is-longer-than-the-sixty-four-character-receipt-contract")]
        public void InvalidNotifierNamesProduceAParseableConfigurationOutcome(string mechanism)
        {
            Assert.Equal("notification-configuration-invalid",
                Read("notify:\n      entries:\n        via:\n          - '" + mechanism + "': {}\n").Code);
        }

        [Fact]
        public void TheEntryContainersAreTheUpstreamOnes()
        {
            Assert.Equal(["entries", "accepted", "rejected", "failed", "undecided"], NotificationConfigurationReader.EntryContainers);
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        what: [rejected, failed]\n        via:\n          - email:\n              to: someone@example.com\n");
            Assert.Equal(["rejected", "failed"], configuration.Sections[0].What);
            Assert.Equal("notification-configuration-invalid", Read("notify:\n      entries:\n        what: [unknown]\n        via:\n          - email:\n              to: someone@example.com\n").Code);
        }

        [Fact]
        public void TheTemplateFileOptionIsRecognizedAndNeverDelivered()
        {
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        template: 'default.template'\n        via:\n          - email:\n              to: someone@example.com\n");
            Assert.Null(configuration.Code);
            Assert.True(configuration.Sections[0].UsesTemplateFile);
        }

        [Fact]
        public void TheEmailNotifierUsesTheUpstreamOptionSetAndDefaults()
        {
            Assert.True(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n"), out var settings, out string code));
            Assert.Equal("", code);
            Assert.Equal(["someone@example.com"], settings.To);
            Assert.Equal("flexget_notifer@flexget.com", settings.From);
            Assert.Equal("localhost", settings.Host);
            Assert.Equal(25, settings.Port);
            Assert.Null(settings.Username);
            Assert.Null(settings.Password);
            Assert.False(settings.StartTls);
            Assert.False(settings.ImplicitTls);
            Assert.False(settings.Html);
        }

        [Fact]
        public void TheEmailNotifierRefusesAnUnknownOption()
        {
            Assert.False(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              smtp_starttls: true\n"), out _, out string code));
            Assert.Equal("notification-email-options-unsupported", code);
        }

        [Fact]
        public void TheEmailNotifierRequiresBothCredentials()
        {
            // The upstream schema makes the user name and the password depend on each other.
            Assert.False(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              smtp_username: 'user'\n"), out _, out string code));
            Assert.Equal("notification-email-credentials-incomplete", code);
            Assert.False(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              smtp_password: 'pass'\n"), out _, out code));
            Assert.Equal("notification-email-credentials-incomplete", code);
        }

        [Fact]
        public void TheImplicitTlsOptionDoesNotRequireTheStartTlsOption()
        {
            // The upstream schema declares "smtp_ssl" as dependent on "smtp_tls", but the
            // upstream validator injects the schema defaults into the configuration before
            // the dependent option rule is evaluated. The default of "smtp_tls" is false, so
            // the rule is always satisfied and the upstream never refuses the implicit TLS
            // option on its own. The upstream runtime treats the two options as independent
            // flags: "smtp_ssl" selects the implicit TLS transport and "smtp_tls" selects the
            // explicit STARTTLS handshake.
            Assert.True(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              smtp_ssl: true\n"), out var implicitTls, out string code));
            Assert.Equal("", code);
            Assert.True(implicitTls.ImplicitTls);
            Assert.False(implicitTls.StartTls);
            Assert.True(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              smtp_tls: true\n              smtp_ssl: true\n"), out var both, out _));
            Assert.True(both.StartTls);
            Assert.True(both.ImplicitTls);
            Assert.True(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              smtp_tls: true\n"), out var startTls, out _));
            Assert.True(startTls.StartTls);
            Assert.False(startTls.ImplicitTls);
        }

        [Fact]
        public void TheAutoFromOptionIsRefused()
        {
            // The upstream option derives the sender from the identity of the machine.
            Assert.False(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              autofrom: true\n"), out _, out string code));
            Assert.Equal("notification-email-autofrom-unsupported", code);
        }

        [Fact]
        public void TheEmailNotifierRefusesAnInvalidRecipient()
        {
            Assert.False(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: 'not-an-address'\n"), out _, out string code));
            Assert.Equal("notification-email-configuration-invalid", code);
        }

        [Fact]
        public void ATemplatedRecipientListIsRefused()
        {
            // The upstream framework renders the options of a notifier against the scope of the
            // entry. This runtime does not, so a templated recipient is refused instead of
            // being sent to a mail server as a literal address. The recipient is nested in a
            // sequence, so the whole configuration is inspected and not only its top level
            // options.
            Assert.False(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to:\n                - someone@example.com\n                - '{{recipient}}@example.com'\n"), out _, out string code));
            Assert.Equal("notification-email-options-templated", code);
            // A single templated recipient is refused as well.
            Assert.False(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: '{{recipient}}@example.com'\n"), out _, out code));
            Assert.Equal("notification-email-options-templated", code);
        }

        [Fact]
        public void ATemplatedOptionIsRefusedBeforeTheTransportIsBound()
        {
            var factory = new NotificationTransportFactory();
            NotificationTransportBinding binding = factory.Bind("email", Via("notify:\n      entries:\n        via:\n          - email:\n              to:\n                - someone@example.com\n                - '{{recipient}}@example.com'\n"));
            // No transport is bound, so the templated recipient can never reach a mail server.
            Assert.Null(binding.Transport);
            Assert.False(binding.IsUsable);
            Assert.Equal(NotificationStatus.Unsupported, binding.Status);
            Assert.Equal("notification-email-options-templated", binding.Code);
        }

        [Fact]
        public async Task AMixedRecipientListNeverCausesAPartialDelivery()
        {
            await using var server = new CountingSmtp();
            var service = new NotificationService(new NotificationTransportFactory());
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n          - email:\n              to:\n                - someone@example.com\n                - '{{recipient}}@example.com'\n              smtp_host: 127.0.0.1\n              smtp_port: " + server.Port.ToString(CultureInfo.InvariantCulture) + "\n");
            var outcomes = await service.Deliver(configuration,
                new NotificationContext("fixture_task", [new("E1", "Show S01E01 1080p", "accepted", "submitted")]), default);
            var outcome = Assert.Single(outcomes);
            // The outcome is classified as unsupported and it names the reason.
            Assert.Equal(NotificationStatus.Unsupported, outcome.Status);
            Assert.Equal("notification-email-options-templated", outcome.Code);
            // No mail server was contacted: the static recipient of the list is not delivered
            // either, so the list never causes a partial delivery.
            Assert.Equal(0, server.Connections);
            // No configuration value is part of the diagnostic.
            Assert.Null(outcome.Detail);
            Assert.DoesNotContain("someone@example.com", outcome.ToString());
            Assert.DoesNotContain("example.com", outcome.ToString());
        }

        [Fact]
        public void TheCredentialsOfTheEmailNotifierAreNeverPartOfItsText()
        {
            Assert.True(EmailNotificationReader.TryRead(Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n              smtp_username: 'fixture-user'\n              smtp_password: 'fixture-password'\n"), out var settings, out _));
            Assert.DoesNotContain("fixture-password", settings.ToString());
            Assert.Equal("the password is [redacted]", settings.Redactor.Scrub("the password is fixture-password"));
        }

        [Fact]
        public void TheEntryTemplateRendersTheOperatorPlaceholders()
        {
            Assert.True(NotificationTemplate.TryParse("{{series_name}} season {{series_season}} episode {{series_episode}} of {{task}}: {{title}}", out var template, out _));
            var scope = new NotificationScope("fixture_task", "Show S01E02 1080p", "Show", 1, "E02");
            Assert.Equal("Show season 1 episode E02 of fixture_task: Show S01E02 1080p", template.Render(scope, NotificationScopeKind.Entry));
        }

        [Fact]
        public void AnUnknownPlaceholderRendersAsAnEmptyText()
        {
            Assert.True(NotificationTemplate.TryParse("[{{unknown}}]", out var template, out _));
            Assert.Equal("[]", template.Render(new NotificationScope("fixture_task", "A title"), NotificationScopeKind.Entry));
        }

        [Fact]
        public void AStatementBlockIsRefusedInsteadOfBeingDelivered()
        {
            Assert.False(NotificationTemplate.TryParse("{% if title %}{{title}}{% endif %}", out _, out string code));
            Assert.Equal("notification-template-unsupported", code);
            Assert.False(NotificationTemplate.TryParse("{# a comment #}", out _, out code));
            Assert.Equal("notification-template-unsupported", code);
        }

        [Fact]
        public void AMalformedTemplateIsRefused()
        {
            Assert.False(NotificationTemplate.TryParse("{{title", out _, out string code));
            Assert.Equal("notification-template-malformed", code);
            Assert.False(NotificationTemplate.TryParse(new string('a', NotificationTemplate.MaximumLength + 1), out _, out code));
            Assert.Equal("notification-template-too-long", code);
        }

        [Fact]
        public void TheSecretRedactorMasksTheConfiguredSecretAndTheCredentialLikeRuns()
        {
            var redactor = new SecretRedactor(["fixture-password"]);
            Assert.True(redactor.HasSecrets);
            Assert.Equal("the password is [redacted]", redactor.Scrub("the password is fixture-password"));
            Assert.Equal("[redacted]", redactor.Scrub("token=abcdef", removeCredentialLikeRuns: true));
            // A very short value is never masked: it would destroy the diagnostic.
            Assert.False(new SecretRedactor(["ab"]).HasSecrets);
        }

        [Fact]
        public void TheSupportedMechanismsAreTheEmailNotifierAndTheNativeWebhook()
        {
            Assert.True(NotificationTransportFactory.IsSupported("email"));
            Assert.True(NotificationTransportFactory.IsSupported("flexget_webhook"));
            // The upstream framework has many more notifiers; none of them is delivered here.
            Assert.False(NotificationTransportFactory.IsSupported("slack"));
            Assert.False(NotificationTransportFactory.IsSupported("telegram"));
        }

        [Fact]
        public void AnUnknownMechanismIsNeverBoundAndItsValuesAreNeverInspected()
        {
            var factory = new NotificationTransportFactory();
            NotificationTransportBinding binding = factory.Bind("telegram", Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n"));
            Assert.Null(binding.Transport);
            Assert.Equal(NotificationStatus.Unsupported, binding.Status);
            Assert.Equal("notification-mechanism-unsupported", binding.Code);
            Assert.False(binding.IsUsable);
        }

        [Fact]
        public void TheEmailNotifierIsBoundToItsTransport()
        {
            var factory = new NotificationTransportFactory();
            NotificationTransportBinding binding = factory.Bind("email", Via("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n"));
            Assert.True(binding.IsUsable);
            Assert.Equal("email", binding.Transport!.Mechanism);
        }

        [Fact]
        public void TheNativeWebhookIsRefusedWhenItsConfigurationIsUnusable()
        {
            var factory = new NotificationTransportFactory();
            NotificationTransportBinding binding = factory.Bind("flexget_webhook", Via("notify:\n      entries:\n        via:\n          - flexget_webhook:\n              url: 'ftp://hook.invalid/notify'\n"));
            Assert.Null(binding.Transport);
            Assert.Equal(NotificationStatus.Unsupported, binding.Status);
            Assert.Equal("notification-webhook-configuration-invalid", binding.Code);
        }

        [Fact]
        public void TheNativeWebhookIsRefusedWhenItsAddressIsNotProtected()
        {
            // The delivery of a webhook always uses a protected transport. The endpoint is
            // refused before the remote service is contacted.
            var factory = new NotificationTransportFactory();
            NotificationTransportBinding binding = factory.Bind("flexget_webhook", Via("notify:\n      entries:\n        via:\n          - flexget_webhook:\n              url: 'http://hook.invalid/notify'\n"));
            Assert.Null(binding.Transport);
            Assert.Equal(NotificationStatus.Unsupported, binding.Status);
            Assert.Equal("notification-webhook-tls-required", binding.Code);
        }

        [Fact]
        public async Task AnUnusableConfigurationIsReportedAsUnsupportedAndNeverAsDelivered()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      unknown:\n        via:\n          - email:\n              to: someone@example.com\n");
            var outcomes = await service.Deliver(configuration, new NotificationContext("fixture_task", []), default);
            var outcome = Assert.Single(outcomes);
            Assert.Equal(NotificationStatus.Unsupported, outcome.Status);
            Assert.Equal("notification-configuration-invalid", outcome.Code);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public async Task OneMessageIsDeliveredForEverySelectedEntry()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        title: '{{title}}'\n        via:\n          - email:\n              to: someone@example.com\n");
            var context = new NotificationContext("fixture_task",
            [
                new("E1", "Show S01E01 1080p", "accepted", "submitted"),
                new("E2", "Show S01E02 1080p", "accepted", "submitted")
            ]);
            var outcomes = await service.Deliver(configuration, context, default);
            Assert.Equal(2, outcomes.Count);
            Assert.All(outcomes, outcome => Assert.Equal(NotificationStatus.Delivered, outcome.Status));
            Assert.Equal(["E1", "E2"], transport.Requests.Select(request => request.EntryId));
            Assert.Equal(["Show S01E01 1080p", "Show S01E02 1080p"], transport.Requests.Select(request => request.Title));
        }

        [Fact]
        public async Task AMessageWithoutAMatchingEntryIsSkipped()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n");
            var context = new NotificationContext("fixture_task", [new("E1", "Show S01E01 1080p", "rejected", "filtered-out")]);
            var outcomes = await service.Deliver(configuration, context, default);
            var outcome = Assert.Single(outcomes);
            Assert.Equal(NotificationStatus.Skipped, outcome.Status);
            Assert.Equal("notification-no-matching-entries", outcome.Code);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public async Task TheTaskSectionIsSkippedWhenNoEntryWasAcceptedOrFailed()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      task:\n        via:\n          - email:\n              to: someone@example.com\n");
            var context = new NotificationContext("fixture_task", [new("E1", "Show S01E01 1080p", "rejected", "filtered-out")]);
            var outcomes = await service.Deliver(configuration, context, default);
            var outcome = Assert.Single(outcomes);
            Assert.Equal(NotificationStatus.Skipped, outcome.Status);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public async Task TheTaskSectionIsDeliveredWhenAnEntryFailed()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      task:\n        via:\n          - email:\n              to: someone@example.com\n");
            var context = new NotificationContext("fixture_task", [new("E1", "Show S01E01 1080p", "accepted", "failed")]);
            var outcomes = await service.Deliver(configuration, context, default);
            var outcome = Assert.Single(outcomes);
            Assert.Equal(NotificationStatus.Delivered, outcome.Status);
            Assert.Single(transport.Requests);
        }

        [Fact]
        public async Task TheAbortSectionIsReportedAndNeverDelivered()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      abort:\n        via:\n          - email:\n              to: someone@example.com\n");
            Assert.True(configuration.AbortRequested);
            var outcomes = await service.Deliver(configuration, new NotificationContext("fixture_task", []), default);
            var outcome = Assert.Single(outcomes);
            Assert.Equal(NotificationStatus.Unsupported, outcome.Status);
            Assert.Equal("notification-abort-unsupported", outcome.Code);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public async Task ACancelledDeliveryIsNeverReportedAsDelivered()
        {
            var transport = new FakeTransport(_ => throw new OperationCanceledException());
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n");
            var context = new NotificationContext("fixture_task", [new("E1", "Show S01E01 1080p", "accepted", "submitted")]);
            var outcomes = await service.Deliver(configuration, context, default);
            var outcome = Assert.Single(outcomes);
            Assert.Equal(NotificationStatus.Failed, outcome.Status);
            Assert.Equal("notification-cancelled", outcome.Code);
        }

        [Fact]
        public async Task AFailingTransportIsReportedAndTheRemainingMessagesAreStillDelivered()
        {
            var transport = new FakeTransport(request => request.EntryId == "E1"
                ? new NotificationTransportResult(NotificationStatus.Failed, "notification-smtp-connection-failed")
                : NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n          - email:\n              to: someone@example.com\n");
            var context = new NotificationContext("fixture_task",
            [
                new("E1", "Show S01E01 1080p", "accepted", "submitted"),
                new("E2", "Show S01E02 1080p", "accepted", "submitted")
            ]);
            var outcomes = await service.Deliver(configuration, context, default);
            Assert.Equal(2, outcomes.Count);
            Assert.Equal(NotificationStatus.Failed, outcomes[0].Status);
            Assert.Equal("notification-smtp-connection-failed", outcomes[0].Code);
            Assert.Equal(NotificationStatus.Delivered, outcomes[1].Status);
        }

        [Fact]
        public async Task AnUnsupportedNotifierNeverHidesTheOutcomeOfAnotherNotifierOfTheSection()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new NamedFactory(transport, "email"));
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n          - telegram:\n              to: someone@example.com\n          - email:\n              to: someone@example.com\n");
            var context = new NotificationContext("fixture_task", [new("E1", "Show S01E01 1080p", "accepted", "submitted")]);
            var outcomes = await service.Deliver(configuration, context, default);
            // Every notifier of the section is reported on its own.
            Assert.Equal(2, outcomes.Count);
            Assert.Equal("entries.0", outcomes[0].Identity);
            Assert.Equal(NotificationStatus.Unsupported, outcomes[0].Status);
            Assert.Equal("notification-mechanism-unsupported", outcomes[0].Code);
            Assert.Equal("entries.1", outcomes[1].Identity);
            Assert.Equal(NotificationStatus.Delivered, outcomes[1].Status);
            Assert.Null(outcomes[1].Code);
        }

        [Fact]
        public async Task ATemplateFailureNeverHidesTheOutcomeOfAnotherNotifierOfTheSection()
        {
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        title: '{% if %}'\n        via:\n          - email:\n              to: someone@example.com\n          - flexget_webhook:\n              url: 'https://hook.invalid/notify'\n");
            var context = new NotificationContext("fixture_task", [new("E1", "Show S01E01 1080p", "accepted", "submitted")]);
            var outcomes = await service.Deliver(configuration, context, default);
            // The template of the section cannot be rendered, so no message is sent, and every
            // notifier of the section is reported on its own.
            Assert.Equal(2, outcomes.Count);
            Assert.Equal("entries.0", outcomes[0].Identity);
            Assert.Equal(NotificationStatus.Unsupported, outcomes[0].Status);
            Assert.Equal("notification-template-unsupported", outcomes[0].Code);
            Assert.Equal("entries.1", outcomes[1].Identity);
            Assert.Equal(NotificationStatus.Unsupported, outcomes[1].Status);
            Assert.Equal("notification-template-unsupported", outcomes[1].Code);
            Assert.Empty(transport.Requests);
        }

        [Fact]
        public void ASectionWithMoreNotifiersThanTheBoundIsRefused()
        {
            // The bound of the notifiers of one section is the bound of the outcome count: the
            // server refuses a configuration that could never produce a valid receipt.
            string via = string.Concat(Enumerable.Range(0, NotificationLimits.MaximumNotifiersPerSection + 1)
                .Select(_ => "          - email:\n              to: someone@example.com\n"));
            Assert.Equal("notification-configuration-invalid", Read("notify:\n      entries:\n        via:\n" + via).Code);
        }

        [Fact]
        public async Task TheLargestSupportedResultSetIsPlanned()
        {
            // The bound of the outcomes is derived from the bound of the entries and from the
            // bound of the notifiers of a section. The client of the contract uses the same
            // number, so a receipt that the server produces is a receipt that the client
            // accepts.
            var transport = new FakeTransport(_ => NotificationTransportResult.Delivered);
            var service = new NotificationService(new FakeFactory(transport));
            string via = string.Concat(Enumerable.Range(0, NotificationLimits.MaximumNotifiersPerSection)
                .Select(_ => "          - email:\n              to: someone@example.com\n"));
            NotificationConfiguration configuration = Read("notify:\n      entries:\n        via:\n" + via +
                "      task:\n        via:\n" + via + "      abort:\n        via:\n" + via);
            Assert.Null(configuration.Code);
            var context = new NotificationContext("fixture_task",
                [.. Enumerable.Range(1, NotificationLimits.MaximumEntriesPerExecution)
                    .Select(index => new NotificationEntry($"E{index}", $"Show S01E{index:00} 1080p", "accepted", "submitted"))]);
            var outcomes = await service.Deliver(configuration, context, default);
            // The largest result set of the contract is planned and it is exactly the bound.
            Assert.Equal(FlexGet.Rss.RssLimits.FeedEntries, NotificationLimits.MaximumEntriesPerExecution);
            Assert.Equal(4016, NotificationLimits.MaximumOutcomes);
            Assert.Equal(NotificationLimits.MaximumOutcomes, outcomes.Count);
        }

        /// <summary>
        /// A local mail server that only counts the connections it accepts. A refused
        /// configuration must never reach it, so the counter stays at zero.
        /// </summary>
        private sealed class CountingSmtp : IAsyncDisposable
        {
            private readonly TcpListener listener;
            private readonly CancellationTokenSource stop = new();
            private int connections;

            public int Port { get; }

            /// <summary>The number of connections the server accepted.</summary>
            public int Connections { get { lock (this) return connections; } }

            public CountingSmtp()
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _ = Task.Run(Accept);
            }

            private async Task Accept()
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                        lock (this) connections++;
                        client.Dispose();
                    }
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { }
            }

            public async ValueTask DisposeAsync()
            {
                await stop.CancelAsync();
                listener.Stop();
                stop.Dispose();
            }
        }

        /// <summary>A transport that records every message it receives.</summary>
        private sealed class FakeTransport(Func<NotificationRequest, NotificationTransportResult> onDeliver) : INotificationTransport
        {
            public string Mechanism => "email";
            public List<NotificationRequest> Requests { get; } = [];
            public Task<NotificationTransportResult> Deliver(NotificationRequest request, CancellationToken cancellation)
            {
                Requests.Add(request);
                return Task.FromResult(onDeliver(request));
            }
        }

        /// <summary>A factory that binds every mechanism to the same transport.</summary>
        private sealed class FakeFactory(INotificationTransport transport) : INotificationTransportFactory
        {
            public NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration) =>
                new(transport, NotificationStatus.Delivered);
        }

        /// <summary>A factory that binds the named mechanisms and refuses every other one.</summary>
        private sealed class NamedFactory(INotificationTransport transport, params string[] supported) : INotificationTransportFactory
        {
            public NotificationTransportBinding Bind(string mechanism, ConfigurationValue configuration) =>
                supported.Contains(mechanism)
                    ? new NotificationTransportBinding(transport, NotificationStatus.Delivered)
                    : new NotificationTransportBinding(null, NotificationStatus.Unsupported, "notification-mechanism-unsupported");
        }
    }
}
