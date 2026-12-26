namespace FlexGet.Api.Execution
{
    public sealed record ManualDestination(string Category, string? Path);
    public sealed record ManualTorrentPlan(string Id, DateTimeOffset ExpiresAt, TorrentClassification Classification, string? SelectedKind, string? DestinationCategory, string? Destination, ManualDestination[] Destinations, bool RequiresCategoryChoice, bool Enabled, string PayloadKind)
    {
        /// <summary>Why this preview cannot be submitted now, or null. Confirmation decides again.</summary>
        public string? Restriction { get; init; }
    }
    internal sealed record PrivateManualPlan(string Owner, ITorrentPayload Payload, string Fingerprint, ManualTorrentPlan Public, bool UserSelected)
    {
        /// <summary>What the names say by themselves, before any series of the owner is considered.</summary>
        public required TorrentClassification Detected { get; init; }
        /// <summary>The verified sequence release of the simulated entry this addition was opened from.</summary>
        public ReleaseIdentity? Expected { get; init; }
        /// <summary>The payload is a verified sequence release, and is added as that or not at all.</summary>
        public bool SequenceOnly { get; init; }
        public override string ToString() => "PrivateManualPlan";
    }
}
