namespace FlexGet.Core.Execution
{
    /// <summary>FlexGet 3.22.6 built-in phase order; Abort is exceptional, not a normal phase.</summary>
    public enum TaskPhase
    {
        Prepare,
        Start,
        Input,
        Metainfo,
        Filter,
        Download,
        Modify,
        Output,
        Learn,
        Exit,
        Abort
    }
}
