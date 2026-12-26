namespace FlexGet.Scheduling;

/// <summary>Stable native ledger diagnostics. Existing values are preserved.</summary>
public static class ScheduleLedgerCodes
{
    public const string FingerprintInvalid = "schedule-fingerprint-invalid";
    public const string DefinitionInvalid = "schedule-definition-invalid";
    public const string PageLimitInvalid = "schedule-page-limit-invalid";
    public const string RevisionInvalid = "schedule-revision-invalid";
    public const string AlreadyExists = "schedule-already-exists";
    public const string NotFound = "schedule-not-found";
    public const string IdentityImmutable = "schedule-identity-immutable";
    public const string RevisionOverflow = "schedule-revision-overflow";
    public const string RevisionConflict = "schedule-revision-conflict";
    public const string Deleted = "schedule-deleted";
    public const string ClaimInvalid = "schedule-claim-invalid";
    public const string TransitionInvalid = "schedule-transition-invalid";
    public const string OccurrenceNotFound = "schedule-occurrence-not-found";
    public const string StateConflict = "schedule-state-conflict";
    public const string TransitionNotAllowed = "schedule-transition-not-allowed";
    public const string SchemaUpgradeRequired = "schedule-schema-upgrade-required";
    public const string SchemaUnsupported = "schedule-schema-unsupported";
    public const string OccurrenceIdentityConflict = "schedule-occurrence-identity-conflict";
    public const string ExecutionReceiptNotFound = "schedule-execution-receipt-not-found";
    public const string DispatchClaimInvalid = "schedule-dispatch-claim-invalid";
    public const string DispatchDisabled = "schedule-dispatch-disabled";
    public const string DispatchConfigurationChanged = "schedule-dispatch-configuration-changed";
    public const string DispatchExpired = "schedule-dispatch-expired";
    public const string DispatchInstantInvalid = "schedule-dispatch-instant-invalid";
    public const string DispatchReceiptInvalid = "schedule-dispatch-receipt-invalid";
    public const string DispatchOutcomeInvalid = "schedule-dispatch-outcome-invalid";
    public const string DispatchUnauthorized = "schedule-dispatch-unauthorized";
    public const string GrantNotFound = "schedule-grant-not-found";
    public const string GrantRequestInvalid = "schedule-grant-request-invalid";
    public const string GrantRequestConflict = "schedule-grant-request-conflict";
    public const string GrantDisabled = "schedule-grant-disabled";
    public const string GrantFingerprintConflict = "schedule-grant-fingerprint-conflict";
    public const string GrantVersionConflict = "schedule-grant-version-conflict";
    public const string GrantAlreadyActive = "schedule-grant-already-active";
    public const string RecoveryRequestInvalid = "schedule-recovery-request-invalid";
    public const string RecoveryRequestConflict = "schedule-recovery-request-conflict";
    public const string RecoveryAlreadyAcknowledged = "schedule-recovery-already-acknowledged";
    public const string RecoveryExplicitActionRequired = "schedule-recovery-explicit-action-required";
}
