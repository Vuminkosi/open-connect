using System.Net;
using System.Text;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Minimal, dependency-free sign-in page shared by the GET form and POST failure responses.
/// All interpolated values are HTML-encoded. Local failures use one generic message.
/// Styling is a self-contained inline block (no external stylesheet or JS) so the page renders
/// correctly in isolation and respects the user's light/dark preference via CSS.
/// </summary>
public static class CloudLocalSignInPage
{
    public const string FailureMessage = "Sign-in could not be completed. Check your email and password and try again.";
    public const string UnavailableMessage = "Sign-in is temporarily unavailable. Please try again.";
    public const string AuthenticationFailedMessage = "Sign-in could not be completed. Please try again.";

    private const string BrandMark = """
        <svg width="40" height="40" viewBox="0 0 40 40" fill="none" xmlns="http://www.w3.org/2000/svg" focusable="false">
          <rect width="40" height="40" rx="11" fill="rgba(255,255,255,0.16)"/>
          <path d="M20 12v7M20 19l-7 7M20 19l7 7" stroke="#ffffff" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" opacity="0.9"/>
          <circle cx="20" cy="11" r="4.5" fill="#ffffff"/>
          <circle cx="13" cy="26" r="4.5" fill="#ffffff"/>
          <circle cx="27" cy="26" r="4.5" fill="#ffffff"/>
        </svg>
        """;

    private const string Styles = """
        <style>
        :root {
          --brand: #4F46E5;
          --brand-strong: #4338CA;
          --brand-deep: #3730A3;
          --brand-focus: #6366F1;
          --canvas: #F7F8FA;
          --surface: #FFFFFF;
          --surface-2: #F1F5F9;
          --text: #111827;
          --text-2: #475569;
          --text-3: #64748B;
          --border: #DCE2EA;
          --border-strong: #CBD5E1;
          --danger: #C6283D;
          --danger-bg: #FDECEE;
          --danger-border: #F3C1C7;
          --on-brand: #FFFFFF;
          color-scheme: light;
        }
        @media (prefers-color-scheme: dark) {
          :root {
            --brand: #4F46E5;
            --brand-strong: #4338CA;
            --brand-deep: #3730A3;
            --brand-focus: #A5B4FC;
            --canvas: #0B1018;
            --surface: #171F2B;
            --surface-2: #253244;
            --text: #F8FAFC;
            --text-2: #CBD5E1;
            --text-3: #94A3B8;
            --border: #334155;
            --border-strong: #475569;
            --danger: #FB7185;
            --danger-bg: #2A151B;
            --danger-border: #5B2330;
            color-scheme: dark;
          }
        }
        * { box-sizing: border-box; }
        html, body { margin: 0; padding: 0; }
        body {
          font-family: Inter, system-ui, -apple-system, "Segoe UI", Roboto, Helvetica, Arial, sans-serif;
          background: var(--canvas);
          color: var(--text);
          min-height: 100vh;
          line-height: 1.5;
          -webkit-font-smoothing: antialiased;
        }
        a { color: inherit; }
        .visually-hidden {
          position: absolute;
          width: 1px;
          height: 1px;
          margin: -1px;
          padding: 0;
          border: 0;
          clip: rect(0 0 0 0);
          clip-path: inset(50%);
          overflow: hidden;
          white-space: nowrap;
        }

        /* Brand panel */
        .gate-brand {
          position: relative;
          overflow: hidden;
          display: flex;
          align-items: center;
          padding: 28px 24px;
          background: linear-gradient(150deg, var(--brand) 0%, var(--brand-strong) 55%, var(--brand-deep) 100%);
          color: #FFFFFF;
        }
        .gate-brand::before {
          content: "";
          position: absolute;
          inset: 0;
          background:
            radial-gradient(circle at 88% 12%, rgba(255,255,255,0.16) 0%, rgba(255,255,255,0) 46%),
            radial-gradient(circle at 10% 94%, rgba(255,255,255,0.08) 0%, rgba(255,255,255,0) 42%);
          pointer-events: none;
        }
        .brand-inner { position: relative; width: 100%; max-width: 460px; }
        .brand-lockup { display: flex; align-items: center; gap: 14px; }
        .brand-mark { display: inline-flex; flex: none; }
        .brand-name { font-size: 1.4rem; font-weight: 700; letter-spacing: -0.01em; }
        .brand-tag {
          display: none;
          margin: 12px 0 0;
          font-size: 0.72rem;
          font-weight: 600;
          letter-spacing: 0.16em;
          text-transform: uppercase;
          color: #FFFFFF;
        }
        .brand-lede {
          margin: 16px 0 16px;
          font-size: clamp(1.6rem, 2.6vw, 2.3rem);
          line-height: 1.14;
          font-weight: 700;
          letter-spacing: -0.02em;
          color: #FFFFFF;
        }
        .brand-copy {
          margin: 0 0 28px;
          font-size: 1rem;
          line-height: 1.6;
          color: rgba(255,255,255,0.85);
        }
        .brand-points { list-style: none; margin: 0; padding: 0; display: grid; gap: 12px; }
        .brand-points li {
          display: flex;
          align-items: flex-start;
          gap: 10px;
          font-size: 0.92rem;
          color: rgba(255,255,255,0.88);
        }
        .brand-points li::before {
          content: "";
          flex: none;
          width: 7px;
          height: 7px;
          margin-top: 6px;
          border-radius: 50%;
          background: rgba(255,255,255,0.9);
        }
        .brand-lede, .brand-copy, .brand-points { display: none; }

        /* Form panel */
        .gate-panel {
          display: flex;
          align-items: center;
          justify-content: center;
          padding: 40px 16px;
        }
        .card {
          width: 100%;
          max-width: 400px;
          background: var(--surface);
          border: 1px solid var(--border);
          border-radius: 12px;
          padding: 20px;
          box-shadow: 0 1px 2px rgba(16,24,40,0.06), 0 12px 32px rgba(16,24,40,0.07);
        }
        .card h1 {
          margin: 0 0 6px;
          font-size: 1.5rem;
          font-weight: 700;
          letter-spacing: -0.01em;
        }
        .card-sub { margin: 0 0 24px; font-size: 0.95rem; color: var(--text-2); }
        .alert {
          margin: 0 0 20px;
          padding: 12px 14px;
          border: 1px solid var(--danger-border);
          border-radius: 8px;
          background: var(--danger-bg);
          color: var(--danger);
          font-size: 0.9rem;
          line-height: 1.45;
        }
        .field { margin-bottom: 16px; }
        .field label {
          display: block;
          margin-bottom: 6px;
          font-size: 0.875rem;
          font-weight: 600;
          color: var(--text);
        }
        .req { color: var(--danger); }
        .field input {
          width: 100%;
          padding: 11px 12px;
          font: inherit;
          font-size: 0.95rem;
          color: var(--text);
          background: var(--surface);
          border: 1px solid var(--border-strong);
          border-radius: 8px;
          transition: border-color 0.15s ease, box-shadow 0.15s ease;
        }
        .field input:hover { border-color: var(--text-3); }
        .field input:focus-visible {
          border-color: var(--brand);
          outline: 2px solid var(--brand-focus);
          outline-offset: 2px;
        }
        .btn-primary {
          display: inline-flex;
          align-items: center;
          justify-content: center;
          width: 100%;
          margin-top: 8px;
          padding: 12px 16px;
          font: inherit;
          font-size: 0.95rem;
          font-weight: 600;
          color: var(--on-brand);
          background: var(--brand);
          border: 1px solid var(--brand);
          border-radius: 8px;
          cursor: pointer;
          transition: background-color 0.15s ease, border-color 0.15s ease, transform 0.05s ease;
        }
        .btn-primary:hover { background: var(--brand-strong); border-color: var(--brand-strong); }
        .btn-primary:active { transform: translateY(1px); }
        .btn-primary:focus-visible { outline: 3px solid var(--brand-focus); outline-offset: 2px; }
        .btn-primary:disabled { opacity: 0.55; cursor: not-allowed; }
        .divider {
          border: none;
          border-top: 1px solid var(--border);
          margin: 24px 0 16px;
          position: relative;
        }
        .divider::before {
          content: attr(aria-label);
          position: absolute;
          left: 50%;
          top: 50%;
          transform: translate(-50%, -50%);
          padding: 0 12px;
          background: var(--surface);
          font-size: 0.8rem;
          color: var(--text-2);
          white-space: nowrap;
        }
        .providers { display: grid; gap: 10px; }
        .provider {
          display: inline-flex;
          align-items: center;
          justify-content: center;
          padding: 11px 16px;
          font-size: 0.95rem;
          font-weight: 500;
          color: var(--text);
          background: var(--surface);
          border: 1px solid var(--border-strong);
          border-radius: 8px;
          text-decoration: none;
          transition: background-color 0.15s ease, border-color 0.15s ease;
        }
        .provider:hover { background: var(--surface-2); border-color: var(--text-3); }
        .provider:focus-visible { outline: 3px solid var(--brand-focus); outline-offset: 2px; }
        .back { margin: 24px 0 0; text-align: center; font-size: 0.875rem; }
        .back a { color: var(--text-2); text-decoration: none; }
        .back a:hover { color: var(--brand); text-decoration: underline; }
        .back a:focus-visible { outline: 3px solid var(--brand-focus); outline-offset: 2px; border-radius: 3px; }

        /* Responsive: split panel and compact brand lede from 640px, full brand from 900px. */
        @media (min-width: 640px) {
          .gate {
            display: grid;
            grid-template-columns: minmax(300px, 0.9fr) minmax(0, 1.1fr);
            min-height: 100vh;
          }
          .gate-brand { padding: 48px 40px; }
          .gate-panel { padding: 48px 24px; }
          .card { padding: 32px; }
          .brand-tag { display: block; }
          .brand-lede { display: block; }
        }
        @media (min-width: 900px) {
          .gate-brand { padding: 56px; }
          .brand-lockup { margin-bottom: 40px; }
          .brand-tag { margin: 0 0 16px; }
          .brand-copy { display: block; }
          .brand-points { display: grid; }
        }

        @media (prefers-reduced-motion: reduce) {
          * { transition: none !important; animation: none !important; }
        }
        </style>
        """;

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
        var returnForLink = WebUtility.HtmlEncode(encodedReturn);
        var fieldName = WebUtility.HtmlEncode(formFieldName);
        var token = WebUtility.HtmlEncode(requestToken);
        var returnHidden = WebUtility.HtmlEncode(returnUrl);

        var alert = string.IsNullOrEmpty(message)
            ? string.Empty
            : $"<div class=\"alert\" role=\"alert\">{WebUtility.HtmlEncode(message)}</div>";

        // novalidate is intentional anti-enumeration: `required` still conveys aria-required; the server fails closed with one generic message.
        var form = localEnabled
            ? $"""
                <form method="post" action="/cloud/sign-in/local" novalidate>
                  <p class="visually-hidden">All fields are required.</p>
                  <input type="hidden" name="{fieldName}" value="{token}" />
                  <input type="hidden" name="returnUrl" value="{returnHidden}" />
                  <div class="field">
                    <label for="local-email">Email <span class="req" aria-hidden="true">*</span></label>
                    <input id="local-email" name="email" type="email" autocomplete="username" required />
                  </div>
                  <div class="field">
                    <label for="local-password">Password <span class="req" aria-hidden="true">*</span></label>
                    <input id="local-password" name="password" type="password" autocomplete="current-password" required />
                  </div>
                  <button type="submit" class="btn-primary">Sign in</button>
                </form>
                """
            : string.Empty;

        var providerLinks = new StringBuilder();
        if (oidcEnabled)
            providerLinks.Append("<a class=\"provider\" href=\"/cloud/sign-in/oidc?returnUrl=")
                .Append(returnForLink).Append("\">Sign in with your identity provider</a>");
        if (googleEnabled)
            providerLinks.Append("<a class=\"provider\" href=\"/cloud/sign-in/google?returnUrl=")
                .Append(returnForLink).Append("\">Sign in with Google</a>");
        var providerSection = providerLinks.Length == 0
            ? string.Empty
            : $"{(localEnabled ? "<hr class=\"divider\" aria-label=\"or continue with\">" : string.Empty)}" +
              $"<div class=\"providers\">{providerLinks}</div>";

        return $"""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Sign in to OpenConnect Cloud</title>
            {Styles}
            </head>
            <body>
            <main class="gate">
              <section class="gate-brand" aria-label="OpenConnect Cloud">
                <div class="brand-inner">
                  <div class="brand-lockup">
                    <span class="brand-mark" aria-hidden="true">{BrandMark}</span>
                    <span class="brand-name">OpenConnect Cloud</span>
                  </div>
                  <p class="brand-tag">Privacy-first &middot; Model-agnostic</p>
                  <p class="brand-lede">The gateway to private, model-agnostic AI.</p>
                  <p class="brand-copy">Build and run AI applications with privacy by default.</p>
                  <ul class="brand-points">
                    <li>Privacy firewall enabled by default</li>
                    <li>Bring your own models &mdash; no vendor lock-in</li>
                    <li>Open-source framework you can self-host</li>
                  </ul>
                </div>
              </section>
              <section class="gate-panel">
                <div class="card">
                  <h1>Sign in</h1>
                  <p class="card-sub">Use your OpenConnect Cloud account to continue.</p>
                  {alert}
                  {form}
                  {providerSection}
                  <p class="back"><a href="/">Back to documentation</a></p>
                </div>
              </section>
            </main>
            </body>
            </html>
            """;
    }
}
