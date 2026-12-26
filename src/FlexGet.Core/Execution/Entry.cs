namespace FlexGet.Core.Execution
{
    /// <summary>In-memory entry decisions matching FlexGet 3.22.6; no hooks or external lookups.</summary>
    public sealed class Entry
    {
        private readonly Dictionary<string, object?> _fields = new(StringComparer.Ordinal);
        public Entry(string title)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(title);
            _fields["title"] = title;
        }

        public string Title => (string)_fields["title"]!;
        public EntryState State { get; private set; } = EntryState.Undecided;
        public string? Reason { get; private set; }
        public IReadOnlyDictionary<string, object?> Fields => _fields;

        public void SetField(string name, object? value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (name == "title" && (value is not string title || string.IsNullOrWhiteSpace(title)))
                throw new ArgumentException("Entry title must be a non-empty string.", nameof(value));
            _fields[name] = value;
        }

        public bool TryGetField(string name, out object? value) => _fields.TryGetValue(name, out value);

        public void Accept(string? reason = null)
        {
            if (State is EntryState.Rejected or EntryState.Accepted) return;
            State = EntryState.Accepted;
            Reason = reason;
        }

        public void ForceReject(string? reason = null)
        {
            State = EntryState.Rejected;
            Reason = reason;
        }

        public void Reject(string? reason = null)
        {
            if (_fields.TryGetValue("immortal", out var immortal) && immortal is true) return;
            if (State == EntryState.Rejected) return;
            State = EntryState.Rejected;
            Reason = reason;
        }

        public void Fail(string? reason = null)
        {
            if (State == EntryState.Failed) return;
            State = EntryState.Failed;
            Reason = reason;
        }

        public bool RemoveField(string name)
        {
            if (name == "title") throw new ArgumentException("Entry title cannot be removed.", nameof(name));
            return _fields.Remove(name);
        }
    }
}
