using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace OpenConnect.Docs.Cloud;

public static class CloudIdentityEndpoints
{
    /// <summary>Backward-compatible overload: local identity disabled unless explicitly supplied.</summary>
    public static void MapCloudIdentityEndpoints(this WebApplication app, bool oidcEnabled, bool googleEnabled) =>
        app.MapCloudIdentityEndpoints(oidcEnabled, googleEnabled, CloudLocalIdentityOptions.Disabled);

    public static void MapCloudIdentityEndpoints(this WebApplication app, bool oidcEnabled, bool googleEnabled,
        CloudLocalIdentityOptions local)
    {
        app.MapGet("/cloud/sign-in", (HttpContext context, string? returnUrl, string? error) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!oidcEnabled && !googleEnabled && !local.Enabled)
                return Results.Content(
                    "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><link rel=\"stylesheet\" href=\"/app.css\"><title>Sign-in unavailable | OpenConnect</title></head><body><main class=\"cloud-content\"><h1>Sign-in is unavailable</h1><p role=\"status\">Cloud sign-in has not been set up for this site. You can still browse the public documentation.</p><p><a href=\"/\">Back to documentation</a></p></main></body></html>",
                    "text/html; charset=utf-8",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            var safeReturn = CloudLocalReturnUrl.Resolve(returnUrl);
            var tokens = context.RequestServices.GetService<IAntiforgery>()?.GetAndStoreTokens(context);
            var message = string.Equals(error, "authentication_failed", StringComparison.Ordinal)
                ? CloudLocalSignInPage.AuthenticationFailedMessage
                : null;
            var html = CloudLocalSignInPage.Render(tokens?.FormFieldName ?? "__RequestVerificationToken",
                tokens?.RequestToken ?? string.Empty, safeReturn, oidcEnabled, googleEnabled, local.Enabled, message);
            return Results.Content(html, "text/html; charset=utf-8");
        });
        app.MapGet("/cloud/sign-in/{provider}", (string provider, string? returnUrl) =>
        {
            var scheme = provider switch
            {
                "oidc" when oidcEnabled => OpenIdConnectDefaults.AuthenticationScheme,
                "google" when googleEnabled => CloudIdentity.GoogleScheme,
                _ => null,
            };
            if (scheme is null)
                return Results.NotFound();
            return Results.Challenge(new AuthenticationProperties { RedirectUri = CloudReturnUrl(returnUrl) }, [scheme]);
        });
        app.MapPost("/cloud/step-up/google", async (HttpContext context, IAntiforgery antiforgery, string? returnUrl) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!googleEnabled)
                return Results.NotFound();
            if (!await antiforgery.IsRequestValidAsync(context))
                return Results.BadRequest();
            var properties = CloudGoogleStepUp.Create(context.User, returnUrl);
            return properties is null ? Results.Forbid() : Results.Challenge(properties, [CloudIdentity.GoogleScheme]);
        }).RequireAuthorization();
        app.MapPost("/cloud/sign-out", async (HttpContext context, IAntiforgery antiforgery, IConfiguration configuration) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest();
            }

            var properties = new AuthenticationProperties { RedirectUri = "/" };
            var identity = configuration.GetSection("OpenConnect:Cloud:Identity");
            return Results.SignOut(properties, [.. CloudIdentity.SelectSignOutSchemes(context.User, oidcEnabled, identity)]);
        }).RequireAuthorization();
    }

    public static string CloudReturnUrl(string? value) => CloudLocalReturnUrl.Resolve(value);
}
