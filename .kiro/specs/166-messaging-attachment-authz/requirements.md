# Requirements: messaging attachment route authorization (#166)

Spec tier: T2 (authorization, fail-closed behavior change).

## Baseline finding

On the current base, init/complete/download already return 503 without `IMessagingAuthorizer`, and complete is bound to the initiating principal and device through `IMessagingAttachmentReservationStore`. Remaining gaps closed by this change:

- Init and download skipped the conversation membership check when `IMessagingConversationStore` was not registered (fail-open).
- Complete did not re-check active conversation participation, so a principal removed after init could still complete.

## Acceptance criteria

| ID | Criterion | Test (MessagingSdkHostRoundTripTests) |
|---|---|---|
| AC-166-1 | With no `IMessagingAuthorizer`, init, complete and download return 503 and the attachment store is not called. | `MissingAuthorizerOrDeviceStore_FailsClosedWith503_AndZeroStoreEffects` |
| AC-166-2 | With no `IMessagingConversationStore`, init, complete and download return 503 and the attachment store is not called. | `AttachmentRoutes_FailClosedWith503_WhenConversationStoreMissing` |
| AC-166-3 | Init requires an active human participant; others get a non-disclosing 404 and no reservation. | `AttachmentRoutes_RequireActiveParticipationAndInitiator_AndAllowHappyPath` |
| AC-166-4 | Download requires an active participant; others get a non-disclosing 404. | same |
| AC-166-5 | Complete rejects a caller who is not the initiating principal/device (403). | same, and `NegativeAuthorization_...` |
| AC-166-6 | Complete rejects an initiator who is no longer an active participant (404), leaving the upload Reserved. | same |
| AC-166-7 | Initiating participant can init, complete and download. | same |
