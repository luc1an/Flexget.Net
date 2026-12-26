using FlexGet.TemplateCompiler;

namespace FlexGet.Api.Execution
{
    /// <summary>
    /// The origin of a task configuration compared with the operator-approved origin. It is a
    /// decision of its own: an eligibility preview reports an unapproved origin as an execution
    /// blocker instead of losing the candidate decisions of the task.
    /// </summary>
    public enum TransmissionOriginState
    {
        /// <summary>The task resolves to the operator-approved origin.</summary>
        Approved,
        /// <summary>The task resolves to a different origin than the operator approves.</summary>
        NotApproved,
        /// <summary>The Transmission configuration of the task cannot be evaluated at all.</summary>
        Unusable
    }

    /// <summary>
    /// The parsed Transmission settings of a task and the origin authorization decision.
    /// </summary>
    public sealed record TransmissionCandidate(TransmissionSettings Settings, bool OriginApproved)
    {
        public override string ToString() => "TransmissionCandidate";
    }

    public sealed record TransmissionSettings(Uri Endpoint, string? Username, string? Password, int TimeoutSeconds, string? Directory = null, bool? Paused = null, string[]? Labels = null)
    {
        /// <summary>The Transmission timeout that is used when the server does not configure one.</summary>
        private const int DefaultTimeout = 15;

        /// <summary>
        /// The configured download directory template, when the path contains a placeholder. The
        /// template is resolved per candidate; <see cref="Directory"/> stays null until then.
        /// </summary>
        public TransmissionDirectoryTemplate? DirectoryTemplate { get; init; }
        public override string ToString() => "TransmissionSettings";
        public static bool Enabled(IConfiguration config) => config["FLEXGET_TRANSMISSION_ENABLED"] == "true";

        /// <summary>
        /// The Transmission settings of a task, authorized against the operator-approved origin.
        /// Only an approved origin may receive secrets or local-network requests; a task that
        /// resolves to another origin is rejected with
        /// <see cref="ExecutionBlockers.TransmissionOriginNotApproved"/>.
        /// </summary>
        public static TransmissionSettings Read(IConfiguration config, ConfigurationValue? task = null)
        {
            var candidate = ReadCandidate(config, task);
            if (!candidate.OriginApproved)
                throw new ExecutionProblem(ExecutionBlockers.TransmissionOriginNotApproved);
            return candidate.Settings;
        }

        /// <summary>
        /// The Transmission settings of a task, validated completely against the operator-approved
        /// origin. Every configuration failure keeps its own stable code: a disabled task, an
        /// unsupported action or option, an invalid connection and an unreadable secret are never
        /// replaced by the generic origin error. An origin that is not approved is rejected with
        /// <see cref="ExecutionBlockers.TransmissionOriginNotApproved"/>.
        /// </summary>
        public static TransmissionSettings ReadApproved(IConfiguration config, ConfigurationValue? task)
        {
            TransmissionCandidate candidate;
            try
            {
                candidate = ReadCandidate(config, task);
            }
            catch (ExecutionProblem problem)
            {
                // The stable code of the configuration failure is preserved, including its status.
                throw new ExecutionProblem(problem.Message, problem.Status);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A secret that cannot be read is an unusable Transmission configuration.
                throw new ExecutionProblem("transmission-not-configured");
            }
            if (!candidate.OriginApproved)
                throw new ExecutionProblem(ExecutionBlockers.TransmissionOriginNotApproved);
            return candidate.Settings;
        }

        /// <summary>
        /// The Transmission settings of a task without the origin authorization decision. The
        /// parse and the authorization are separate: an eligibility preview keeps the complete
        /// candidate decisions of a task whose origin is not approved and reports the origin as
        /// an execution blocker. The candidate of an unapproved origin never carries credentials
        /// and never names the rejected origin as its endpoint.
        /// </summary>
        public static TransmissionCandidate ReadCandidate(IConfiguration config, ConfigurationValue? task = null)
        {
            string? Secret(string key) => config[key + "_FILE"] is { Length: > 0 } file ? File.ReadAllText(file).TrimEnd('\r', '\n') : config[key];
            if (!Uri.TryCreate(config["FLEXGET_TRANSMISSION_RPC_URL"], UriKind.Absolute, out var approved))
                throw new ExecutionProblem("transmission-not-configured");
            Validate(approved);
            string? username = null, password = null, directory = null;
            bool? paused = null;
            string[] labels = [];
            var endpoint = approved;
            if (task is not null)
            {
                if (!task.Mapping.TryGetValue("transmission", out var options))
                    throw new ExecutionProblem("transmission-task-not-configured");
                if (options.Kind == ConfigurationValueKind.Boolean)
                {
                    if (options.BooleanValue != true)
                        throw new ExecutionProblem("transmission-task-disabled");
                }
                else
                {
                    if (options.Kind != ConfigurationValueKind.Mapping || options.Mapping.Keys.Any(k => k is not ("enabled" or "host" or "port" or "username" or "password" or "action" or "path" or "add_paused" or "labels")))
                        throw new ExecutionProblem("transmission-options-unsupported");
                    var map = options.Mapping;
                    string? Text(string key) => !map.TryGetValue(key, out var v) ? null : v.Kind == ConfigurationValueKind.String ? v.StringValue : throw new ExecutionProblem("transmission-options-unsupported");
                    bool? Flag(string key) => !map.TryGetValue(key, out var v) ? null : v.Kind == ConfigurationValueKind.Boolean ? v.BooleanValue : throw new ExecutionProblem("transmission-options-unsupported");
                    if (Flag("enabled") == false)
                        throw new ExecutionProblem("transmission-task-disabled");
                    if (Text("action") is { } action && action != "add")
                        throw new ExecutionProblem("transmission-action-unsupported");
                    if (Text("host") is { } host)
                    {
                        if (!Uri.TryCreate(host.Contains("://", StringComparison.Ordinal) ? host : "http://" + host, UriKind.Absolute, out var uri))
                            throw new ExecutionProblem("transmission-connection-invalid");
                        var b = new UriBuilder(uri);
                        if (b.Path == "/")
                            b.Path = "/transmission/rpc";
                        else if (b.Path.EndsWith('/'))
                            b.Path += "rpc";
                        var authority = uri.OriginalString[(uri.OriginalString.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/', '?', '#')[0];
                        if (!System.Text.RegularExpressions.Regex.IsMatch(authority, @":\d+$"))
                            b.Port = 9091;
                        endpoint = b.Uri;
                    }

                    if (map.TryGetValue("port", out var port))
                    {
                        if (port.Kind != ConfigurationValueKind.Integer || port.IntegerValue is not (>= 1 and <= 65535))
                            throw new ExecutionProblem("transmission-connection-invalid");
                        endpoint = new UriBuilder(endpoint)
                        {
                            Port = (int)port.IntegerValue.Value
                        }.Uri;
                    }

                    username = Text("username") ?? username;
                    password = Text("password") ?? password;
                    directory = Text("path");
                    if (directory == "")
                        directory = null;
                    paused = Flag("add_paused");
                    if (map.TryGetValue("labels", out var value))
                        labels = value.Kind == ConfigurationValueKind.String ? [value.StringValue!] : value.Kind == ConfigurationValueKind.Sequence && value.Items.All(v => v.Kind == ConfigurationValueKind.String) ? value.Items.Select(v => v.StringValue!).ToArray() : throw new ExecutionProblem("transmission-options-unsupported");
                    if (labels.Length > 32 || labels.Any(v => v.Length is 0 or > 128 || v.Contains(',') || v.Any(char.IsControl) || v.Contains("{{") || v.Contains("{%")))
                        throw new ExecutionProblem("transmission-labels-unsupported");
                    // A literal path and a template path share the same absolute-path rules. The
                    // template syntax is verified here, so a broken template never reaches a plan.
                    if (directory is not null && (directory.Length > TransmissionDirectoryTemplate.MaximumLength || directory.Any(char.IsControl) || directory.Contains("{%") || directory.StartsWith('~') || !directory.StartsWith('/')))
                        throw new ExecutionProblem("transmission-directory-unsupported");
                }
            }

            Validate(endpoint);
            // Only an operator-approved RPC origin may receive secrets or local-network requests.
            // The comparison is scheme, host and port; the path and the credentials are excluded.
            bool originApproved = endpoint.Scheme == approved.Scheme && endpoint.IdnHost == approved.IdnHost && endpoint.Port == approved.Port;
            if (!originApproved)
            {
                // The rejected origin never receives credentials and is never contacted. The
                // candidate keeps the task behavior settings and the approved origin as its
                // endpoint, so that a preview resolves destinations like every other plan.
                var (unapprovedDirectory, unapprovedTemplate) = ResolveDirectory(directory);
                return new TransmissionCandidate(
                    new TransmissionSettings(approved, null, null, DefaultTimeout, unapprovedDirectory, paused, labels.Distinct().ToArray()) { DirectoryTemplate = unapprovedTemplate },
                    false);
            }
            username ??= Secret("FLEXGET_TRANSMISSION_USERNAME");
            password ??= Secret("FLEXGET_TRANSMISSION_PASSWORD");
            int timeout = DefaultTimeout;
            if (config["FLEXGET_TRANSMISSION_TIMEOUT_SECONDS"] is { } raw && (!int.TryParse(raw, out timeout) || timeout is < 1 or > 120))
                throw new ExecutionProblem("transmission-timeout-invalid");
            if ((username?.Length ?? 0) > 4096 || (password?.Length ?? 0) > 4096 || username?.Contains(':') == true)
                throw new ExecutionProblem("transmission-credentials-invalid");
            if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password))
            {
                username = null;
                password = null;
            }

            var (resolved, template) = ResolveDirectory(directory);
            return new TransmissionCandidate(
                new TransmissionSettings(endpoint, username, password, timeout, resolved, paused, labels.Distinct().ToArray()) { DirectoryTemplate = template },
                true);
        }

        /// <summary>
        /// The origin of a task compared with the operator-approved origin. It never throws: a
        /// Transmission configuration that cannot be evaluated is
        /// <see cref="TransmissionOriginState.Unusable"/> and the caller decides what an unusable
        /// configuration means.
        /// <para>
        /// <see cref="TransmissionOriginState.Unusable"/> is a classification, never an
        /// authorization. A guard that admits an execution must reject it with the stable code of
        /// the configuration failure, which only <see cref="ReadApproved"/> provides.
        /// </para>
        /// </summary>
        public static TransmissionOriginState OriginState(IConfiguration config, ConfigurationValue? task)
        {
            try
            {
                var candidate = ReadCandidate(config, task);
                return candidate.OriginApproved ? TransmissionOriginState.Approved : TransmissionOriginState.NotApproved;
            }
            catch (Exception e) when (e is ExecutionProblem or IOException or UnauthorizedAccessException)
            {
                return TransmissionOriginState.Unusable;
            }
        }

        /// <summary>
        /// The literal directory of a candidate and its template, when the path contains a
        /// placeholder. The template text itself is never sent to Transmission.
        /// </summary>
        private static (string? Directory, TransmissionDirectoryTemplate? Template) ResolveDirectory(string? directory)
        {
            if (directory is null)
                return (null, null);
            directory = directory.TrimEnd('/');
            if (directory.Length == 0)
                directory = "/";
            var template = TransmissionDirectoryTemplate.Parse(directory);
            return (template is null ? directory : null, template);
        }

        private static void Validate(Uri endpoint)
        {
            if (endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.Query.Length != 0 || endpoint.AbsoluteUri.Length > 4096)
                throw new ExecutionProblem("transmission-connection-invalid");
        }
    }
}
