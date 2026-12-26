using System.Globalization;

namespace FlexGet.SeriesParsing;

public static class SequenceIdentifier
{
    public static int? Number(string? raw) =>
        raw is { Length: > 0 and <= 32 } && raw.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0 &&
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    public static bool IsCanonical(string? raw, bool begin = false) =>
        Number(raw) is int number && (!begin || number > 0) && raw == number.ToString(CultureInfo.InvariantCulture);
}
