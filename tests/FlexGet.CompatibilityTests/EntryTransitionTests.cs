using FlexGet.Core.Execution;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class EntryTransitionTests
    {
        [Theory]
        [InlineData(EntryState.Undecided, "accept", EntryState.Accepted)]
        [InlineData(EntryState.Accepted, "accept", EntryState.Accepted)]
        [InlineData(EntryState.Rejected, "accept", EntryState.Rejected)]
        [InlineData(EntryState.Failed, "accept", EntryState.Accepted)]
        [InlineData(EntryState.Undecided, "reject", EntryState.Rejected)]
        [InlineData(EntryState.Accepted, "reject", EntryState.Rejected)]
        [InlineData(EntryState.Rejected, "reject", EntryState.Rejected)]
        [InlineData(EntryState.Failed, "reject", EntryState.Rejected)]
        [InlineData(EntryState.Undecided, "fail", EntryState.Failed)]
        [InlineData(EntryState.Accepted, "fail", EntryState.Failed)]
        [InlineData(EntryState.Rejected, "fail", EntryState.Failed)]
        [InlineData(EntryState.Failed, "fail", EntryState.Failed)]
        public void DecisionMatrixMatchesUpstream(EntryState initial, string action, EntryState expected)
        {
            var entry = new Entry("synthetic");
            switch (initial)
            {
                case EntryState.Accepted: entry.Accept("initial"); break;
                case EntryState.Rejected: entry.Reject("initial"); break;
                case EntryState.Failed: entry.Fail("initial"); break;
            }
            switch (action)
            {
                case "accept": entry.Accept("new"); break;
                case "reject": entry.Reject("new"); break;
                case "fail": entry.Fail("new"); break;
            }
            Assert.Equal(expected, entry.State);
            Assert.Equal(initial == expected ? "initial" : "new", entry.Reason);
        }

        [Theory]
        [InlineData(EntryState.Undecided)]
        [InlineData(EntryState.Accepted)]
        [InlineData(EntryState.Failed)]
        public void ImmortalEntriesIgnoreRejection(EntryState initial)
        {
            var entry = new Entry("synthetic");
            if (initial == EntryState.Accepted) entry.Accept();
            if (initial == EntryState.Failed) entry.Fail();
            entry.SetField("immortal", true);
            entry.Reject("ignored");
            Assert.Equal(initial, entry.State);
        }

        [Fact]
        public void TitleTransformationKeepsCanonicalFieldConsistent()
        {
            var entry = new Entry("old");
            entry.SetField("title", "new");
            Assert.Equal("new", entry.Title);
            Assert.Equal("new", entry.Fields["title"]);
            Assert.Throws<ArgumentException>(() => entry.SetField("title", 123));
            Assert.Throws<ArgumentException>(() => entry.RemoveField("title"));
        }
    }
}
