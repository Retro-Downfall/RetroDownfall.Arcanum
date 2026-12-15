using Microsoft.AspNetCore.Http;

using RetroDownfall.Arcanum.Core.Primitives;

using RetroDownfall.Arcanum.Infrastructure.Data;

namespace RetroDownfall.Arcanum.Api.Primitives;

internal static class ArcanumErrorMapper
{
    public static int ResolveStatusCode(string errorCode) =>
        errorCode switch
        {
            ErrorCodes.LocalRuntime.NotFound => StatusCodes.Status404NotFound,

            ErrorCodes.LocalRuntime.InvalidConfiguration => StatusCodes.Status400BadRequest,

            ErrorCodes.LocalRuntime.AdapterUnavailable or ErrorCodes.LocalRuntime.CredentialUnavailable => StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.LocalRuntime.InvalidResponse or ErrorCodes.LocalRuntime.HttpFailure or ErrorCodes.LocalRuntime.RequestFailed => StatusCodes.Status502BadGateway,

            ErrorCodes.LocalRuntime.Timeout => StatusCodes.Status504GatewayTimeout,

            ErrorCodes.Guild.InvalidRequest or ErrorCodes.Guild.CursorInvalid => StatusCodes.Status400BadRequest,

            ErrorCodes.Guild.Forbidden
                or ErrorCodes.Guild.GrantWidening
                or ErrorCodes.Guild.AuthorityUnavailable
                or ErrorCodes.Guild.AuthorityRevoked
                or ErrorCodes.Guild.AuthorityExpired
                or ErrorCodes.Guild.AuthorityMismatch
                or ErrorCodes.Guild.ToolNotGranted
                or ErrorCodes.Guild.MemoryNotGranted
                or ErrorCodes.Guild.PeerGrantRequired
                or ErrorCodes.Guild.ToolBoundaryUnavailable
                or ErrorCodes.Guild.LeaseNotHeld => StatusCodes.Status403Forbidden,

            ErrorCodes.Guild.NotFound
                or ErrorCodes.Guild.OwnerUnavailable => StatusCodes.Status404NotFound,

            ErrorCodes.Guild.RevisionConflict
                or ErrorCodes.Guild.IdempotencyConflict
                or ErrorCodes.Guild.ResultConflict
                or ErrorCodes.Guild.GrantExceeded
                or ErrorCodes.Guild.PriceUnavailable
                or ErrorCodes.Guild.BudgetCapabilityUnavailable
                or ErrorCodes.Guild.RemoteMessagingUnavailable
                or ErrorCodes.Guild.DelegationCycle
                or ErrorCodes.Guild.LegacyRunUnavailable
                or ErrorCodes.Guild.UnsupportedTransportState
                or ErrorCodes.Guild.MembershipConflict
                or ErrorCodes.Guild.CohortClosed
                or ErrorCodes.Guild.NoEligibleBidder
                or ErrorCodes.Guild.BidConflict
                or ErrorCodes.Guild.OfferClosed
                or ErrorCodes.Guild.DestinationChanged
                or ErrorCodes.Guild.LeaseReconciliationRequired
                or ErrorCodes.Guild.SequenceExhausted
                or ErrorCodes.Guild.SourceExpired
                or ErrorCodes.Guild.SpendSourceMissing
                or ErrorCodes.Guild.SpendSourceInvalid
                or ErrorCodes.Guild.SpendGenerationMissing
                or ErrorCodes.Guild.SpendGenerationInvalid
                or ErrorCodes.Guild.SpendConfigurationChanged
                or ErrorCodes.Guild.SpendCredentialChanged
                or ErrorCodes.Guild.SpendAuthorityRetired
                or ErrorCodes.Guild.InitialEvidenceUnavailable
                or ErrorCodes.Guild.SourceConflict
                or ErrorCodes.Guild.ReconciliationRequired
                or ErrorCodes.Guild.LocalExecutionInterrupted
                or ErrorCodes.Guild.LegacyToolName
                or ErrorCodes.Guild.LeaseConflict
                or ErrorCodes.Guild.LeaseLapsed
                or ErrorCodes.Guild.WorkspaceIdentityUnavailable => StatusCodes.Status409Conflict,

            ErrorCodes.Guild.ContentErased or ErrorCodes.Guild.CursorGone => StatusCodes.Status410Gone,

            ErrorCodes.Guild.PayloadTooLarge => StatusCodes.Status413PayloadTooLarge,

            ErrorCodes.Guild.Unavailable
                or ErrorCodes.Guild.StoragePressure
                or ErrorCodes.Guild.MaintenanceDeferred => StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.Grimoire.AdmissionLifecycleConflict => StatusCodes.Status409Conflict,

            ErrorCodes.Grimoire.OpeningTimeout or ErrorCodes.Grimoire.StaleOpenGeneration => StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.Session.PinUnavailable or ErrorCodes.MemorySearch.IndexUnavailable => StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.Campaign.RootIdentityKeyUnavailable => StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.Session.CompactionUnavailable => StatusCodes.Status409Conflict,

            ErrorCodes.Lexicon.InvalidName
                or ErrorCodes.Lexicon.InvalidFact
                or ErrorCodes.Lexicon.InvalidScope
                or ErrorCodes.Lexicon.InvalidCurationTarget
                or ErrorCodes.Lexicon.InvalidReplacement =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.Lexicon.ProtectedMutationRefused =>
                StatusCodes.Status403Forbidden,

            // The two operator-management refusals sit here with the other Lexicon states the operator
            // re-reads and decides on again: a name an erasure suppressed, and a pinned entry an agent
            // may not mutate.
            ErrorCodes.Lexicon.StaleCurationTarget
                or ErrorCodes.Lexicon.RetiredMutationRefused
                or ErrorCodes.Lexicon.CurationGenerationExhausted
                or ErrorCodes.Lexicon.ArtifactRevisionExhausted
                or ErrorCodes.Lexicon.SuppressedNameRefused
                or ErrorCodes.Lexicon.PinnedMutationRefused =>
                StatusCodes.Status409Conflict,

            ErrorCodes.Lexicon.CurationIntegrityFailed
                or ErrorCodes.Lexicon.WriteFailed
                or ErrorCodes.Lexicon.SearchFailed
                or ErrorCodes.Saga.WriteFailed
                or ErrorCodes.Covenant.WriteFailed =>
                StatusCodes.Status500InternalServerError,

            ErrorCodes.MemoryReview.InvalidToken
                or ErrorCodes.MemoryReview.InvalidTokenFacts =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.MemoryReview.StaleObservation
                or ErrorCodes.MemoryReview.UnseenObservation
                or ErrorCodes.MemoryReview.RequestReuse =>
                StatusCodes.Status409Conflict,

            ErrorCodes.MemoryReview.IntegrityFailure =>
                StatusCodes.Status500InternalServerError,

            ErrorCodes.LongRest.InvalidRequest =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.LongRest.NotFound =>
                StatusCodes.Status404NotFound,

            ErrorCodes.LongRest.StaleInput
                or ErrorCodes.LongRest.MissingClaim
                or ErrorCodes.LongRest.SweepParked
                or ErrorCodes.LongRest.OperationBusy
                or ErrorCodes.LongRest.ModelContextTooSmall
                or ErrorCodes.LongRest.CredentialUnavailable =>
                StatusCodes.Status409Conflict,

            ErrorCodes.LongRest.Unavailable
                or ErrorCodes.LongRest.IntegrityFailure
                or ErrorCodes.LongRest.ProviderUnavailable
                or ErrorCodes.LongRest.ProviderUnreachable =>
                StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.LongRest.ProviderRejected
                or ErrorCodes.LongRest.TransportUnknown =>
                StatusCodes.Status502BadGateway,

            // Selective erasure. A token that cannot be read is the request's fault. A lost key and a
            // plan that moved are states the operator re-reads and decides on again. An erased
            // subject is gone and a receipt proves it. A key secure storage cannot reach, or a schema not yet at this slice's version, is
            // worth retrying. An erase that could not prove its own absence rolled back and is a
            // server fault, which the default-bad-request mapping must never downgrade.
            ErrorCodes.MemoryErasure.InvalidPreflight =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.MemoryErasure.KeyLost
                or ErrorCodes.MemoryErasure.StalePlan =>
                StatusCodes.Status409Conflict,

            ErrorCodes.MemoryErasure.SubjectErased =>
                StatusCodes.Status410Gone,

            ErrorCodes.MemoryErasure.Unavailable
                or ErrorCodes.MemoryErasure.KeyUnavailable =>
                StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.MemoryErasure.ErasureIncomplete =>
                StatusCodes.Status500InternalServerError,

            ErrorCodes.Validation.InvalidPrompt
                or ErrorCodes.Validation.PromptTooLong
                or ErrorCodes.Validation.AdditionalSystemPromptTooLong
                or ErrorCodes.Validation.TooManyStatelessMessages
                or ErrorCodes.Validation.TooManyContentParts
                or ErrorCodes.Validation.StatelessMessageTooLong
                or ErrorCodes.Validation.SpellOverride
                or ErrorCodes.Validation.InvalidTemperature
                or ErrorCodes.Validation.InvalidTopP
                or ErrorCodes.Validation.InvalidPresencePenalty
                or ErrorCodes.Validation.InvalidFrequencyPenalty
                or ErrorCodes.Validation.InvalidMaxOutputTokens
                or ErrorCodes.Validation.InvalidResponseFormat
                or ErrorCodes.Validation.InvalidResponseSchema
                or ErrorCodes.Validation.AttachedFiles
                or ErrorCodes.Validation.InvalidBody
                or ErrorCodes.Validation.InvalidFields
                or ErrorCodes.Validation.InvalidQuery
                or ErrorCodes.Validation.InvalidProviderType
                or ErrorCodes.Validation.InvalidReasoningEffort
                or ErrorCodes.Validation.InvalidReasoningOutput
                or ErrorCodes.Validation.ReasoningEffortAndBudgetMutuallyExclusive
                or ErrorCodes.Validation.InvalidReasoningBudget
                or ErrorCodes.Validation.UnsupportedReasoningControl
                or ErrorCodes.Validation.UnsupportedReasoningOutput =>
                StatusCodes.Status400BadRequest,

            // FeatureDisabled means an operator turned Embeddings off in config, not that the caller
            // lacks permission — 503 (retry later / ask an operator to enable it) fits better than the
            // 403 this used to share with genuine access-control failures below.
            ErrorCodes.Api.TooManyConnections
                or ErrorCodes.Lexicon.CurationUnavailable
                or ErrorCodes.Embeddings.ProviderUnavailable
                or ErrorCodes.Embeddings.FeatureDisabled
                // A curation write refused because nothing could embed is the same answer as the
                // provider being down, and the operator's action is the same: fix the substrate and
                // ask again. It is not the caller's request that was wrong.
                or ErrorCodes.Saga.EmbeddingUnavailable
                or ErrorCodes.Session.RestQueueFull
                or ErrorCodes.WebResearch.MissingCredential
                or ErrorCodes.WebResearch.AuthenticationOrCreditsFailed
                or ErrorCodes.WebResearch.QuotaExhausted
                or ErrorCodes.WebResearch.ProviderUnavailable
                or ErrorCodes.WebResearch.UnsupportedOperation
                or ErrorCodes.WebResearch.JavaScriptRenderingUnavailable =>
                StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.Hub.ContextBudgetExceeded =>
                StatusCodes.Status400BadRequest,

            // 409 rather than 500: the data change applied and nothing is left on disk, so the only
            // thing still open is the durable operation row and asking again is safe. Reporting it
            // as a server fault told a client to stop when it should have retried.
            ErrorCodes.Data.OperationNotFinalized =>
                StatusCodes.Status409Conflict,

            // The stored vectors are of another width than the query's, so nothing could be compared. Not the
            // caller's request and not a provider outage: the installation's embeddings have to be reset and
            // re-indexed before the same call can succeed, which is a state conflict the operator resolves.
            ErrorCodes.Embeddings.DimensionMismatch =>
                StatusCodes.Status409Conflict,

            // 500 and deliberately not retryable: the mutation committed and quarantined bytes are
            // still on disk. It shares a status with Data.ReconciliationFailed and differs in the
            // one thing a client acts on - whether the data change already happened.
            ErrorCodes.Data.QuarantineRecoveryRequired =>
                StatusCodes.Status500InternalServerError,

            // The Covenant contract (§10.16). Every arm below is deliberate: an unmapped Covenant
            // code reaches the operator as a 500, which says "Arcanum broke" about a decision the
            // installation made on purpose and the caller can act on.
            ErrorCodes.Covenant.InvalidScope
                or ErrorCodes.Covenant.InvalidKey
                or ErrorCodes.Covenant.InvalidContent
                or ErrorCodes.Covenant.InvalidCursor =>
                StatusCodes.Status400BadRequest,

            // 403 rather than 409: a tainted Session is not a state the caller can retry past. The
            // installation will not export it in plaintext at all, and saying "conflict" would invite
            // exactly the retry loop that has no successful ending.
            ErrorCodes.Covenant.ForbiddenAuthority
                or ErrorCodes.Covenant.SensitiveEgressRequiresApproval
                or ErrorCodes.Covenant.PlaintextExportRefused =>
                StatusCodes.Status403Forbidden,

            ErrorCodes.Covenant.NotFound =>
                StatusCodes.Status404NotFound,

            // 410 rather than 404: the durable receipt proves this existed and was erased, and a
            // caller replaying a committed mutation deserves that distinction.
            ErrorCodes.Covenant.ArtifactErased =>
                StatusCodes.Status410Gone,

            ErrorCodes.Covenant.RevisionConflict
                or ErrorCodes.Covenant.LifecycleConflict
                or ErrorCodes.Covenant.StaleSnapshot
                or ErrorCodes.Covenant.StaleCursor
                or ErrorCodes.Covenant.CapacityExceeded
                or ErrorCodes.Covenant.SensitiveHistoryRequiresContext
                or ErrorCodes.Covenant.CampaignBindingConflict
                or ErrorCodes.Hub.InferenceStopped
                or ErrorCodes.Hub.InferenceWorkSteered
                or ErrorCodes.Hub.SessionTurnBusy
                or ErrorCodes.Hub.SessionHistoryChanged
                or ErrorCodes.Hub.SessionTurnRestoredInterrupted
                or ErrorCodes.Hub.ToolReconciliationRequired
                or ErrorCodes.Hub.SessionRecoveryCancelled
                or ErrorCodes.Hub.SessionRecoveryConflict
                or ErrorCodes.Hub.SessionRecoveryInputRequired
                or ErrorCodes.Hub.SessionRecoveryRouteChanged
                or ErrorCodes.Session.CampaignBindingRequired
                or ErrorCodes.Campaign.PathIdentityRequired
                or ErrorCodes.Campaign.RootIdentityKeyLost =>
                StatusCodes.Status409Conflict,

            // Saga curation's two state refusals. StaleContent says the stored content moved out from
            // under the caller's view of it; AlreadyRetired reaches here only from a correction, and
            // says the memory is retired and must be reinstated before it can be corrected at all.
            // Both are 409 because re-reading and deciding again is the action, and 400 would wrongly
            // blame the request's shape.
            //
            // Retiring a memory that is already retired, and reinstating one that is not, are not
            // refused and have no codes: the operator asked for a state and has it, and
            // ISagaCurationService reports which of the two happened instead of answering no.
            ErrorCodes.Saga.StaleContent
                or ErrorCodes.Saga.AlreadyRetired =>
                StatusCodes.Status409Conflict,

            ErrorCodes.Workspace.IndexingUnavailable
                or ErrorCodes.Covenant.Unavailable
                or ErrorCodes.Covenant.OperatorAuthorityUnavailable
                or ErrorCodes.Covenant.HostToolsTransitionRequired
                or ErrorCodes.Covenant.MaintenanceFailed
                or ErrorCodes.Covenant.ManualArtifactErasureRequired
                or ErrorCodes.Covenant.ManualRecoveryRequired
                or ErrorCodes.Covenant.ErasureIncomplete
                or ErrorCodes.Covenant.IntegrityFailure

                // A closed Grimoire admission gate belongs with them: maintenance owns the database
                // on purpose and will give it back, so the caller is being asked to retry. The
                // refusal used to travel as Covenant.Unavailable and was already answered here;
                // giving it a code of its own must not turn a planned window into "Arcanum broke".
                or GrimoireMaintenanceUnavailableException.Code

                // A transformation that could not take the database offline because ordinary work
                // would not drain in time. It belongs with them for the same reason: nothing was
                // erased, ordinary admission is open again, and asking once the database is quieter
                // is the action. Answering 500 would tell an operator their installation broke when
                // what actually happened is that something else was still using it.
                or ErrorCodes.Grimoire.WorkDrainTimeout =>
                StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.Hub.Model =>
                StatusCodes.Status404NotFound,

            ErrorCodes.Spell.NotFound or ErrorCodes.Prompt.NotFound or ErrorCodes.Campaign.NotFound or ErrorCodes.Session.NotFound or ErrorCodes.Session.EntryNotFound or ErrorCodes.Session.PinNotFound or ErrorCodes.Grimoire.LoreNotFound or ErrorCodes.Lexicon.NotFound or ErrorCodes.Apprentice.NotFound or ErrorCodes.Workspace.NotFound or ErrorCodes.Mcp.ServerNotFound or ErrorCodes.Mcp.ToolNotFound or ErrorCodes.Daemon.NotFound or ErrorCodes.Intelligence.HumanPromptNotFound or ErrorCodes.ProvingGrounds.SpellNotFound or ErrorCodes.ProvingGrounds.PromptNotFound or ErrorCodes.Workspace.FileNotFound or ErrorCodes.Workspace.ReplacementNotFound or ErrorCodes.Saga.NotFound or ErrorCodes.Files.NotFound or ErrorCodes.Batches.NotFound or ErrorCodes.Batches.InputFileNotFound =>
                StatusCodes.Status404NotFound,

            ErrorCodes.Provider.NotFound =>
                StatusCodes.Status404NotFound,

            // The durable-operation routes (§8.23). StateConflict is 409 rather than 400: the caller's
            // request was well formed and the operation simply moved, so re-reading and deciding again
            // is the action, not fixing the request.
            ErrorCodes.Operation.NotFound =>
                StatusCodes.Status404NotFound,

            ErrorCodes.Operation.StateConflict =>
                StatusCodes.Status409Conflict,

            ErrorCodes.Operation.InvalidState or ErrorCodes.Codex.PathNotContained =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.Perception.InvalidPath or ErrorCodes.Perception.InvalidSnapshot =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.Perception.PathNotAllowed =>
                StatusCodes.Status403Forbidden,

            ErrorCodes.Attachment.NotFound or ErrorCodes.Attachment.SourceNotFound =>
                StatusCodes.Status404NotFound,

            ErrorCodes.Spell.PathNotAllowed or ErrorCodes.Campaign.PathNotAllowed or ErrorCodes.Workspace.PathNotAllowed or ErrorCodes.Workspace.FileWriteDisabled or ErrorCodes.Workspace.AccessDenied or ErrorCodes.WebBrowsing.SsrfBlocked or ErrorCodes.WebResearch.SsrfBlocked or ErrorCodes.Mcp.DiagnosticBlocked or ErrorCodes.Mcp.WorkspaceNotTrusted =>
                StatusCodes.Status403Forbidden,

            ErrorCodes.Workspace.FileTooLarge or ErrorCodes.Scrying.ImageTooLarge or ErrorCodes.Files.TooLarge or ErrorCodes.WebResearch.ResponseTooLarge or ErrorCodes.Validation.BodyTooLarge =>
                StatusCodes.Status413PayloadTooLarge,

            // Kestrel answers 408 when a request body arrives under its minimum data rate. The body is
            // not wrong, so this is not a 400: it is worth resending unchanged on a better connection.
            ErrorCodes.Validation.BodyReadTimeout =>
                StatusCodes.Status408RequestTimeout,

            ErrorCodes.Validation.RequestHeadersTooLarge =>
                StatusCodes.Status431RequestHeaderFieldsTooLarge,

            ErrorCodes.Attachment.TooLarge =>
                StatusCodes.Status413PayloadTooLarge,

            ErrorCodes.Scrying.VisionNotSupported or ErrorCodes.Scrying.TooManyImages or ErrorCodes.Scrying.UnsupportedMimeType or ErrorCodes.Scrying.InvalidImageData or ErrorCodes.Files.InvalidMimeType or ErrorCodes.Batches.InvalidEndpoint or ErrorCodes.WebBrowsing.InvalidUrl or ErrorCodes.WebBrowsing.TooLarge or ErrorCodes.WebResearch.InvalidUrl or ErrorCodes.WebResearch.RequestRejected or ErrorCodes.ClientTools.Disabled or ErrorCodes.ClientTools.TooMany or ErrorCodes.ClientTools.InvalidSchema or ErrorCodes.ClientTools.ModelUnsupported or ErrorCodes.ClientTools.ToolChoiceUnavailable or ErrorCodes.Guardrails.PiiDetected or ErrorCodes.Guardrails.Blocked =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.Scrying.FeatureDisabled =>
                StatusCodes.Status403Forbidden,

            ErrorCodes.Attachment.Disabled =>
                StatusCodes.Status403Forbidden,

            ErrorCodes.Apprentice.AlreadyRunning or ErrorCodes.Apprentice.Running or ErrorCodes.Apprentice.NotPaused or ErrorCodes.Apprentice.CannotReweave or ErrorCodes.Apprentice.NotEscalated or ErrorCodes.Apprentice.MaxReached or ErrorCodes.Apprentice.ConclaveDisabled or ErrorCodes.Session.ForkChanged or ErrorCodes.Session.ForkDepthExceeded or ErrorCodes.Session.TooManyPinned or ErrorCodes.Security.IdempotencyConflict or ErrorCodes.Security.IdempotencyInProgress =>
                StatusCodes.Status409Conflict,

            // A read-modify-write PATCH whose target changed after the read. The caller re-reads and
            // retries, so it is a conflict; Workspace.WriteFailed (500) would present it as a server fault.
            ErrorCodes.Workspace.FileChanged =>
                StatusCodes.Status409Conflict,

            ErrorCodes.Attachment.LimitExceeded =>
                StatusCodes.Status409Conflict,

            ErrorCodes.Campaign.InvalidPath or ErrorCodes.Campaign.MaxReached or ErrorCodes.Workspace.NameEmpty or ErrorCodes.Spell.NoWorkspace or ErrorCodes.Spell.InvalidWorkspace or ErrorCodes.Prompt.CodexPathNotContained or ErrorCodes.Prompt.InvalidRequest or ErrorCodes.Mcp.AmbiguousServer or ErrorCodes.Mcp.MissingWorkspace or ErrorCodes.Mcp.AmbiguousTool or ErrorCodes.Mcp.ServerNotRunning or ErrorCodes.Mcp.ToolError or ErrorCodes.Apprentice.Disabled or ErrorCodes.Apprentice.InvalidGuidance or ErrorCodes.Apprentice.InvalidPlan or ErrorCodes.Apprentice.InvalidGoal or ErrorCodes.Apprentice.InvalidWorkspace or ErrorCodes.Apprentice.PendingQueueFull or ErrorCodes.ProvingGrounds.InvalidTrial or ErrorCodes.ProvingGrounds.WorkspaceNotAllowed or ErrorCodes.Security.BlockedOutboundUrl or ErrorCodes.Security.IdempotencyKeyTooLong or ErrorCodes.Session.Archived or ErrorCodes.Session.InvalidStatus or ErrorCodes.Session.TooManyEntries or ErrorCodes.Session.EntryTooLarge or ErrorCodes.Session.EmptyContent or ErrorCodes.Session.MemoryManagementDisabled or ErrorCodes.Spell.InvalidName or ErrorCodes.Spell.NameCollision or ErrorCodes.Spell.BuiltinReadOnly or ErrorCodes.Spell.DuplicateVersion or ErrorCodes.Spell.InvalidVersion or ErrorCodes.Prompt.DuplicateVersion or ErrorCodes.Prompt.InvalidName or ErrorCodes.Prompt.InvalidVersion or ErrorCodes.Workspace.DirectoryNotEmpty or ErrorCodes.Workspace.ReplacementAmbiguous or ErrorCodes.Workspace.PathIsDirectory or ErrorCodes.Workspace.PathIsFile or ErrorCodes.Workspace.SymbolicLinkEscape or ErrorCodes.Workspace.PathTraversal or ErrorCodes.Saga.NotEmpty or ErrorCodes.StructuredOutput.ValidationFailed or ErrorCodes.StructuredOutput.SchemaInvalid or ErrorCodes.Embeddings.ConfirmationRequired =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.Attachment.InvalidRequest
                or ErrorCodes.Attachment.InvalidContent
                or ErrorCodes.Attachment.InvalidReference
                or ErrorCodes.Attachment.SourceUnavailable =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.ProvingGrounds.InferenceFailed or ErrorCodes.Workspace.WriteFailed or ErrorCodes.Workspace.DeleteFailed or ErrorCodes.Spell.WriteFailed or ErrorCodes.Saga.SearchFailed =>
                StatusCodes.Status500InternalServerError,

            ErrorCodes.CommLink.Suppressed =>
                StatusCodes.Status502BadGateway,

            ErrorCodes.RateLimit.TooManyRequests =>
                StatusCodes.Status429TooManyRequests,

            ErrorCodes.WebResearch.RateLimited =>
                StatusCodes.Status429TooManyRequests,

            // The server's own 401 is Auth.Unauthorized, written directly by ApiKeyEndpointFilter and
            // never routed through this mapper. These Security codes are client-synthesized by a
            // local client before any authenticated request is sent; keeping them here means a
            // Result carrying any authentication-bound refusal never falls into the default 500 arm.
            ErrorCodes.Auth.Unauthorized
                or ErrorCodes.Security.MissingApiKey
                or ErrorCodes.Security.CredentialUnreadable
                or ErrorCodes.Security.UnverifiedLocalApi =>
                StatusCodes.Status401Unauthorized,

            ErrorCodes.Connection.Timeout or ErrorCodes.WebBrowsing.Timeout or ErrorCodes.WebResearch.Timeout or ErrorCodes.Mcp.DiagnosticTimeout =>
                StatusCodes.Status504GatewayTimeout,

            ErrorCodes.Connection.Unreachable =>
                StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.Sending.AgentUnreachable or ErrorCodes.Sending.AgentCardInvalid =>
                StatusCodes.Status502BadGateway,

            ErrorCodes.Sending.TaskRejected
                or ErrorCodes.Sending.ModalityMismatch
                or ErrorCodes.Sending.SkillNotAdvertised =>
                StatusCodes.Status400BadRequest,

            ErrorCodes.Sending.Disabled or ErrorCodes.Sending.AgentNotAllowed =>
                StatusCodes.Status403Forbidden,

            ErrorCodes.Sending.MaxTasksReached =>
                StatusCodes.Status429TooManyRequests,

            ErrorCodes.MemoryDelegation.InvalidGrant => StatusCodes.Status400BadRequest,

            ErrorCodes.MemoryDelegation.StaleSource => StatusCodes.Status409Conflict,

            ErrorCodes.MemoryDelegation.Unavailable => StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.MemoryEvaluation.InvalidRequest or ErrorCodes.MemoryEvaluation.InvalidScope or ErrorCodes.MemoryEvaluation.InvalidPrompt
                or ErrorCodes.MemoryEvaluation.InvalidEvaluation or ErrorCodes.MemoryEvaluation.InvalidMetadata => StatusCodes.Status400BadRequest,

            ErrorCodes.MemoryEvaluation.NotFound => StatusCodes.Status404NotFound,

            ErrorCodes.MemoryEvaluation.Gone => StatusCodes.Status410Gone,

            ErrorCodes.MemoryEvaluation.Busy or ErrorCodes.MemoryEvaluation.StaleSource or ErrorCodes.MemoryEvaluation.StaleAuthority
                or ErrorCodes.MemoryEvaluation.ScopeMismatch or ErrorCodes.MemoryEvaluation.QuotaExceeded or ErrorCodes.MemoryEvaluation.StaleConfiguration => StatusCodes.Status409Conflict,

            ErrorCodes.MemoryEvaluation.Unavailable or ErrorCodes.MemoryEvaluation.ProviderUnavailable or ErrorCodes.MemoryEvaluation.InvalidProviderPlan => StatusCodes.Status503ServiceUnavailable,

            ErrorCodes.MemoryEvaluation.Cancelled or ErrorCodes.MemoryEvaluation.Interrupted or ErrorCodes.MemoryEvaluation.NotPrepared
                or ErrorCodes.MemoryEvaluation.ProviderFailure => StatusCodes.Status409Conflict,

            _ =>
                StatusCodes.Status500InternalServerError,
        };

    /// <summary>
    /// Maps an error code, preserving endpoints that previously treated unmapped codes as 400 Bad Request.
    /// Explicit 500 mappings (e.g. inference failures) are not downgraded.
    /// </summary>
    public static int ResolveStatusCodeDefaultBadRequest(string errorCode)
    {
        if (errorCode is ErrorCodes.ProvingGrounds.InferenceFailed
            or ErrorCodes.Workspace.WriteFailed
            or ErrorCodes.Workspace.DeleteFailed
            or ErrorCodes.Spell.WriteFailed
            or ErrorCodes.Saga.SearchFailed
            or ErrorCodes.Saga.WriteFailed
            or ErrorCodes.Lexicon.WriteFailed
            or ErrorCodes.Covenant.WriteFailed
            or ErrorCodes.MemoryErasure.ErasureIncomplete
            or ErrorCodes.Hub.InvalidAdmission
            or ErrorCodes.LongRest.InvalidAdmission
            or ErrorCodes.Hub.Error)
        {
            return ResolveStatusCode(errorCode);
        }

        int mapped = ResolveStatusCode(errorCode);

        return mapped == StatusCodes.Status500InternalServerError
            ? StatusCodes.Status400BadRequest
            : mapped;
    }
}
