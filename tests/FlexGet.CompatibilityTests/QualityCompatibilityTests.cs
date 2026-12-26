using System.Text.Json;
using FlexGet.Quality;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class QualityCompatibilityTests
    {
        public static IEnumerable<object[]> Cases()
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "quality-cases.json")));
            return document.RootElement.EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()!, c.Clone() }).ToArray();
        }

        [Theory, MemberData(nameof(Cases))]
        public void SharedExactSourceCorpus(string id, JsonElement fixture)
        {
            var actual = JsonSerializer.SerializeToElement(QualityProbe.Evaluate(fixture));
            Assert.True(JsonElement.DeepEquals(fixture.GetProperty("expected"), actual), id);
        }

        [Theory]
        [InlineData("=720p")]
        [InlineData("==720p")]
        [InlineData("720p!")]
        [InlineData("720p<")]
        [InlineData("<<<720p")]
        [InlineData("!!720p")]
        [InlineData(">720p+")]
        public void UpstreamMalformedNoOpsAreExplicitlyUnsupported(string expression)
        {
            var result = OfflineQuality.ParseRequirements(expression);
            Assert.Equal(QualityStatus.UnsupportedSyntax, result.Status);
            Assert.Null(result.Value);
        }

        [Theory]
        [InlineData(0x1f600)]
        [InlineData(0xd800)]
        [InlineData(0xdfff)]
        public void UnsupportedUtf16NeverReturnsAPartialValue(int codepoint)
        {
            string text = codepoint > 65535 ? char.ConvertFromUtf32(codepoint) : new string((char)codepoint, 1);
            Assert.Equal(QualityStatus.UnsupportedUnicode, OfflineQuality.ParseTitle(text).Status);
            Assert.Null(OfflineQuality.ParseTitle(text).Value);
            Assert.Equal(QualityStatus.UnsupportedUnicode, OfflineQuality.ParseDescription(text).Status);
            Assert.Equal(QualityStatus.UnsupportedUnicode, OfflineQuality.ParseRequirements(text).Status);
        }

        [Theory]
        [InlineData("İ")]
        [InlineData("ΣΟΣ")]
        public void NonAsciiExpressionCasingIsExplicitlyUnsupported(string text)
            => Assert.Equal(QualityStatus.UnsupportedUnicode, OfflineQuality.ParseRequirements(text).Status);

        [Fact]
        public void NullIsInvalidButEmptyDetectionIsAValidUnknown()
        {
            Assert.Equal(QualityStatus.InvalidInput, OfflineQuality.ParseTitle(null).Status);
            Assert.Equal(QualityStatus.InvalidInput, OfflineQuality.ParseDescription(null).Status);
            Assert.Equal(QualityStatus.InvalidInput, OfflineQuality.ParseRequirements(null).Status);
            var unknown = OfflineQuality.ParseTitle("").Value!;
            Assert.False(unknown.IsKnown);
            Assert.True(OfflineQuality.ParseRequirements("any").Value!.Allows(unknown));
            Assert.False(unknown.Contains(unknown));
            Assert.False(unknown.Equals(null));
        }

        [Fact]
        public void InputLengthIsBoundedBeforeParsing()
        {
            foreach (var result in new[] { OfflineQuality.ParseTitle(new string('a', 16385)).Status,
                         OfflineQuality.ParseRequirements(new string('a', 16385)).Status, OfflineQuality.ParseDescription(new string('a', 16385)).Status })
                Assert.Equal(QualityStatus.InputLimit, result);
            Assert.Equal(QualityStatus.Success, OfflineQuality.ParseTitle(new string('a', 16384)).Status);
        }

        [Theory]
        [InlineData(0, 256, 2000000)]
        [InlineData(65537, 256, 2000000)]
        [InlineData(16384, 0, 2000000)]
        [InlineData(16384, 4097, 2000000)]
        [InlineData(16384, 256, 0)]
        [InlineData(16384, 256, 10000001)]
        public void InvalidLimitsFailClosed(int length, int tokens, int operations)
        {
            var result = OfflineQuality.ParseTitle("720p", new(length, tokens, operations));
            Assert.Equal(QualityStatus.InvalidLimits, result.Status);
            Assert.Null(result.Value);
        }

        [Fact]
        public void BothConjunctionAndAlternativeComplexityAreBounded()
        {
            Assert.Equal(QualityStatus.ComplexityLimit, OfflineQuality.ParseRequirements("720p 1080p", new(MaxTokens: 1)).Status);
            Assert.Equal(QualityStatus.ComplexityLimit, OfflineQuality.ParseRequirements("720p|1080p", new(MaxTokens: 2)).Status);
            Assert.Equal(QualityStatus.ComplexityLimit, OfflineQuality.ParseDescription("720p bluray", new(MaxTokens: 1)).Status);
        }

        [Fact]
        public void OperationsAreBoundedWithoutPartialOutputs()
        {
            var result = OfflineQuality.ParseTitle("720p bluray", new(MaxOperations: 1));
            Assert.Equal(QualityStatus.OperationLimit, result.Status);
            Assert.Null(result.Value);
            Assert.Equal(QualityStatus.OperationLimit, OfflineQuality.ParseRequirements("720p", new(MaxOperations: 1)).Status);
        }

        [Fact]
        public void AllParsersHonorCancellation()
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            Assert.Equal(QualityStatus.Cancelled, OfflineQuality.ParseTitle("720p", cancellationToken: cancellation.Token).Status);
            Assert.Equal(QualityStatus.Cancelled, OfflineQuality.ParseDescription("720p", cancellationToken: cancellation.Token).Status);
            Assert.Equal(QualityStatus.Cancelled, OfflineQuality.ParseRequirements("720p", cancellationToken: cancellation.Token).Status);
        }

        [Fact]
        public void ImmutableCollectionsCannotMutateSharedResults()
        {
            var value = OfflineQuality.ParseTitle("720p").Value!;
            Assert.Throws<NotSupportedException>(() => ((IList<QualityComponent>)value.Components)[0] = value.Components[1]);
            var requirements = OfflineQuality.ParseRequirements("720p|1080p !cam").Value!;
            Assert.Throws<NotSupportedException>(() => ((IList<QualityComponent>)requirements.Components[0].Acceptable).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<RequirementComponent>)requirements.Components).Clear());
            Assert.True(requirements.Allows(value));
            Assert.False(OfflineQuality.ParseRequirements("any").Value!.Allows(null));
        }

        [Fact]
        public async Task ParallelCallsAreDeterministicAndDoNotShareMutableState()
        {
            var expected = OfflineQuality.ParseTitle("release.1080p.WEB-DL.x265.HDR10+.DTS-HD.MA.5.1").Value!;
            await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
            {
                var actual = OfflineQuality.ParseTitle("release.1080p.WEB-DL.x265.HDR10+.DTS-HD.MA.5.1").Value!;
                Assert.Equal(expected, actual);
                Assert.Equal(expected.RemainingText, actual.RemainingText);
                Assert.Equal(expected.GetHashCode(), actual.GetHashCode());
                Assert.False(OfflineQuality.ParseRequirements("!1080p").Value!.Allows(actual));
            })));
        }

        [Fact]
        public void EqualityAndHashUseRanksNotRegexAliasesOrRawTitles()
        {
            var a = OfflineQuality.ParseTitle("first x264").Value!;
            var b = OfflineQuality.ParseTitle("second AVC").Value!;
            Assert.Equal(a, b);
            Assert.Equal(a.GetHashCode(), b.GetHashCode());
            Assert.Equal(a.Components[2], b.Components[2]);
            Assert.Equal(a.Components[2].GetHashCode(), b.Components[2].GetHashCode());
            Assert.Null(a.Components[2].CompareWithinKind(a.Components[0]));
            Assert.Equal(0, a.Components[2].CompareWithinKind(b.Components[2]));
            Assert.Single(new HashSet<QualityValue> { a, b });
            Assert.True(a.CompareTo(null) > 0);
        }

        [Fact]
        public void DiagnosticsAndImplicitRenderingDoNotContainCallerData()
        {
            const string secret = "secret_sentinel_password";
            var failed = OfflineQuality.ParseRequirements(secret);
            Assert.Null(failed.Value);
            Assert.DoesNotContain(secret, failed.ToString());
            Assert.DoesNotContain(secret, OfflineQuality.ParseTitle(secret + " 720p").Value!.ToString());
            var expression = OfflineQuality.ParseRequirements("720p\t\t").Value!;
            Assert.Equal("QualityRequirements", expression.ToString());
        }
    }
}
