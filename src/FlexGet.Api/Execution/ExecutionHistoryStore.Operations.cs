namespace FlexGet.Api.Execution;

/// <summary>Read-only diagnostic count of protected submission intents.</summary>
internal interface IOperationalLedger
{
    long OpenIntents();
}

public sealed partial class ExecutionHistoryStore : IOperationalLedger
{
    long IOperationalLedger.OpenIntents()
    {
        using var db = Open();
        return Rows(db, null, r => r.GetInt64(0), "SELECT COUNT(*) FROM submission_intents WHERE state IN ('reserved','uncertain')")[0];
    }

}
