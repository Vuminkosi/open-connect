namespace OpenConnect.Docs.Services;

// The factory owns the underlying handler pool; the circuit owns only its clients.
internal sealed class DocumentationAssistantGatewayTransport : IDisposable
{
    internal DocumentationAssistantGatewayTransport(IHttpMessageHandlerFactory factory, IDocumentationAssistantTokenSource session, Uri gateway, bool allowInsecureHttp)
    {
        var inner = new HttpMessageInvoker(factory.CreateHandler(nameof(OpenConnect.Client.IOpenConnectClient)), disposeHandler: false);
        var authorization = new DocumentationAssistantAuthorizationHandler(session, gateway, allowInsecureHttp)
        {
            InnerHandler = new ForwardingHandler(inner)
        };
        Client = new HttpClient(authorization) { BaseAddress = gateway };
    }

    internal HttpClient Client { get; }
    public void Dispose() => Client.Dispose();

    private sealed class ForwardingHandler(HttpMessageInvoker client) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            client.SendAsync(request, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                client.Dispose();
            base.Dispose(disposing);
        }
    }
}
