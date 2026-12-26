using System.Text.Json;
using FlexGet.DecisionPreview;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class MultiSeriesPreviewTests
    {
        public static IEnumerable<object[]> Cases() => JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/multi-series-cases.json")))
            .RootElement.EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()!, c.GetRawText() });
        [Theory, MemberData(nameof(Cases))]
        public void NativeSubscriptionPreviewMatchesPinnedMethodsWithExplicitRankingPolicy(string id, string json)
        {
            _ = id; var c = JsonDocument.Parse(json).RootElement;
            var request = new DecisionPreviewRequest("T1", PreviewInputJson.ReadInput(c.GetProperty("input").GetRawText()),
                PreviewInputJson.ReadState(c.GetProperty("state").GetRawText()), PreviewInputJson.Clock(c.GetProperty("clock").GetString()!), "seen-first", preferBestSeriesRelease: true);
            var result = DecisionPreviewEngine.Preview(c.GetProperty("yaml").GetString()!, request);
            Assert.Equal(PreviewStatus.Completed, result.Status);
            Assert.Equal(c.GetProperty("expected").GetProperty("previewPolicy").EnumerateArray().Select(v => v.GetString()), result.Entries.Select(e => e.Decision.ToString()));
            // Without an upgrade rule the preview accepts exactly what pinned FlexGet accepts.
            // What FlexGet leaves undecided the preview rejects as not selected.
            if (!c.GetProperty("yaml").GetString()!.Contains("upgrade: true", StringComparison.Ordinal))
                Assert.Equal(c.GetProperty("expected").GetProperty("upstreamSuppliedOrder").EnumerateArray().Select(v => v.GetString() == "Accepted"),
                    result.Entries.Select(e => e.Decision == PreviewDecision.Accepted));
            Assert.False(result.FullRuntimeSupported); Assert.False(result.SideEffectsEnabled);
            Assert.All(result.Entries, e => Assert.NotNull(e.SeriesAssessment));
        }
    }
}
