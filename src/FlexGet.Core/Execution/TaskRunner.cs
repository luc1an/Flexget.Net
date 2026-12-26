namespace FlexGet.Core.Execution
{
    /// <summary>
    /// Legacy trusted-callback scaffold, retained for source compatibility only.
    /// Not registered in production and not a sandbox. Use the closed TaskSimulator
    /// in FlexGet.Simulation for side-effect-free synthetic execution.
    /// </summary>
    public sealed class TaskRunner
    {
        private readonly IReadOnlyList<ITaskPlugin> _plugins;

        public TaskRunner(IEnumerable<ITaskPlugin> plugins)
        {
            ArgumentNullException.ThrowIfNull(plugins);
            _plugins = plugins.ToArray();
            if (_plugins.Any(p => p is null))
                throw new ArgumentException("Plugin collection contains null.", nameof(plugins));
            if (_plugins.GroupBy(p => (p.Phase, p.Name), new PluginIdentityComparer()).Any(g => g.Count() > 1))
                throw new ArgumentException("Duplicate plugin name within the same phase.", nameof(plugins));
        }

        public async Task<TaskContext> RunAsync(string taskName, CancellationToken cancellationToken = default)
        {
            var context = new TaskContext(taskName);
            foreach (var plugin in _plugins.Select((plugin, index) => (plugin, index))
                         .OrderBy(x => x.plugin.Phase)
                         .ThenByDescending(x => x.plugin.Priority)
                         .ThenBy(x => x.index))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await plugin.plugin.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            }
            return context;
        }

        private sealed class PluginIdentityComparer : IEqualityComparer<(TaskPhase Phase, string Name)>
        {
            public bool Equals((TaskPhase Phase, string Name) x, (TaskPhase Phase, string Name) y) =>
                x.Phase == y.Phase && StringComparer.OrdinalIgnoreCase.Equals(x.Name, y.Name);
            public int GetHashCode((TaskPhase Phase, string Name) obj) =>
                HashCode.Combine(obj.Phase, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name));
        }
    }
}
