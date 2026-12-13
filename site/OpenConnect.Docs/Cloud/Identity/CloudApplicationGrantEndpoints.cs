using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenConnect.Docs.Cloud;

internal sealed record CloudDeviceGrantRequest(Guid TenantId, Guid ApplicationId, string PrincipalId, string DeviceId);
internal sealed record CloudMessagingRecipientRequest(CloudApplicationGrantCheck Grant, string TargetPrincipalId);

public static class CloudApplicationGrantEndpoints
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4,
    };

    public static void MapCloudApplicationGrantAuthority(this WebApplication app, CloudGatewayClientTrust trust, bool databaseConfigured)
    {
        app.MapPost("/cloud/internal/v1/application-grants/check", (HttpContext context, CancellationToken cancellationToken) =>
            HandleAsync(context, trust, databaseConfigured, cancellationToken));
        app.MapPost("/cloud/internal/v1/application-grants/step-up-check", (HttpContext context, CancellationToken cancellationToken) =>
            HandleAsync(context, trust, databaseConfigured, cancellationToken, requireStepUp: true));
        app.MapGet("/cloud/internal/v1/application-grants/ready", (HttpContext context, CancellationToken cancellationToken) =>
            HandleReadinessAsync(context, trust, databaseConfigured, cancellationToken));
        app.MapPost("/cloud/internal/v1/application-grants/delegated-credentials", (HttpContext context, CancellationToken cancellationToken) =>
            HandleDelegationAsync(context, trust, databaseConfigured, cancellationToken));
        app.MapPost("/cloud/internal/v1/application-grants/device-grants", (HttpContext context, CancellationToken cancellationToken) =>
            HandleDeviceGrantAsync(context, trust, databaseConfigured, cancellationToken));
        app.MapPost("/cloud/internal/v1/application-grants/messaging-recipient", (HttpContext context, CancellationToken cancellationToken) =>
            HandleMessagingRecipientAsync(context, trust, databaseConfigured, cancellationToken));
    }

    internal static async Task<IResult> HandleMessagingRecipientAsync(HttpContext context, CloudGatewayClientTrust trust, bool databaseConfigured, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps || !trust.IsTrusted(context.Connection.ClientCertificate, DateTimeOffset.UtcNow))
            return Results.Unauthorized();
        if (!databaseConfigured)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContainsKey("Content-Encoding"))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        const int maximum = 4096;
        if (context.Request.ContentLength > maximum)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var buffer = new byte[maximum + 1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await context.Request.Body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0)
                    break;
                length += read;
            }
            if (length > maximum)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            if (!UniqueProperties(document.RootElement))
                return Results.BadRequest();
            var request = document.RootElement.Deserialize<CloudMessagingRecipientRequest>(Options);
            if (request?.Grant is null || request.TargetPrincipalId is null)
                return Results.BadRequest();
            var authority = context.RequestServices.GetRequiredService<CloudApplicationGrantAuthority>();
            return await authority.IsMessagingRecipientAsync(request.Grant, request.TargetPrincipalId, timeout.Token)
                ? Results.Ok(new { authorized = true }) : Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (JsonException) { return Results.BadRequest(); }
        catch { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    internal static async Task<IResult> HandleDeviceGrantAsync(HttpContext context, CloudGatewayClientTrust trust, bool databaseConfigured, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps || !trust.IsTrusted(context.Connection.ClientCertificate, DateTimeOffset.UtcNow))
            return Results.Unauthorized();
        if (!databaseConfigured)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContainsKey("Content-Encoding"))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        const int maximum = 2048;
        if (context.Request.ContentLength > maximum)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var buffer = new byte[maximum + 1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await context.Request.Body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0)
                    break;
                length += read;
            }
            if (length > maximum)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            if (!UniqueProperties(document.RootElement))
                return Results.BadRequest();
            var request = document.RootElement.Deserialize<CloudDeviceGrantRequest>(Options);
            if (request is null)
                return Results.BadRequest();
            var issuer = context.RequestServices.GetService<CloudApplicationGrantIssuer>();
            if (issuer is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var result = await issuer.IssueDeviceAsync(request.TenantId, request.ApplicationId, request.PrincipalId, request.DeviceId, timeout.Token);
            return result.Status == "succeeded" ? Results.Ok(new { token = result.Token, expiresAt = result.ExpiresAtUtc }) :
                result.Status is "not_found" or "forbidden" ? Results.StatusCode(StatusCodes.Status403Forbidden) :
                result.Status == "invalid_request" ? Results.BadRequest() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (JsonException) { return Results.BadRequest(); }
        catch { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    internal static async Task<IResult> HandleDelegationAsync(HttpContext context, CloudGatewayClientTrust trust, bool databaseConfigured, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps || !trust.IsTrusted(context.Connection.ClientCertificate, DateTimeOffset.UtcNow))
            return Results.Unauthorized();
        if (!databaseConfigured)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContainsKey("Content-Encoding"))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        const int maximum = 4096;
        if (context.Request.ContentLength > maximum)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var buffer = new byte[maximum + 1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await context.Request.Body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0)
                    break;
                length += read;
            }
            if (length > maximum)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            if (!UniqueProperties(document.RootElement))
                return Results.BadRequest();
            var request = document.RootElement.Deserialize<CloudDelegatedCredentialRequest>(Options);
            if (request is null)
                return Results.BadRequest();
            var result = await context.RequestServices.GetRequiredService<CloudDelegatedCredentialIssuer>().IssueAsync(request, timeout.Token);
            return result.Status == "succeeded" ? Results.Ok(new { secret = result.Secret, expiresAt = result.ExpiresAt }) :
                result.Status == "forbidden" ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (JsonException) { return Results.BadRequest(); }
        catch { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private static bool UniqueProperties(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Add(property.Name))
                return false;
            if (property.Value.ValueKind == JsonValueKind.Object && !UniqueProperties(property.Value))
                return false;
        }
        return true;
    }

    internal static async Task<IResult> HandleReadinessAsync(HttpContext context, CloudGatewayClientTrust trust, bool databaseConfigured, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps || !trust.IsTrusted(context.Connection.ClientCertificate, DateTimeOffset.UtcNow))
            return Results.Unauthorized();
        if (!databaseConfigured)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (context.RequestServices.GetService<CloudApplicationGrantIssuer>() is null ||
                !await context.RequestServices.GetRequiredService<CloudApplicationGrantAuthority>().IsReadyAsync(timeout.Token))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(new { ready = true });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    internal static async Task<IResult> HandleAsync(HttpContext context, CloudGatewayClientTrust trust, bool databaseConfigured, CancellationToken cancellationToken, bool requireStepUp = false)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps || !trust.IsTrusted(context.Connection.ClientCertificate, DateTimeOffset.UtcNow))
            return Results.Unauthorized();
        if (!databaseConfigured)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (!context.Request.HasJsonContentType() || context.Request.Headers.ContainsKey("Content-Encoding"))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        const int maximum = 4096;
        if (context.Request.ContentLength > maximum)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var buffer = new byte[maximum + 1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await context.Request.Body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0)
                    break;
                length += read;
            }
            if (length > maximum)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Results.BadRequest();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
                if (!names.Add(property.Name))
                    return Results.BadRequest();
            var check = document.RootElement.Deserialize<CloudApplicationGrantCheck>(Options);
            if (check is null)
                return Results.BadRequest();
            var authority = context.RequestServices.GetRequiredService<CloudApplicationGrantAuthority>();
            var allowed = requireStepUp ? await authority.IsStepUpAuthorizedAsync(check, timeout.Token) : await authority.IsAuthorizedAsync(check, timeout.Token);
            return allowed
                ? Results.Ok(new { authorized = true })
                : Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        catch (JsonException) { return Results.BadRequest(); }
        catch { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
