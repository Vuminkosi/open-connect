using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Password sign-in endpoint. Every failure returns one generic message; throttling returns 429
/// and an unavailable local store returns a generic 503. The route is only mapped when local
/// identity is explicitly enabled.
/// </summary>
public static class CloudLocalSignInEndpoints
{
    public const string RateLimitPolicy = "cloud-local-sign-in";

    public static string ClientPartitionKey(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    public static void MapCloudLocalSignInEndpoints(this WebApplication app, CloudLocalIdentityOptions options,
        bool oidcEnabled, bool googleEnabled)
    {
        if (!options.Enabled)
            return;
        app.MapPost("/cloud/sign-in/local", async (HttpContext context, IAntiforgery antiforgery,
                CloudLocalAuthenticator authenticator, ICloudLocalPasswordHasher hasher,
                CloudLocalSignInConcurrencyGate gate, TimeProvider timeProvider) =>
                await HandleAsync(context, antiforgery, authenticator, hasher, gate, timeProvider, options, oidcEnabled, googleEnabled))
            .RequireRateLimiting(RateLimitPolicy);
    }

    private static async Task<IResult> HandleAsync(HttpContext context, IAntiforgery antiforgery,
        CloudLocalAuthenticator authenticator, ICloudLocalPasswordHasher hasher, CloudLocalSignInConcurrencyGate gate,
        TimeProvider timeProvider, CloudLocalIdentityOptions options, bool oidcEnabled, bool googleEnabled)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasFormContentType)
            return Results.BadRequest();

        IFormCollection form;
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.BadRequest();
        }
        catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException or IOException)
        {
            // Malformed, oversized, or unreadable form bodies are all client errors. The generic
            // 400 never echoes parser or IO detail back to the caller.
            return Results.BadRequest();
        }

        var returnUrl = CloudLocalReturnUrl.Resolve(form["returnUrl"].ToString());

        if (!gate.TryEnter())
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        try
        {
            var email = form["email"].ToString();
            var password = form["password"].ToString();
            if (!CloudLocalEmail.IsValid(email) || string.IsNullOrEmpty(password))
            {
                // Never reach the store for malformed input; verify against the dummy hash directly
                // so the failure still costs a full password hash and timing stays uniform.
                hasher.PerformDummyVerification(password);
                return Render(context, antiforgery, returnUrl, options, oidcEnabled, googleEnabled,
                    CloudLocalSignInPage.FailureMessage, StatusCodes.Status401Unauthorized);
            }

            var result = await authenticator.AuthenticateAsync(email, password, context.RequestAborted);
            if (result.Status != CloudLocalAuthenticationStatus.Succeeded || result.Account is null)
                return Render(context, antiforgery, returnUrl, options, oidcEnabled, googleEnabled,
                    CloudLocalSignInPage.FailureMessage, StatusCodes.Status401Unauthorized);

            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(CloudLocalSession.CreateIdentity(result.Account, options.Issuer)),
                CloudLocalSession.CreateProperties(timeProvider.GetUtcNow(), options.SessionMinutes));
            return Results.Redirect(returnUrl);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (CloudDatabaseFailure.IsDatabaseFailure(exception))
        {
            return Render(context, antiforgery, returnUrl, options, oidcEnabled, googleEnabled,
                CloudLocalSignInPage.UnavailableMessage, StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            gate.Exit();
        }
    }

    private static IResult Render(HttpContext context, IAntiforgery antiforgery, string returnUrl,
        CloudLocalIdentityOptions options, bool oidcEnabled, bool googleEnabled, string message, int statusCode)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        var html = CloudLocalSignInPage.Render(tokens.FormFieldName, tokens.RequestToken ?? string.Empty,
            returnUrl, oidcEnabled, googleEnabled, options.Enabled, message);
        return Results.Content(html, "text/html; charset=utf-8", statusCode: statusCode);
    }
}
