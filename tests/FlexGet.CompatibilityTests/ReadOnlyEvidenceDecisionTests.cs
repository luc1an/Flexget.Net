using FlexGet.Core.Execution;
using FlexGet.StatefulCompatibility;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class ReadOnlyEvidenceDecisionTests
    {
        [Theory]
        [InlineData(false, true, false, false, true, true, true, EntryState.Undecided)]
        [InlineData(false, true, false, false, true, true, false, EntryState.Undecided)]
        [InlineData(true, true, false, true, false, true, false, EntryState.Rejected)]
        [InlineData(true, true, false, false, true, true, false, EntryState.Undecided)]
        [InlineData(true, true, false, false, true, true, true, EntryState.Accepted)]
        [InlineData(true, true, false, false, true, false, false, EntryState.Accepted)]
        [InlineData(true, true, true, true, false, true, false, EntryState.Undecided)]
        [InlineData(true, false, false, true, false, true, false, EntryState.Undecided)]
        public void IndependentEvidenceGate(bool sqlite, bool stages, bool blocked, bool rejected, bool potential, bool configured, bool filesystem, EntryState expected)
            => Assert.Equal(expected, ReadOnlyEvidenceDecision.Decide(sqlite, stages, blocked, rejected, potential, configured, filesystem));
    }
}
