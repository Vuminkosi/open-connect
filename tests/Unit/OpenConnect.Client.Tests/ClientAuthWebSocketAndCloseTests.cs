using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using Xunit;

namespace OpenConnect.Client.Tests;

public sealed class ClientAuthWebSocketAndCloseTests
{
    [Fact]
    public void Validate_rejects_BearerToken_mode_without_AccessTokenProvider()
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<ArgumentException>(() =>
            services.AddOpenConnectClient(o =>
            {
                o.ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1/");
                o.Authentication = ClientAuthenticationMode.BearerToken;
            }));

        Assert.Equal("AccessTokenProvider", ex.ParamName);
    }

    [Fact]
    public async Task BearerToken_attaches_authorization_header_to_every_rest_call_and_never_in_url()
    {
        const string token = "oc-secret-bearer-token-42";
        var captured = new ConcurrentQueue<(string Method, string PathAndQuery, string? AuthScheme, string? AuthParam)>();
        var handler = new CaptureHandler((request, _) =>
        {
            captured.Enqueue((
                request.Method.Method,
                request.RequestUri!.PathAndQuery,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter));

            var path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("[]"));
            }

            if (path.EndsWith("/sessions", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(
                    "{\"id\":\"01ARZ3NDEKTSV4RRFFQ69G5FAV\",\"tenantId\":\"01ARZ3NDEKTSV4RRFFQ69G5FAV\",\"principalId\":\"01ARZ3NDEKTSV4RRFFQ69G5FAW\"}"));
            }

            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("[]"));
            }

            if (path.EndsWith("/tasks", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(
                    "{\"id\":\"01ARZ3NDEKTSV4RRFFQ69G5FAV\",\"tenantId\":\"01ARZ3NDEKTSV4RRFFQ69G5FAV\",\"principalId\":\"01ARZ3NDEKTSV4RRFFQ69G5FAW\",\"state\":\"accepted\"}",
                    HttpStatusCode.Accepted));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var services = new ServiceCollection();
        services.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1/");
            o.Authentication = ClientAuthenticationMode.BearerToken;
            o.AccessTokenProvider = _ => ValueTask.FromResult(token);
        });
        services.AddHttpClient<IOpenConnectClient, OpenConnectClient>()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IOpenConnectClient>();

        _ = await client.GetCapabilitiesAsync();
        var session = await client.CreateSessionAsync();
        await foreach (var _ in client.SubscribeEventsAsync(session.Id))
        {
        }

        _ = await client.CreateTaskAsync(new CreateTaskRequest("client-task-1", "idem-1", "hello"));

        Assert.Equal(4, captured.Count);
        Assert.All(captured, item =>
        {
            Assert.Equal("Bearer", item.AuthScheme);
            Assert.Equal(token, item.AuthParam);
            Assert.DoesNotContain(token, item.PathAndQuery, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("secret-token-leak\r\nX-Injected: 1")]
    [InlineData("secret-token-leak with-space")]
    public async Task BearerToken_rejects_invalid_token_without_leaking_token_value(string invalidToken)
    {
        var handler = new CaptureHandler((_, _) => throw new InvalidOperationException("HTTP should not be invoked."));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://gateway.example.test/openconnect/v1/") };
        var options = new OpenConnectClientOptions
        {
            ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1/"),
            Authentication = ClientAuthenticationMode.BearerToken,
            AccessTokenProvider = _ => ValueTask.FromResult(invalidToken)
        };
        var client = new OpenConnectClient(http, Options.Create(options));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetCapabilitiesAsync());
        Assert.DoesNotContain("secret-token-leak", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task None_mode_sends_no_authorization_header_and_never_invokes_token_provider()
    {
        var providerCalls = 0;
        string? capturedAuth = "sentinel";
        var handler = new CaptureHandler((request, _) =>
        {
            capturedAuth = request.Headers.Authorization?.ToString();
            return Task.FromResult(JsonResponse("[]"));
        });

        var services = new ServiceCollection();
        services.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1/");
            o.Authentication = ClientAuthenticationMode.None;
            o.AccessTokenProvider = _ =>
            {
                Interlocked.Increment(ref providerCalls);
                return ValueTask.FromResult("should-not-be-used");
            };
        });
        services.AddHttpClient<IOpenConnectClient, OpenConnectClient>()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IOpenConnectClient>();

        _ = await client.GetCapabilitiesAsync();

        Assert.Equal(0, providerCalls);
        Assert.Null(capturedAuth);
    }

    [Fact]
    public async Task Host_mode_defers_authentication_to_host_http_client_pipeline()
    {
        string? capturedAuth = null;
        var handler = new CaptureHandler((request, _) =>
        {
            capturedAuth = request.Headers.Authorization?.ToString();
            return Task.FromResult(JsonResponse("[]"));
        });

        var services = new ServiceCollection();
        services.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1/");
            o.Authentication = ClientAuthenticationMode.Host;
        });
        services.AddHttpClient<IOpenConnectClient, OpenConnectClient>(c =>
                c.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "HostScheme host-cred"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IOpenConnectClient>();

        _ = await client.GetCapabilitiesAsync();

        Assert.Equal("HostScheme host-cred", capturedAuth);
    }

    [Fact]
    public async Task Cookie_mode_sends_cookies_on_rest_and_same_origin_websocket_without_bearer()
    {
        string? restCookie = null;
        string? restAuth = "sentinel";
        string? wsCookie = null;
        string? wsAuth = "sentinel";

        await using var server = await LoopbackWebSocketServer.StartAsync(
            httpHandler: context =>
            {
                restCookie = context.Request.Headers.Cookie.ToString();
                restAuth = context.Request.Headers.Authorization.FirstOrDefault();
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync("[]");
            },
            wsHandler: async (context, socket) =>
            {
                wsCookie = context.Request.Headers.Cookie.ToString();
                wsAuth = context.Request.Headers.Authorization.FirstOrDefault();
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            });

        var cookies = new CookieContainer();
        cookies.Add(server.BaseUri, new Cookie("oc_session", "cookie-val-123"));

        var services = new ServiceCollection();
        services.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri(server.BaseUri, "/openconnect/v1/");
            o.AllowInsecureHttp = true;
            o.Authentication = ClientAuthenticationMode.Cookie;
            o.Cookies = cookies;
        });

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IOpenConnectClient>();

        _ = await client.GetCapabilitiesAsync();
        await foreach (var _ in ((IRealtimeOpenConnectClient)client).SubscribeEventsWebSocketAsync(new SessionId(Ulid.NewUlid())))
        {
        }

        Assert.Contains("oc_session=cookie-val-123", restCookie, StringComparison.Ordinal);
        Assert.Null(restAuth);
        Assert.Contains("oc_session=cookie-val-123", wsCookie, StringComparison.Ordinal);
        Assert.Null(wsAuth);
    }

    [Fact]
    public async Task BearerToken_attaches_authorization_header_to_same_origin_websocket_handshake()
    {
        const string wsToken = "ws-bearer-token-99";
        string? capturedAuth = null;
        string? capturedQuery = null;

        await using var server = await LoopbackWebSocketServer.StartAsync(
            wsHandler: async (context, socket) =>
            {
                capturedAuth = context.Request.Headers.Authorization.FirstOrDefault();
                capturedQuery = context.Request.QueryString.Value;
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            });

        var services = new ServiceCollection();
        services.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri(server.BaseUri, "/openconnect/v1/");
            o.AllowInsecureHttp = true;
            o.Authentication = ClientAuthenticationMode.BearerToken;
            o.AccessTokenProvider = _ => ValueTask.FromResult(wsToken);
        });

        await using var provider = services.BuildServiceProvider();
        var client = (IRealtimeOpenConnectClient)provider.GetRequiredService<IOpenConnectClient>();

        await foreach (var _ in client.SubscribeEventsWebSocketAsync(new SessionId(Ulid.NewUlid()), afterSequence: 5))
        {
        }

        Assert.Equal($"Bearer {wsToken}", capturedAuth);
        Assert.Equal("?after=5", capturedQuery);
        Assert.DoesNotContain(wsToken, capturedQuery ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubscribeEventsWebSocketAsync_uses_configured_WebSocketAddress_and_blocks_cross_origin_credentials_by_default()
    {
        string? capturedPath = null;
        string? capturedQuery = null;
        string? capturedAuthWithoutOptIn = "sentinel";
        string? capturedAuthWithOptIn = null;

        await using var wsServer = await LoopbackWebSocketServer.StartAsync(
            wsHandler: async (context, socket) =>
            {
                capturedPath = context.Request.Path.Value;
                capturedQuery = context.Request.QueryString.Value;
                var auth = context.Request.Headers.Authorization.FirstOrDefault();
                if (capturedAuthWithoutOptIn == "sentinel")
                {
                    capturedAuthWithoutOptIn = auth;
                }
                else
                {
                    capturedAuthWithOptIn = auth;
                }

                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            });

        var sessionId = new SessionId(Ulid.NewUlid());
        var wsBaseAddress = new Uri($"ws://127.0.0.1:{wsServer.BaseUri.Port}/custom-events/v1");

        // 1. Cross-origin WebSocketAddress with AllowCrossOriginWebSocketCredentials = false (default)
        var services1 = new ServiceCollection();
        services1.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri("http://api.other-origin.test/openconnect/v1/");
            o.WebSocketAddress = wsBaseAddress;
            o.AllowInsecureHttp = true;
            o.Authentication = ClientAuthenticationMode.BearerToken;
            o.AccessTokenProvider = _ => ValueTask.FromResult("origin-bound-token");
        });

        await using (var provider1 = services1.BuildServiceProvider())
        {
            var client1 = (IRealtimeOpenConnectClient)provider1.GetRequiredService<IOpenConnectClient>();
            await foreach (var _ in client1.SubscribeEventsWebSocketAsync(sessionId, afterSequence: 7))
            {
            }
        }

        Assert.Equal($"/custom-events/v1/sessions/{sessionId.Value}/events", capturedPath);
        Assert.Equal("?after=7", capturedQuery);
        Assert.Null(capturedAuthWithoutOptIn);

        // 2. Cross-origin WebSocketAddress with explicit AllowCrossOriginWebSocketCredentials = true
        var services2 = new ServiceCollection();
        services2.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri("http://api.other-origin.test/openconnect/v1/");
            o.WebSocketAddress = wsBaseAddress;
            o.AllowInsecureHttp = true;
            o.AllowCrossOriginWebSocketCredentials = true;
            o.Authentication = ClientAuthenticationMode.BearerToken;
            o.AccessTokenProvider = _ => ValueTask.FromResult("origin-bound-token");
        });

        await using (var provider2 = services2.BuildServiceProvider())
        {
            var client2 = (IRealtimeOpenConnectClient)provider2.GetRequiredService<IOpenConnectClient>();
            await foreach (var _ in client2.SubscribeEventsWebSocketAsync(sessionId, afterSequence: 7))
            {
            }
        }

        Assert.Equal("Bearer origin-bound-token", capturedAuthWithOptIn);
    }

    [Fact]
    public async Task SubscribeEventsWebSocketAsync_falls_back_to_http_base_address_when_WebSocketAddress_is_null()
    {
        string? capturedPath = null;
        string? capturedQuery = null;

        await using var server = await LoopbackWebSocketServer.StartAsync(
            wsHandler: async (context, socket) =>
            {
                capturedPath = context.Request.Path.Value;
                capturedQuery = context.Request.QueryString.Value;
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            });

        var sessionId = new SessionId(Ulid.NewUlid());
        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUri, "/openconnect/v1/") };
        var client = new OpenConnectClient(http);

        await foreach (var _ in client.SubscribeEventsWebSocketAsync(sessionId, afterSequence: 3))
        {
        }

        Assert.Equal($"/openconnect/v1/sessions/{sessionId.Value}/events", capturedPath);
        Assert.Equal("?after=3", capturedQuery);
    }

    [Fact]
    public async Task SubscribeEventsWebSocketAsync_rejects_insecure_WebSocketAddress_when_AllowInsecureHttp_is_false()
    {
        using var http = new HttpClient { BaseAddress = new Uri("https://gateway.example.test/openconnect/v1/") };
        var options = new OpenConnectClientOptions
        {
            ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1/"),
            WebSocketAddress = new Uri("ws://events.example.test/openconnect/v1/"),
            AllowInsecureHttp = false
        };
        var client = new OpenConnectClient(http, Options.Create(options));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.SubscribeEventsWebSocketAsync(new SessionId(Ulid.NewUlid())))
            {
            }
        });
    }

    [Fact]
    public async Task SubscribeEventsWebSocketAsync_normal_close_acknowledges_handshake_and_completes_cleanly()
    {
        var serverSawClosed = new TaskCompletionSource<WebSocketState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionId = new SessionId(Ulid.NewUlid());

        await using var server = await LoopbackWebSocketServer.StartAsync(
            wsHandler: async (_, socket) =>
            {
                var payload = Encoding.UTF8.GetBytes($"{{\"type\":\"registered\",\"sessionId\":\"{sessionId.Value}\",\"connectionId\":\"conn-1\"}}");
                await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "session ended", CancellationToken.None);
                serverSawClosed.TrySetResult(socket.State);
            });

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUri, "/openconnect/v1/") };
        var client = new OpenConnectClient(http);

        var received = new List<EventRecord>();
        await foreach (var evt in client.SubscribeEventsWebSocketAsync(sessionId))
        {
            received.Add(evt);
        }

        Assert.Single(received);
        Assert.Equal("registered", received[0].Type);
        Assert.Equal(WebSocketState.Closed, await serverSawClosed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SubscribeEventsWebSocketAsync_policy_violation_close_acknowledges_handshake_and_throws_with_status_and_bounded_description()
    {
        var serverSawClosed = new TaskCompletionSource<WebSocketState>(TaskCreationOptions.RunContinuationsAsynchronously);
        // RFC 6455 limits control frame payloads to 125 bytes (123 bytes for close reason after 2-byte status code),
        // so also unit-test the 256-char bound directly on OpenConnectWebSocketClosedException below.
        const string serverReason = "Unable to register session connection.\r\npolicy-denied";

        await using var server = await LoopbackWebSocketServer.StartAsync(
            wsHandler: async (_, socket) =>
            {
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, serverReason, CancellationToken.None);
                serverSawClosed.TrySetResult(socket.State);
            });

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUri, "/openconnect/v1/") };
        var client = new OpenConnectClient(http);

        var ex = await Assert.ThrowsAsync<OpenConnectWebSocketClosedException>(async () =>
        {
            await foreach (var _ in client.SubscribeEventsWebSocketAsync(new SessionId(Ulid.NewUlid())))
            {
            }
        });

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, ex.CloseStatus);
        Assert.NotNull(ex.CloseStatusDescription);
        Assert.DoesNotContain('\r', ex.CloseStatusDescription);
        Assert.DoesNotContain('\n', ex.CloseStatusDescription);
        Assert.Contains("Unable to register session connection.", ex.CloseStatusDescription, StringComparison.Ordinal);
        Assert.Equal(WebSocketState.Closed, await serverSawClosed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void OpenConnectWebSocketClosedException_bounds_and_sanitizes_long_close_description()
    {
        var oversized = new string('a', 400) + "\r\nsecret";
        var ex = new OpenConnectWebSocketClosedException(WebSocketCloseStatus.PolicyViolation, oversized);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, ex.CloseStatus);
        Assert.NotNull(ex.CloseStatusDescription);
        Assert.Equal(OpenConnectWebSocketClosedException.MaxCloseDescriptionLength, ex.CloseStatusDescription!.Length);
        Assert.DoesNotContain('\r', ex.CloseStatusDescription);
        Assert.DoesNotContain('\n', ex.CloseStatusDescription);
    }

    [Fact]
    public async Task SubscribeEventsWebSocketAsync_abrupt_disconnect_throws_WebSocketException()
    {
        await using var server = await LoopbackWebSocketServer.StartAsync(
            wsHandler: (context, _) =>
            {
                context.Abort();
                return Task.CompletedTask;
            });

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUri, "/openconnect/v1/") };
        var client = new OpenConnectClient(http);

        await Assert.ThrowsAsync<WebSocketException>(async () =>
        {
            await foreach (var _ in client.SubscribeEventsWebSocketAsync(new SessionId(Ulid.NewUlid())))
            {
            }
        });
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class CaptureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class LoopbackWebSocketServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private LoopbackWebSocketServer(WebApplication app, Uri baseUri)
        {
            _app = app;
            BaseUri = baseUri;
        }

        public Uri BaseUri { get; }

        public static async Task<LoopbackWebSocketServer> StartAsync(
            Func<HttpContext, WebSocket, Task>? wsHandler = null,
            Func<HttpContext, Task>? httpHandler = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.UseWebSockets();
            app.Run(async context =>
            {
                if (context.WebSockets.IsWebSocketRequest)
                {
                    using var socket = await context.WebSockets.AcceptWebSocketAsync("openconnect.v1");
                    if (wsHandler is not null)
                    {
                        await wsHandler(context, socket);
                    }

                    return;
                }

                if (httpHandler is not null)
                {
                    await httpHandler(context);
                    return;
                }

                context.Response.StatusCode = StatusCodes.Status404NotFound;
            });

            await app.StartAsync();
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            return new LoopbackWebSocketServer(app, new Uri(addresses.Addresses.Single()));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
