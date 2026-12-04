using System.Net;
using System.Text;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Minimal, dependency-free sign-in page shared by the GET form and POST failure responses.
/// All interpolated values are HTML-encoded. Local failures use one generic message.
/// </summary>
public static class CloudLocalSignInPage
{
    public const string FailureMessage = "Sign-in could not be completed. Check your email and password and try again.";
    public const string UnavailableMessage = "Sign-in is temporarily unavailable. Please try again.";
    public const string AuthenticationFailedMessage = "Sign-in could not be completed. Please try again.";

    public static string Render(
        string formFieldName,
        string requestToken,
        string returnUrl,
        bool oidcEnabled,
        bool googleEnabled,
        bool localEnabled,
        string? message)
    {
        var encodedReturn = WebUtility.UrlEncode(returnUrl);
        var html = new StringBuilder();
        html.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append("<link rel=\"stylesheet\" href=\"/app.css\"><title>Sign in to OpenConnect Cloud</title></head>")
            .Append("<body><main class=\"cloud-content\"><h1>Sign in to OpenConnect Cloud</h1>");
        if (!string.IsNullOrEmpty(message))
            html.Append("<p role=\"alert\">").Append(WebUtility.HtmlEncode(message)).Append("</p>");

        if (localEnabled)
        {
            html.Append("<form method=\"post\" action=\"/cloud/sign-in/local\" novalidate>")
                .Append("<input type=\"hidden\" name=\"").Append(WebUtility.HtmlEncode(formFieldName))
                .Append("\" value=\"").Append(WebUtility.HtmlEncode(requestToken)).Append("\" />")
                .Append("<input type=\"hidden\" name=\"returnUrl\" value=\"")
                .Append(WebUtility.HtmlEncode(returnUrl)).Append("\" />")
                .Append("<p><label for=\"local-email\">Email</label>")
                .Append("<input id=\"local-email\" name=\"email\" type=\"email\" autocomplete=\"username\" required /></p>")
                .Append("<p><label for=\"local-password\">Password</label>")
                .Append("<input id=\"local-password\" name=\"password\" type=\"password\" autocomplete=\"current-password\" required /></p>")
                .Append("<p><button type=\"submit\">Sign in</button></p>")
                .Append("</form>");
        }

        if (oidcEnabled)
            html.Append("<p><a class=\"button\" href=\"/cloud/sign-in/oidc?returnUrl=").Append(encodedReturn)
                .Append("\">Sign in with your identity provider</a></p>");
        if (googleEnabled)
            html.Append("<p><a class=\"button\" href=\"/cloud/sign-in/google?returnUrl=").Append(encodedReturn)
                .Append("\">Sign in with Google</a></p>");

        html.Append("<p><a href=\"/\">Back to documentation</a></p></main></body></html>");
        return html.ToString();
    }
}
