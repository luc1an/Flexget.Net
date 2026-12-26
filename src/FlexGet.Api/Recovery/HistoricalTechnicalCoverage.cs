namespace FlexGet.Api.Recovery;

/// <summary>
/// A server-owned, independently read source's bounded coverage claim, not client input.
/// Adapters must inspect available records, honour cancellation, and retain scope/source
/// fingerprints and contradictions. Neither directory absence nor a reason string is a
/// technical acquisition-history provider.
/// </summary>
internal sealed record TechnicalCoverage(string Channel, string Disposition, string Availability, string Scope,
    DateTimeOffset Through, string Fingerprint, string[] References, string[] Findings, string[] Contradictions);

internal interface IHistoricalTechnicalCoverage
{
    TechnicalCoverage[] Inspect(string owner, string seriesId, string[] names, DateTimeOffset cutoff, CancellationToken cancellation);
}

/// <summary>
/// Python/current ledger are inspected directly by the assessor. No independent manual,
/// external-library or other-channel archive adapter is configured by default; these
/// channels require the approved scoped attestation rather than a fake technical badge.
/// </summary>
internal sealed class NoAdditionalHistoricalCoverage : IHistoricalTechnicalCoverage
{
    public TechnicalCoverage[] Inspect(string owner, string seriesId, string[] names, DateTimeOffset cutoff, CancellationToken cancellation)
    { cancellation.ThrowIfCancellationRequested(); return []; }
}
