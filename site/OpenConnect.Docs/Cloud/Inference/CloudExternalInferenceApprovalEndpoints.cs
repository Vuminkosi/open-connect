using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Antiforgery;

namespace OpenConnect.Docs.Cloud;

public static class CloudExternalInferenceApprovalEndpoints
{
    private sealed record ApprovalWrite(bool? Allowed);
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
    };

    public static void MapCloudExternalInferenceApprovalEndpoints(this RouteGroupBuilder group, string? identityIssuer)
    {
        const string path = "/tenants/{tenantId:guid}/applications/{applicationId:guid}/external-inference/meta-model-api";
        group.MapGet(path, async (Guid tenantId, Guid applicationId, string? modelId, ClaimsPrincipal principal,
            HttpContext context, CloudExternalInferenceApprovals service, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var actor = CloudSubjectResolver.FromPrincipal(principal, identityIssuer);
            if (actor is null)
                return Results.Unauthorized();
            var result = await service.GetAsync(actor, tenantId, applicationId, CloudExternalInferenceApprovals.MetaProvider,
                modelId ?? "", cancellationToken);
            if (result.Approval is null)
                return Error(result.Status);
            context.Response.Headers.ETag = $"\"{result.Approval.Revision}\"";
            return Results.Ok(result.Approval);
        });
        group.MapPut(path, async (Guid tenantId, Guid applicationId, string? modelId, ClaimsPrincipal principal,
            HttpContext context, IAntiforgery antiforgery, CloudExternalInferenceApprovals service, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var actor = CloudSubjectResolver.FromPrincipal(principal, identityIssuer);
            if (actor is null)
                return Results.Unauthorized();
            if (!await antiforgery.IsRequestValidAsync(context) || !TryRevision(context, out var revision))
                return Results.BadRequest();
            var input = await ReadAsync(context.Request, cancellationToken);
            if (input?.Allowed is not bool allowed)
                return Results.BadRequest();
            var result = await service.PutAsync(actor, tenantId, applicationId, CloudExternalInferenceApprovals.MetaProvider,
                modelId ?? "", allowed, revision, cancellationToken);
            if (result.Revision is not int updated)
                return Error(result.Status);
            context.Response.Headers.ETag = $"\"{updated}\"";
            return Results.Ok(new CloudExternalInferenceApprovalView(allowed, updated));
        });
    }

    private static IResult Error(string status) => status switch
    {
        "not_found" => Results.NotFound(),
        "forbidden" => Results.StatusCode(403),
        "conflict" => Results.Conflict(),
        _ => Results.BadRequest(),
    };

    private static bool TryRevision(HttpContext context, out int revision)
    {
        revision = 0;
        var headers = context.Request.Headers.IfMatch;
        if (headers.Count != 1)
            return false;
        var value = headers.ToString();
        return value.Length > 2 && value[0] == '"' && value[^1] == '"' &&
            int.TryParse(value.AsSpan(1, value.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out revision) &&
            revision >= 0 && revision < int.MaxValue;
    }

    private static async Task<ApprovalWrite?> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType() || request.Headers.ContainsKey("Content-Encoding") || request.ContentLength > 1024)
            return null;
        var buffer = new byte[1025];
        try
        {
            var length = 0;
            while (length < buffer.Length)
            {
                var count = await request.Body.ReadAsync(buffer.AsMemory(length), cancellationToken);
                if (count == 0)
                    break;
                length += count;
            }
            if (length > 1024)
                return null;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!names.Add(property.Name))
                    return null;
            return document.RootElement.Deserialize<ApprovalWrite>(Options);
        }
        catch (JsonException) { return null; }
    }
}
