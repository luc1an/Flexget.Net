using System.Reflection;
using System.Globalization;

namespace FlexGet.Api
{
    public sealed record BuildInformation(string ApplicationVersion, string Commit, string ShortCommit, string Branch,
        string? BuildDate, string UpstreamReferenceVersion)
    {
        public static BuildInformation Current { get; } = Read();
        private static BuildInformation Read()
        {
            var metadata = typeof(BuildInformation).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .ToDictionary(a => a.Key, a => a.Value);
            string Value(string key) => metadata.GetValueOrDefault(key) ?? "unknown";
            var commit = Value("BuildCommit");
            var date = Value("BuildDate");
            return new(Value("ApplicationVersion"), commit, commit == "unknown" ? commit : commit[..7], Value("BuildBranch"),
                DateTimeOffset.TryParseExact(date, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _) ? date : null,
                Value("UpstreamReferenceVersion"));
        }
    }
}
