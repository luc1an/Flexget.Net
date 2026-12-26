using System.Text.Json;
using FlexGet.ConfigurationPreview;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class ConfigurationPreviewTests
    {
        [Fact]
        public void TwoTasksAndTemplatesAreOpaque()
        {
            const string yaml = """
                tasks:
                  private_movie:
                    rss: https://example.invalid/?token=SECRET123
                    template: movie_defaults
                  private_series:
                    template: [series_defaults, missing_private]
                templates:
                  movie_defaults:
                    transmission:
                      password: SECRET456
                  series_defaults:
                    quality: 1080p
                """;
            var report = TaskPreviewReader.Preview(yaml);
            Assert.Equal(2, report.TaskCount);
            Assert.Equal(2, report.TemplateCount);
            Assert.Equal(new[] { "P1" }, report.Tasks[0].AppliedTemplateIds);
            Assert.Equal("Invalid", report.Tasks[1].ExpansionStatus);
            Assert.Contains("transmission", report.Tasks[0].EffectivePlugins);
            Assert.Contains("missing-template-reference", report.Tasks[1].Blockers);
            Assert.False(report.TemplateExpansionVerified);
            var serialized = JsonSerializer.Serialize(report);
            foreach (var secret in new[] { "private_movie", "private_series", "movie_defaults",
                         "series_defaults", "missing_private", "SECRET123", "SECRET456" })
                Assert.DoesNotContain(secret, serialized);
        }

        [Fact]
        public void NestedTemplatesAreExpanded()
        {
            const string yaml = """
                tasks:
                  job:
                    template: outer
                templates:
                  outer:
                    template: inner
                  inner:
                    quality: 1080p
                """;
            var task = Assert.Single(TaskPreviewReader.Preview(yaml).Tasks);
            Assert.True(task.TemplateExpanded);
            Assert.Contains("quality", task.EffectivePlugins);
        }

        [Fact]
        public void GlobalTemplateIsDiscoveredWithoutExpandingValues()
        {
            const string yaml = """
                tasks:
                  job:
                    rss: https://example.invalid/private
                templates:
                  global:
                    quality: 1080p
                """;
            var task = Assert.Single(TaskPreviewReader.Preview(yaml).Tasks);
            Assert.Equal(new[] { "P1" }, task.AppliedTemplateIds);
            Assert.Contains("quality", task.EffectivePlugins);
            Assert.True(task.TemplateExpanded);
        }

        [Fact]
        public void NoGlobalSkipsGlobalTemplate()
        {
            const string yaml = """
                tasks:
                  job:
                    template: [no_global]
                templates:
                  global:
                    transmission: true
                """;
            var task = Assert.Single(TaskPreviewReader.Preview(yaml).Tasks);
            Assert.Empty(task.AppliedTemplateIds);
            Assert.Equal(new[] { "template" }, task.EffectivePlugins);
        }

        [Fact]
        public void NestedTemplateReferencesAreTraversed()
        {
            const string yaml = """
                tasks:
                  job:
                    template: outer
                templates:
                  outer:
                    template: inner
                  inner:
                    quality: 1080p
                """;
            var task = Assert.Single(TaskPreviewReader.Preview(yaml).Tasks);
            Assert.Equal(new[] { "P1", "P2" }, task.AppliedTemplateIds);
            Assert.Contains("quality", task.EffectivePlugins);
            Assert.True(task.TemplateExpanded);
        }

        [Fact]
        public void UnknownPluginNameIsNotExposed()
        {
            var report = TaskPreviewReader.Preview("tasks:\n  task:\n    private_plugin: SECRET\n");
            var json = JsonSerializer.Serialize(report);
            Assert.Contains("unknown_plugin", json);
            Assert.DoesNotContain("private_plugin", json);
            Assert.DoesNotContain("SECRET", json);
        }

        [Fact]
        public void DuplicateYamlTaskPluginIsRejected()
        {
            Assert.ThrowsAny<Exception>(() =>
                TaskPreviewReader.Preview("tasks:\n  a:\n    rss: x\n    rss: y\n"));
        }
    }
}
