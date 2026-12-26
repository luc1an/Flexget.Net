using System.Text;
using System.Security.Cryptography;
using FlexGet.ConfigurationPreview;
using FlexGet.TemplateCompiler;
using YamlDotNet.Core;

namespace FlexGet.Api.Configuration
{
    /// <summary>Projects task/plugin names only; never serializes configuration values.</summary>
    public sealed class ConfiguredTaskReader(IConfiguration configuration, ImportedSources? sources = null)
    {
        public IReadOnlyList<ConfiguredTask> Read()
        {
            using var lease = sources?.Acquire();
            var path = lease is null ? configuration["FLEXGET_CONFIG_PATH"] : lease.ConfigurationPath;
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("Set FLEXGET_CONFIG_PATH to a FlexGet YAML file.");
            using var file = File.OpenRead(path);
            if (file.Length > TaskYamlMetadata.MaximumBytes) throw InvalidYaml();
            using var reader = new StreamReader(file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            var buffer = new char[TaskYamlMetadata.MaximumBytes + 1];
            try
            {
                var count = reader.ReadBlock(buffer, 0, buffer.Length);
                if (count > TaskYamlMetadata.MaximumBytes) throw InvalidYaml();
                return ReadSnapshot(new string(buffer, 0, count).TrimStart('\uFEFF'));
            }
            catch (YamlException) { throw InvalidYaml(); }
            catch (DecoderFallbackException) { throw InvalidYaml(); }
            catch (ArgumentException) { throw InvalidYaml(); }
        }

        internal static InvalidDataException InvalidYaml() => new("Invalid FlexGet YAML task configuration.");
        /// <summary>Expanded task configuration for the existing simulation and execution paths.</summary>
        internal static ConfigurationValue Expand(string yaml, string taskId, CancellationToken cancellation) =>
            TaskPreviewReader.Select(yaml, taskId, cancellation).Expansion.Configuration
                ?? throw new InvalidDataException("Task configuration could not be expanded.");

        /// <summary>
        /// The current authoritative configuration of a named task. It reports why the
        /// configuration cannot be used instead of returning null, so that an unusable
        /// configuration can never be mistaken for a configuration without notification
        /// requirements. It never throws for an unusable configuration: the caller decides
        /// what an unreadable configuration means.
        /// </summary>
        internal static (TaskConfigurationAvailability Availability, ConfigurationValue? Configuration) ReadCurrentTask(string? path, string task, CancellationToken cancellation)
        {
            var snapshot = ReadCurrentTaskSnapshot(path, task, cancellation);
            return (snapshot.Availability, snapshot.Configuration);
        }

        /// <summary>Configuration and exact-byte fingerprint from one bounded file read.</summary>
        internal static (TaskConfigurationAvailability Availability, ConfigurationValue? Configuration, string? Fingerprint) ReadCurrentTaskSnapshot(string? path, string task, CancellationToken cancellation)
        {
            // A missing or empty path is not a configuration without notifications.
            if (string.IsNullOrWhiteSpace(path)) return (TaskConfigurationAvailability.PathMissing, null, null);
            string yaml;
            string fingerprint;
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length > TaskYamlMetadata.MaximumBytes) return (TaskConfigurationAvailability.Unreadable, null, null);
                var buffer = new byte[TaskYamlMetadata.MaximumBytes + 1];
                var count = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                if (count > TaskYamlMetadata.MaximumBytes) return (TaskConfigurationAvailability.Unreadable, null, null);
                yaml = new UTF8Encoding(false, true).GetString(buffer, 0, count).TrimStart('\uFEFF');
                fingerprint = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, count)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
            {
                return (TaskConfigurationAvailability.Unreadable, null, null);
            }
            IReadOnlyList<ConfiguredTask> tasks;
            try
            {
                tasks = ReadSnapshot(yaml);
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or YamlException or DecoderFallbackException)
            {
                return (TaskConfigurationAvailability.Unreadable, null, null);
            }
            int index = tasks.ToList().FindIndex(t => t.Name == task);
            if (index < 0) return (TaskConfigurationAvailability.TaskMissing, null, null);
            try
            {
                // The expansion includes the inherited templates of the task.
                return (TaskConfigurationAvailability.Available, Expand(yaml, "T" + (index + 1), cancellation), fingerprint);
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException or KeyNotFoundException or YamlException or DecoderFallbackException)
            {
                return (TaskConfigurationAvailability.ExpansionFailed, null, null);
            }
        }

        internal static IReadOnlyList<ConfiguredTask> ReadSnapshot(string yaml)
        {
            try { return TaskYamlMetadata.Read(yaml); }
            catch (YamlException) { throw InvalidYaml(); }
            catch (ArgumentException) { throw InvalidYaml(); }
        }
    }

    public sealed record ConfiguredTask(string Name, string[] Plugins);

    /// <summary>
    /// Why the current authoritative configuration cannot authorize an execution. Every value
    /// except <see cref="TaskConfigurationAvailability.Available"/> fails closed: an unusable
    /// configuration is never treated as a configuration without requirements.
    /// </summary>
    internal enum TaskConfigurationAvailability
    {
        /// <summary>The configuration was read, parsed and the requested task was expanded.</summary>
        Available,
        /// <summary>No configuration path is configured.</summary>
        PathMissing,
        /// <summary>The configuration file is missing, unreadable or not valid YAML.</summary>
        Unreadable,
        /// <summary>The configuration does not contain the requested task.</summary>
        TaskMissing,
        /// <summary>The task exists but cannot be expanded, for example through a broken template.</summary>
        ExpansionFailed
    }
}
