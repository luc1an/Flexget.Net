namespace FlexGet.Core.Execution
{
    public interface ITaskPlugin
    {
        string Name { get; }
        TaskPhase Phase { get; }
        int Priority { get; }
        Task ExecuteAsync(TaskContext context, CancellationToken cancellationToken);
    }
}
