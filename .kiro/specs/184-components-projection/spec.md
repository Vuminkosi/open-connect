# 184 Components route projection (T2)

Issue: #184. `GET /openconnect/v1/components` returned raw `AgentDefinition` to any authenticated caller.

## Requirements
- AC-1: The response contains only `id`, `name`, `version`; no instructions path, policies, budget, model requirement or operational/workload identity fields.
- AC-2: A principal is shown a definition only when it carries an `openconnect_agent` claim equal to the agent id, or `*`. No claim yields `[]` (fail closed).
- AC-3: Unauthenticated callers receive 401 (route also uses `RequireAuthorization`).
- AC-4: The route and schema are in `contracts/openapi/openconnect.v1.yaml`.
- AC-5: The path is unchanged.

## Design
`EndpointRouteBuilderExtensions.HandleComponents(HttpContext, IServiceProvider)` filters `IAgentDefinitionRegistry.GetAll()` by claim and maps to the internal `ComponentSummary` record. No new public API.

## Tasks and tests
Host tests in `GatewayRouteTests`: field exclusion (AC-1), no or wrong grant (AC-2), wildcard and anonymous (AC-2, AC-3).

## Rollback
Revert the commit. Callers that relied on the raw definition or on every authenticated user listing agents must be granted the claim; noted in CHANGELOG.
