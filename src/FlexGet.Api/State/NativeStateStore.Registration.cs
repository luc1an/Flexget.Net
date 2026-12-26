using FlexGet.Api.Series;
using Microsoft.Data.Sqlite;

namespace FlexGet.Api.State;

public sealed partial class NativeStateStore
{
    /// <summary>
    /// Identity and informational task associations in one existing state transaction.
    /// The caller holds the production pairing/import/authority mutation boundary.
    /// No aliases or history fields are installed from configuration.
    /// </summary>
    internal NativeSeriesRecord RegisterConfiguredSeries(string owner, string name, string[] names, string[] tasks,
        CancellationToken cancellation = default)
    {
        RequireOwner(owner);
        name = RequireName(name, "series name");
        if (names.Length is 0 or > MaximumSeriesAliases || tasks.Length is 0 or > MaximumSeriesTasks ||
            tasks.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > MaximumTaskLength))
            throw new NativeSeriesConflictException("Unsupported registration scope.");
        var normalized = SeriesReader.NormalizeName(name);
        if (normalized.Length == 0) throw new NativeSeriesConflictException("Empty normalized name.");
        var normalizedNames = names.Append(name).Select(n => SeriesReader.NormalizeName(RequireName(n, "series name")))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (normalizedNames.Any(n => n.Length == 0)) throw new NativeSeriesConflictException("Empty normalized name.");
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        NativeSeriesRecord? Resolve(string n)
        {
            var direct = FindSeries(db, tx, owner, n);
            var alias = AliasOwner(db, tx, owner, n);
            if (alias is not null && (direct is not null && alias != direct.Id || FindSeriesById(db, tx, owner, alias) is null))
                throw new NativeSeriesConflictException("Contradictory identity.");
            return direct ?? (alias is null ? null : FindSeriesById(db, tx, owner, alias));
        }
        var existing = Resolve(normalized);
        if (normalizedNames.Select(Resolve).OfType<NativeSeriesRecord>().Any(r => r.Id != existing?.Id))
            throw new NativeSeriesConflictException("Contradictory identity.");
        if (existing is not null && IsFrozen(db, tx, owner, existing.Id)) throw new NativeSeriesFrozenException();
        cancellation.ThrowIfCancellationRequested();
        var series = existing ?? RegisterSeries(db, tx, owner, name, normalized, NativeIdentification.Auto, "configured");
        int changed = 0;
        foreach (var task in tasks.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            changed += WriteSeriesTask(db, tx, owner, series.Id, task, present: true);
        }
        if (changed > 0) AdvanceRevision(db, tx, owner, timeProvider.GetUtcNow());
        cancellation.ThrowIfCancellationRequested();
        tx.Commit();
        return series;
    }
}
