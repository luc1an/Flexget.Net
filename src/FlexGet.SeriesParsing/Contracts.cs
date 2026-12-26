using System.Collections.ObjectModel;
using FlexGet.Quality;

namespace FlexGet.SeriesParsing
{
    public enum SeriesParseStatus { Success, NoMatch, InvalidInput, UnsupportedInput, UnsupportedDate, InvalidLimits, InputLimit, ComplexityLimit, OperationLimit, Cancelled }
    public enum SeriesIdentification { Auto, Episode, Date, Sequence, CustomId }
    public sealed record SeriesParseLimits(int MaxTitleLength = 512, int MaxNameLength = 128, int MaxOptions = 16, int MaxRegexCalls = 256, int MaxOperations = 2000000);
    public sealed record SeriesParseOptions(SeriesIdentification IdentifiedBy = SeriesIdentification.Auto,
        IReadOnlyList<string>? AlternateNames = null, bool StrictName = false, IReadOnlyList<string>? AllowGroups = null,
        bool AllowSeasonless = true, bool? DateDayFirst = null, bool? DateYearFirst = null,
        IReadOnlyList<string>? SpecialIds = null, bool PreferSpecials = false, bool AssumeSpecial = false,
        DateOnly? ReferenceDate = null)
    {
        public override string ToString() => "SeriesParseOptions";
    }
    public sealed record SeriesParseResult(SeriesParseStatus Status, SeriesIdentity? Value)
    {
        public override string ToString() => Status.ToString();
    }

    public sealed class SeriesIdentity
    {
        internal SeriesIdentity(string name, SeriesIdentification identifiedBy, string idType, int? season, int? episode,
            DateOnly? date, int? sequence, string? specialId, int episodes, bool seasonPack, bool special,
            int properCount, string? group, bool strictName, QualityValue quality)
        {
            Name = name; IdentifiedBy = identifiedBy; IdType = idType; Season = season; Episode = episode;
            EpisodeDate = date; Sequence = sequence; SpecialId = specialId; Episodes = episodes; SeasonPack = seasonPack;
            Special = special; ProperCount = properCount; Group = group; StrictName = strictName; Quality = quality;
            string[] identifiers = idType switch
            {
                "ep" when seasonPack => [$"S{season:00}"],
                "ep" => Enumerable.Range(0, episodes).Select(i => $"S{season:00}E{episode + i:00}").ToArray(),
                "date" => [date!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)],
                "sequence" => [sequence!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                _ => [specialId!]
            };
            Identifiers = Array.AsReadOnly(identifiers);
            PackIdentifier = idType == "ep" && episodes > 1 ? $"S{season:00}E{episode:00}-E{episode + episodes - 1:00}" : identifiers[0];
        }
        public string Name { get; }
        public SeriesIdentification IdentifiedBy { get; }
        public string IdType { get; }
        public int? Season { get; }
        public int? Episode { get; }
        public DateOnly? EpisodeDate { get; }
        public int? Sequence { get; }
        public string? SpecialId { get; }
        public int Episodes { get; }
        public bool SeasonPack { get; }
        public bool Special { get; }
        public int ProperCount { get; }
        public string? Group { get; }
        public bool StrictName { get; }
        public QualityValue Quality { get; }
        // SeriesParseResult.identifiers is heterogeneous upstream: sequence identifiers are integers.
        // This typed API keeps Sequence numeric and exposes normalized string identifiers explicitly.
        public ReadOnlyCollection<string> Identifiers { get; }
        public string PackIdentifier { get; }
        public override string ToString() => "SeriesIdentity";
    }
}
