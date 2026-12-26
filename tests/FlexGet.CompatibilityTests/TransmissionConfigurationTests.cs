using FlexGet.Api.Execution;
using FlexGet.TemplateCompiler;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class TransmissionConfigurationTests
    {
        [Fact]
        public void YamlBehaviorAndSecretsUseDocumentedPrecedenceAndOriginsAreApproved()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_TRANSMISSION_RPC_URL"] = "http://fixture.invalid:9091/transmission/rpc", ["FLEXGET_TRANSMISSION_USERNAME"] = "environment-user", ["FLEXGET_TRANSMISSION_PASSWORD"] = "environment-secret", ["FLEXGET_TRANSMISSION_PASSWORD_FILE"] = "nonexistent-unused-secret-file" }).Build();
            var task = FlexGet.ConfigurationPreview.TaskPreviewReader.Select("tasks: {task: {transmission: {username: yaml-user, password: yaml-secret, path: /series, labels: [tv], add_paused: true}}}", "T1", default).Expansion.Configuration;
            var settings = TransmissionSettings.Read(config, task); Assert.Equal("yaml-user", settings.Username); Assert.Equal("yaml-secret", settings.Password); Assert.Equal("/series", settings.Directory); Assert.True(settings.Paused); Assert.Equal(new[] { "tv" }, settings.Labels);
            task = FlexGet.ConfigurationPreview.TaskPreviewReader.Select("tasks: {task: {transmission: {host: other.invalid}}}", "T1", default).Expansion.Configuration;
            Assert.Equal("transmission-origin-not-approved", Assert.Throws<ExecutionProblem>(() => TransmissionSettings.Read(config, task)).Message);
            task = FlexGet.ConfigurationPreview.TaskPreviewReader.Select("tasks: {task: {transmission: {action: purge}}}", "T1", default).Expansion.Configuration;
            Assert.Throws<ExecutionProblem>(() => TransmissionSettings.Read(config, task));
        }

        [Theory]
        [InlineData("http://fixture.invalid:80/transmission/rpc", "http://fixture.invalid:80", 80)]
        [InlineData("https://fixture.invalid:443/transmission/rpc", "https://fixture.invalid:443", 443)]
        public void ExplicitDefaultPortsAndRootDestinationsArePreserved(string endpoint, string host, int port)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FLEXGET_TRANSMISSION_RPC_URL"] = endpoint }).Build();
            var task = FlexGet.ConfigurationPreview.TaskPreviewReader.Select("tasks: {task: {transmission: {host: '" + host + "', path: '/'}}}", "T1", default).Expansion.Configuration;
            var settings = TransmissionSettings.Read(config, task); Assert.Equal(port, settings.Endpoint.Port); Assert.Equal("/", settings.Directory); Assert.Null(settings.Username); Assert.Null(settings.Password);
        }

        private static IConfiguration Approved(string url = "http://fixture.invalid:9091/transmission/rpc") =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FLEXGET_TRANSMISSION_RPC_URL"] = url,
                ["FLEXGET_TRANSMISSION_USERNAME"] = "environment-user",
                ["FLEXGET_TRANSMISSION_PASSWORD"] = "environment-secret",
            }).Build();

        private static ConfigurationValue Expand(string yaml) =>
            FlexGet.ConfigurationPreview.TaskPreviewReader.Select(yaml, "T1", default).Expansion.Configuration!;

        [Fact]
        public void AnApprovedOriginIsAuthorizedForBothTransmissionConfigurationForms()
        {
            var config = Approved();
            var boolean = Expand("tasks: {task: {transmission: true}}");
            var mapping = Expand("tasks: {task: {transmission: {host: fixture.invalid, port: 9091}}}");
            foreach (var task in new[] { boolean, mapping })
            {
                var candidate = TransmissionSettings.ReadCandidate(config, task);
                Assert.True(candidate.OriginApproved);
                Assert.Equal("http://fixture.invalid:9091/transmission/rpc", candidate.Settings.Endpoint.AbsoluteUri);
                Assert.Equal("environment-user", candidate.Settings.Username);
                Assert.Equal("environment-secret", candidate.Settings.Password);
                Assert.Equal("http://fixture.invalid:9091/transmission/rpc", TransmissionSettings.Read(config, task).Endpoint.AbsoluteUri);
            }
        }

        [Fact]
        public void AnUnapprovedOriginKeepsTheCandidateAndNeverNamesTheRejectedOrigin()
        {
            var config = Approved();
            var task = Expand("tasks: {task: {transmission: {host: other.invalid}}}");
            var candidate = TransmissionSettings.ReadCandidate(config, task);
            Assert.False(candidate.OriginApproved);
            // The rejected origin is never the endpoint and never receives credentials.
            Assert.Equal("http://fixture.invalid:9091/transmission/rpc", candidate.Settings.Endpoint.AbsoluteUri);
            Assert.Null(candidate.Settings.Username);
            Assert.Null(candidate.Settings.Password);
            // The strict read still rejects the task.
            Assert.Equal(ExecutionBlockers.TransmissionOriginNotApproved, Assert.Throws<ExecutionProblem>(() => TransmissionSettings.Read(config, task)).Message);
            Assert.Equal("transmission-origin-not-approved", ExecutionBlockers.TransmissionOriginNotApproved);
        }

        [Fact]
        public void AnInheritedTemplateOriginDecidesTheOriginOfTheTask()
        {
            var config = Approved();
            var inherited = Expand("templates: {base: {transmission: {host: fixture.invalid, port: 9091}}}\ntasks: {task: {template: base}}");
            Assert.True(TransmissionSettings.ReadCandidate(config, inherited).OriginApproved);
            var rejected = Expand("templates: {base: {transmission: {host: other.invalid, port: 9091}}}\ntasks: {task: {template: base}}");
            Assert.False(TransmissionSettings.ReadCandidate(config, rejected).OriginApproved);
            // A task that declares its own host decides the origin again.
            var overridden = Expand("templates: {base: {transmission: {host: other.invalid, port: 9091}}}\ntasks: {task: {template: base, transmission: {host: fixture.invalid}}}");
            Assert.True(TransmissionSettings.ReadCandidate(config, overridden).OriginApproved);
        }

        [Fact]
        public void TheOriginStateDistinguishesApprovedRejectedAndUnusableConfigurations()
        {
            var config = Approved();
            Assert.Equal(TransmissionOriginState.Approved, TransmissionSettings.OriginState(config, Expand("tasks: {task: {transmission: true}}")));
            Assert.Equal(TransmissionOriginState.NotApproved, TransmissionSettings.OriginState(config, Expand("tasks: {task: {transmission: {host: other.invalid}}}")));
            // A task that disables the submission or uses unsupported options cannot be evaluated.
            Assert.Equal(TransmissionOriginState.Unusable, TransmissionSettings.OriginState(config, Expand("tasks: {task: {transmission: false}}")));
            Assert.Equal(TransmissionOriginState.Unusable, TransmissionSettings.OriginState(config, Expand("tasks: {task: {transmission: {action: purge}}}")));
            // A task without Transmission options cannot be evaluated either.
            Assert.Equal(TransmissionOriginState.Unusable, TransmissionSettings.OriginState(config, Expand("tasks: {task: {rss: 'https://fixture.invalid/feed'}}")));
        }

        [Theory]
        [InlineData("http://fixture.invalid:9092/transmission/rpc", "fixture.invalid", 9091)]
        [InlineData("https://fixture.invalid:9091/transmission/rpc", "fixture.invalid", 9091)]
        [InlineData("http://other.invalid:9091/transmission/rpc", "fixture.invalid", 9091)]
        public void OnlySchemeHostAndPortDecideTheOrigin(string approved, string host, int port)
        {
            var config = Approved(approved);
            var task = Expand("tasks: {task: {transmission: {host: " + host + ", port: " + port + "}}}");
            Assert.Equal(TransmissionOriginState.NotApproved, TransmissionSettings.OriginState(config, task));
            Assert.Equal("transmission-origin-not-approved", Assert.Throws<ExecutionProblem>(() => TransmissionSettings.Read(config, task)).Message);
        }
    }
}
