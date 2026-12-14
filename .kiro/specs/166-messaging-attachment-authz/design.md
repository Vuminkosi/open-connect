# Design: messaging attachment route authorization (#166)

All three handlers in `MessagingEndpoints.cs` resolve `IMessagingAttachmentStore`, `IMessagingAuthorizer` and `IMessagingConversationStore`; any missing service returns 503 `capability_unavailable` before the attachment store is touched.

A shared helper `IsActiveAttachmentParticipantAsync` mirrors the check in `HandleGetConversationAsync` (tenant, application, active human participant). It is applied on init (request conversation), complete (reservation conversation, after the principal/device binding check) and download (stored attachment's conversation). Failure returns a non-disclosing 404. `IMessagingAuthorizer` is then called with `MessagingPermission.Attachment`.

No public API or wire contract change. Compatibility: hosts that registered an attachment store but no conversation store now receive 503 (documented in CHANGELOG).
Rollback: revert the commit.
