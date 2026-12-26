using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FlexGet.Core.Execution;
using FlexGet.StatefulCompatibility;
using FlexGet.Quality;

namespace FlexGet.DecisionPreview
{
    /// <summary>Strict private local-fixture wire format, not an application endpoint contract.</summary>
    public static class PreviewInputJson
    {
        public static CapturedInput ReadInput(string json)
        {
            try
            {
                var dto = ReadDocument<InputDto>(json);
                if (dto.Profile != "captured-preview-v1" || dto.Entries is null || dto.Entries.Length > 256) throw new InvalidDataException();
                return new(dto.Entries.Select(entry => new CapturedEntry(entry.Title, entry.Url, entry.Quality, entry.Files,
                    entry.Metadata?.ToDictionary(pair => pair.Key, pair => pair.Value.ValueKind switch
                    {
                        JsonValueKind.String => StateAtom.From(pair.Value.GetString()!),
                        JsonValueKind.Number when pair.Value.TryGetInt64(out var number) => StateAtom.From(number),
                        _ => throw new InvalidDataException()
                    }, StringComparer.Ordinal), entry.InitialDecision, entry.Immortal, entry.OriginalUrl, entry.OriginalTitle)));
            }
            catch { throw new InvalidDataException("Invalid captured preview input."); }
        }
        public static SyntheticState ReadState(string json)
        {
            try
            {
                var dto = ReadDocument<StateDto>(json);
                if (dto.Profile != "synthetic-preview-state-v1" || (dto.Seen?.Length ?? 0) + (dto.Failures?.Length ?? 0) + (dto.EpisodeAcceptance?.Releases.Length ?? 0) + (dto.SeriesHistories?.Sum(h => h.Releases.Length) ?? 0) > 4096 || (dto.SeriesHistories?.Length ?? 0) > 256) throw new InvalidDataException();
                var episode = dto.EpisodeAcceptance;
                if (episode is not null && episode.Profile != "complete-single-series-episodes-v1") throw new InvalidDataException();
                return new("preview-state-v1", dto.Complete,
                    dto.Seen?.Select(r => new SeenRecord(r.Id, r.OwnerId, r.TaskId, r.Local, r.Field, r.Value, r.Added is null ? null : Clock(r.Added))),
                    dto.Failures?.Select(r => new FailureRecord(r.Id, r.Title, r.OriginalUrl, r.Count, r.RetryAt is null ? null : Clock(r.RetryAt))),
                    episodeAcceptance: episode is null ? null : History(episode), seriesHistories: dto.SeriesHistories?.Select(History));
                static EpisodeAcceptanceSnapshot History(EpisodeSnapshotDto e)
                {
                    if (e.Profile != "complete-single-series-episodes-v1") throw new InvalidDataException();
                    return new(e.SeriesName, e.Complete, e.BeginAbsent, e.SeasonPacksAbsent,
                        e.Releases.Select(r => new EpisodeHistoryRecord(r.Id, r.Identifier,
                            r.Quality == "unknown" ? OfflineQuality.ParseTitle("").Value! : OfflineQuality.ParseDescription(r.Quality).Value ?? throw new InvalidDataException(),
                            r.ProperCount, r.Downloaded)), e.BeginIdentifier);
                }

            }
            catch { throw new InvalidDataException("Invalid synthetic preview state."); }
        }
        public static DateTimeOffset Clock(string text)
        {
            if (!Regex.IsMatch(text, "(Z|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) ||
                !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock) || clock.Ticks % 10 != 0)
                throw new InvalidDataException("Invalid explicit preview clock.");
            return clock.ToUniversalTime();
        }
        internal static T ReadDocument<T>(string json)
        {
            if (Encoding.UTF8.GetByteCount(json) > 1_048_576) throw new InvalidDataException();
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            Unique(document.RootElement);
            return JsonSerializer.Deserialize<T>(json, Options()) ?? throw new InvalidDataException();
        }
        private static void Unique(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in value.EnumerateObject()) { if (!seen.Add(pair.Name)) throw new InvalidDataException(); Unique(pair.Value); }
            }
            else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Unique(item);
        }
        private static JsonSerializerOptions Options() => new(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            MaxDepth = 32,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
        };
        private sealed record InputDto(string Profile, EntryDto[] Entries);
        private sealed record EntryDto(string? Title = null, string? Url = null, string? Quality = null,
            string[]? Files = null, Dictionary<string, JsonElement>? Metadata = null,
            EntryState InitialDecision = EntryState.Undecided, bool Immortal = false, string? OriginalUrl = null, string? OriginalTitle = null);
        private sealed record StateDto(string Profile, bool Complete, SeenDto[]? Seen = null, FailureDto[]? Failures = null,
            EpisodeSnapshotDto? EpisodeAcceptance = null, EpisodeSnapshotDto[]? SeriesHistories = null);
        private sealed record EpisodeSnapshotDto(string Profile, string SeriesName, bool Complete, bool BeginAbsent, bool SeasonPacksAbsent, EpisodeReleaseDto[] Releases, string? BeginIdentifier = null);
        private sealed record EpisodeReleaseDto(string Id, string Identifier, string Quality, int ProperCount, bool Downloaded);
        private sealed record SeenDto(string Id, string OwnerId, string? TaskId, bool? Local, string Field, string? Value, string? Added = null);
        private sealed record FailureDto(string Id, string Title, string OriginalUrl, int Count, string? RetryAt = null);
    }
}
