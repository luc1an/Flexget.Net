namespace FlexGet.SeriesParsing;

/// <summary>Invocation-local parsing with a stable, one-based source candidate ordinal.</summary>
public delegate SeriesParseResult SeriesCandidateParser(int ordinal, string? title, string? name,
    SeriesParseOptions? options, SeriesParseLimits? limits, CancellationToken cancellation);
