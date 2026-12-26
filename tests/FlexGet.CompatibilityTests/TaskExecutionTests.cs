using FlexGet.Core.Execution;
using Xunit;

namespace FlexGet.CompatibilityTests
{
    public sealed class TaskExecutionTests
    {
        [Fact]
        public async Task RunsPhasesInOrderAndPreservesRegistrationOrderForEqualPriorities()
        {
            var calls = new List<string>();
            var plugins = new ITaskPlugin[]
            {
                new StubPlugin("output", TaskPhase.Output, 0, (_, _) => { calls.Add("output"); return Task.CompletedTask; }),
                new StubPlugin("filter-low", TaskPhase.Filter, 1, (_, _) => { calls.Add("filter-low"); return Task.CompletedTask; }),
                new StubPlugin("input", TaskPhase.Input, 0, (ctx, _) => { ctx.Add(new Entry("Episode.S01E01")); calls.Add("input"); return Task.CompletedTask; }),
                new StubPlugin("filter-high", TaskPhase.Filter, 5, (ctx, _) => { ctx.Entries[0].Accept(); calls.Add("filter-high"); return Task.CompletedTask; }),
                new StubPlugin("filter-equal", TaskPhase.Filter, 1, (_, _) => { calls.Add("filter-equal"); return Task.CompletedTask; })
            };

            var result = await new TaskRunner(plugins).RunAsync("series");
            Assert.Equal(new[] { "input", "filter-high", "filter-low", "filter-equal", "output" }, calls);
            Assert.Single(result.AcceptedEntries);
        }

        [Fact]
        public void RejectedAcceptIsIgnoredAndRepeatedRejectionPreservesReason()
        {
            var entry = new Entry("episode");
            entry.Reject("already seen");
            Assert.Equal("already seen", entry.Reason);
            entry.Accept();
            entry.Reject("other reason");
            Assert.Equal(EntryState.Rejected, entry.State);
            Assert.Equal("already seen", entry.Reason);
        }

        [Fact]
        public async Task CancellationStopsBeforeExecutingPlugin()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var ran = false;
            var runner = new TaskRunner([new StubPlugin("input", TaskPhase.Input, 0, (_, _) =>
            {
                ran = true;
                return Task.CompletedTask;
            })]);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync("task", cts.Token));
            Assert.False(ran);
        }

        [Fact]
        public void DuplicatePluginNamesInSamePhaseAreRejected()
        {
            var plugins = new ITaskPlugin[]
            {
                new StubPlugin("Seen", TaskPhase.Filter, 0, (_, _) => Task.CompletedTask),
                new StubPlugin("seen", TaskPhase.Filter, 1, (_, _) => Task.CompletedTask)
            };
            Assert.Throws<ArgumentException>(() => new TaskRunner(plugins));
        }

        private sealed record StubPlugin(
            string Name,
            TaskPhase Phase,
            int Priority,
            Func<TaskContext, CancellationToken, Task> Action) : ITaskPlugin
        {
            public Task ExecuteAsync(TaskContext context, CancellationToken cancellationToken) =>
                Action(context, cancellationToken);
        }
    }
}
