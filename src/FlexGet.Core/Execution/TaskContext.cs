namespace FlexGet.Core.Execution
{
    public sealed class TaskContext
    {
        private readonly List<Entry> _entries = [];
        public TaskContext(string taskName, bool dryRun = true)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskName);
            TaskName = taskName;
            DryRun = dryRun;
        }

        public string TaskName { get; }
        public bool DryRun { get; }
        public IReadOnlyList<Entry> Entries => _entries;
        public IEnumerable<Entry> UndecidedEntries => _entries.Where(e => e.State == EntryState.Undecided);
        public IEnumerable<Entry> AcceptedEntries => _entries.Where(e => e.State == EntryState.Accepted);
        public IEnumerable<Entry> RejectedEntries => _entries.Where(e => e.State == EntryState.Rejected);

        public void Add(Entry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (_entries.Contains(entry)) throw new InvalidOperationException("Entry already belongs to this task.");
            _entries.Add(entry);
        }
    }
}
