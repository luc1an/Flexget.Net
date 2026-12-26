using System.Collections.Concurrent;
using NodaTime;

namespace FlexGet.Scheduling
{
    /// <summary>
    /// Resolves an explicit IANA timezone identifier to the timezone of the schedule.
    /// <para>
    /// The timezone data is the IANA database that the timezone library carries with it. The
    /// data of the host is never consulted, so a definition produces the same occurrences on
    /// every machine, and the historical transitions of the past are the transitions of the
    /// database and not the rules that the host happens to know.
    /// </para>
    /// <para>
    /// The host timezone is never used as a fallback: a schedule without an explicit timezone
    /// is refused, so the same definition produces the same occurrences on every machine.
    /// </para>
    /// </summary>
    internal static class TimeZoneResolver
    {
        /// <summary>The resolved timezones. The cache holds no unknown identifier.</summary>
        private static readonly ConcurrentDictionary<string, DateTimeZone> Resolved = new(StringComparer.Ordinal);

        /// <summary>
        /// True when the identifier names an IANA timezone that the database knows. An IANA
        /// identifier is either <c>UTC</c> or an <c>Area/Location</c> pair; a Windows identifier
        /// is refused, so a definition always names its timezone the same way.
        /// </summary>
        internal static bool IsAvailable(string? identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier)) return false;
            if (identifier.Length > ScheduleLimits.MaximumTimeZoneIdLength) return false;
            if (identifier != "UTC" && !identifier.Contains('/', StringComparison.Ordinal)) return false;
            return Resolve(identifier) is not null;
        }

        /// <summary>The timezone of the identifier, or null when the database does not know it.</summary>
        internal static DateTimeZone? Resolve(string identifier)
        {
            if (Resolved.TryGetValue(identifier, out DateTimeZone? cached)) return cached;
            DateTimeZone? zone = DateTimeZoneProviders.Tzdb.GetZoneOrNull(identifier);
            if (zone is not null) Resolved.TryAdd(identifier, zone);
            return zone;
        }

        /// <summary>
        /// The version of the timezone database that the calculations use. It names the data,
        /// never the machine.
        /// </summary>
        internal static string DatabaseVersion => DateTimeZoneProviders.Tzdb.VersionId;
    }
}
