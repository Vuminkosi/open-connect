using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;

namespace OpenConnect.Docs.Cloud;

public static class CloudApplicationGrantIssuanceEndpoints
{
    public static void MapCloudApplicationGrantIssuance(this RouteGroupBuilder group, string? identityIssuer)
    {
        group.MapPost("/tenants/{tenantId:guid}/applications/{applicationId:guid}/assistant-grants", async (
            Guid tenantId, Guid applicationId, ClaimsPrincipal principal, HttpContext context,
            IAntiforgery antiforgery, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!await antiforgery.IsRequestValidAsync(context))
                return Results.BadRequest();
            var subject = CloudSubjectResolver.FromPrincipal(principal, identityIssuer);
            if (subject is null)
                return Results.Unauthorized();
            CloudApplicationGrantIssuer? issuer;
            try
            { issuer = context.RequestServices.GetService<CloudApplicationGrantIssuer>(); }
            catch { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            if (issuer is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var evidence = CloudGoogleStepUp.GetEvidence(principal, context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow());
            var result = await issuer.IssueAsync(subject, tenantId, applicationId, cancellationToken, evidence);
            return result.Status switch
            {
                "succeeded" => Results.Ok(new { token = result.Token, expiresAtUtc = result.ExpiresAtUtc }),
                "not_found" => Results.NotFound(),
                "forbidden" => Results.StatusCode(StatusCodes.Status403Forbidden),
                "invalid_request" => Results.BadRequest(),
                _ => Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
            };
        });
    }
}
