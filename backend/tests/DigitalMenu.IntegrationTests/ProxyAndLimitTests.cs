using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using DigitalMenu.Api.Auth;
using DigitalMenu.Api.Hosting;
using DigitalMenu.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DigitalMenu.IntegrationTests;

/// <summary>
/// Listeners and limits over real loopback sockets: TestServer has no ports or peers, so it cannot prove any of this.
/// No database is needed. The client plays the proxy, so it writes the forwarded headers itself.
/// </summary>
public sealed class ProxyAndLimitTests
{
    private const string Menu = "/api/v1/public/restaurants/by-slug/none";

    [Fact]
    public async Task Https_and_client_address_come_from_the_proxy_only()
    {
        await using var app = new App();
        // Without the header, or from any other machine address, the request counts as plain HTTP.
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Send(app.Client, "/api/v1/auth/csrf")).StatusCode);
        using (var stranger = App.Http(IPAddress.Parse("127.0.0.2")))
            Assert.Equal(HttpStatusCode.BadRequest, (await app.Send(app.Client, "/api/v1/auth/csrf", "203.0.113.1", http: stranger)).StatusCode);
        var response = await app.Send(app.Client, "/api/v1/auth/csrf", "203.0.113.1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.All(response.Headers.GetValues("Set-Cookie"), cookie => Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase));
        // A proxy that appends instead of overwriting would let a visitor choose an address: refuse.
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Send(app.Client, "/api/v1/auth/csrf", "198.51.100.9, 203.0.113.1")).StatusCode);
    }

    [Fact]
    public async Task Each_visitor_has_a_separate_menu_allowance()
    {
        await using var app = new App();
        for (var i = 0; i < RateLimits.PublicMenuPerMinute; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Client, Menu, "203.0.113.1")).StatusCode);
        var refused = await app.Send(app.Client, Menu, "203.0.113.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Client, Menu, "203.0.113.2")).StatusCode);
    }

    [Fact]
    public async Task A_forged_address_from_an_untrusted_peer_does_not_escape_the_limit()
    {
        await using var app = new App();
        using var stranger = App.Http(IPAddress.Parse("127.0.0.2"));
        for (var i = 0; i < RateLimits.PublicMenuPerMinute; i++)
            await app.Send(app.Client, Menu, "203.0.113." + i, http: stranger);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Send(app.Client, Menu, "203.0.113.250", http: stranger)).StatusCode);
        // Nor does it use up the allowance of the address it claimed.
        Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Client, Menu, "203.0.113.250")).StatusCode);
    }

    [Fact]
    public async Task Sign_in_and_setup_share_ten_attempts_and_session_calls_do_not_use_them()
    {
        await using var app = new App();
        const string owner = "203.0.113.1";
        for (var i = 0; i < RateLimits.SessionPerMinute; i++)
            Assert.Equal(HttpStatusCode.OK, (await app.Send(app.Client, "/api/v1/auth/csrf", owner)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Send(app.Client, "/api/v1/auth/csrf", owner)).StatusCode);
        // 400: no CSRF token. The attempt still counts, because the limit runs first.
        for (var i = 0; i < RateLimits.SignInPerMinute; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await app.Send(app.Client, i % 2 == 0 ? "/api/v1/auth/login" : "/api/v1/auth/onboarding", owner, post: true)).StatusCode);
        foreach (var path in new[] { "/api/v1/auth/login", "/api/v1/auth/onboarding" })
            Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Send(app.Client, path, owner, post: true)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Send(app.Client, "/api/v1/auth/login", "203.0.113.2", post: true)).StatusCode);
    }

    [Fact]
    public async Task Refused_session_calls_are_counted_too()
    {
        await using var app = new App();
        for (var i = 0; i < RateLimits.SessionPerMinute; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.Send(app.Client, i % 2 == 0 ? "/api/v1/auth/me" : "/api/v1/auth/logout", "203.0.113.1", post: i % 2 != 0)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Send(app.Client, "/api/v1/auth/me", "203.0.113.1")).StatusCode);
    }

    [Fact]
    public async Task Both_listeners_are_bound_to_this_machine_only()
    {
        await using var app = new App();
        Assert.Equal(new[] { "http://127.0.0.1:" + app.Client, "http://127.0.0.1:" + app.Ssr }.Order(), app.Addresses.Order());
    }

    [Fact]
    public async Task The_eleventh_sign_in_is_refused_without_any_session_call()
    {
        await using var app = new App();
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await app.Send(app.Client, "/api/v1/auth/login", "203.0.113.1", post: true)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Send(app.Client, "/api/v1/auth/login", "203.0.113.1", post: true)).StatusCode);
    }

    [Fact]
    public async Task Ssr_listener_serves_public_menu_reads_only_and_ignores_headers()
    {
        await using var app = new App();
        Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Ssr, Menu)).StatusCode);
        Assert.Equal(1, app.Reader.Calls);
        foreach (var path in new[] { "/api/v1/auth/csrf", "/api/v1/auth/me", "/api/v1/admin/items", "/api/v1/platform/restaurants",
            "/api/health/live", "/api/health/ready", "/api/openapi/v1.json", "/unknown" })
            Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Ssr, path, "203.0.113.1", host: "127.0.0.1:" + app.Client)).StatusCode);
        foreach (var path in new[] { "/api/v1/auth/login", Menu })
            Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Ssr, path, "203.0.113.1", post: true)).StatusCode);
        Assert.Equal(1, app.Reader.Calls);
        // Host cannot turn the client listener into the SSR one: the visitor limit still applies.
        for (var i = 0; i < RateLimits.PublicMenuPerMinute; i++) await app.Send(app.Client, Menu, "203.0.113.1", host: "127.0.0.1:" + app.Ssr);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Send(app.Client, Menu, "203.0.113.1", host: "127.0.0.1:" + app.Ssr)).StatusCode);
    }

    [Fact]
    public async Task Ssr_carries_more_than_one_visitor_allowance_and_paces_beyond_the_burst()
    {
        await using var app = new App();
        await app.Send(app.Ssr, Menu); // Start-up time must not count.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var batch = 0; batch < 3; batch++)
            Assert.All(await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => app.Send(app.Ssr, Menu))),
                response => Assert.Equal(HttpStatusCode.NotFound, response.StatusCode));
        // 300 calls, 200 at once and the rest at 50 a second: at least about two seconds.
        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(1.7), "The SSR rate cap did not apply: " + clock.Elapsed);
    }

    [Fact]
    public async Task Ssr_overload_is_bounded_and_refused_with_retry_after_while_clients_are_served()
    {
        await using var app = new App();
        app.Reader.Gate = new TaskCompletionSource();
        var pending = Enumerable.Range(0, RateLimits.SsrConcurrent + RateLimits.SsrQueue + 10).Select(_ => app.Send(app.Ssr, Menu)).ToList();
        // Only the ten calls beyond the queue can finish while the reader is held.
        for (var i = 0; i < 10; i++)
        {
            var finished = await Task.WhenAny(pending).WaitAsync(TimeSpan.FromSeconds(20));
            pending.Remove(finished);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await finished).StatusCode);
            Assert.NotNull((await finished).Headers.RetryAfter);
        }
        // The admitted calls may reach the reader after the refusals come back.
        for (var i = 0; i < 200 && app.Reader.Calls < RateLimits.SsrConcurrent; i++) await Task.Delay(50);
        await Task.Delay(200);
        Assert.Equal(RateLimits.SsrConcurrent, app.Reader.Calls);
        // Both answers come after the limits. 400: invalid language, refused before the held reader.
        Assert.Equal(HttpStatusCode.OK, (await app.Send(app.Client, "/api/v1/auth/csrf", "203.0.113.1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Send(app.Client, Menu + "?lang=xx", "203.0.113.1")).StatusCode);
        app.Reader.Gate.SetResult();
        Assert.All(await Task.WhenAll(pending), response => Assert.Equal(HttpStatusCode.NotFound, response.StatusCode));
    }

    [Theory]
    [InlineData("203.0.113.1", "203.0.113.1")]
    [InlineData("::ffff:203.0.113.1", "203.0.113.1")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    public void Client_key_groups_an_ipv6_network(string address, string key) => Assert.Equal(key, RateLimits.ClientKey(IPAddress.Parse(address)));

    [Theory]
    [InlineData(null, null)]
    [InlineData("5080", null)]
    [InlineData(null, "5081")]
    [InlineData("5080", "5080")]
    [InlineData("80", "5081")]
    [InlineData("5080", "70000")]
    public async Task Incomplete_listener_settings_stop_the_start(string? client, string? ssr)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseEnvironment("Production").UseSetting("Listeners:ClientPort", client).UseSetting("Listeners:SsrPort", ssr));
        Assert.Contains("Listeners:", Assert.Throws<InvalidOperationException>(() => factory.CreateClient()).Message);
    }

    [Fact]
    public async Task Without_listener_settings_forwarded_headers_are_ignored()
    {
        await using var factory = new WebApplicationFactory<Program>(); // Development
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/csrf");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-For", "203.0.113.1");
        Assert.Equal(HttpStatusCode.BadRequest, (await factory.CreateClient().SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Readiness_answers_this_machine_only_even_if_the_proxy_forwards_it()
    {
        await using var app = new App();
        const string ready = "/api/health/ready";
        // Reached: unhealthy, because these tests have no database.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Send(app.Client, ready)).StatusCode);
        // A visitor, a visitor claiming to be local, and a proxy that appended (headers then ignored).
        foreach (var address in new[] { "203.0.113.1", "127.0.0.1", "127.0.0.1, 203.0.113.1" })
            Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Client, ready, address)).StatusCode);
        // A proxy that sets no forwarded header but passes the public host.
        Assert.Equal(HttpStatusCode.NotFound, (await app.Send(app.Client, ready, host: "menu.example.test")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Send(app.Client, "/api/health/live", "203.0.113.1", host: "menu.example.test")).StatusCode);
    }

    private sealed class StubReader : IPublicMenuReader
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource? Gate { get; set; }
        public async Task<PublicMenu?> ReadAsync(string identifier, bool bySlug, string locale, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            if (Gate is not null) await Gate.Task.WaitAsync(cancellationToken);
            return null;
        }
    }

    private sealed class App : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        private readonly HttpClient proxy = Http(IPAddress.Loopback);
        public int Client { get; }
        public int Ssr { get; }
        public StubReader Reader { get; } = new();
        public ICollection<string> Addresses => factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;

        public App()
        {
            using (TcpListener one = new(IPAddress.Loopback, 0), two = new(IPAddress.Loopback, 0))
            {
                one.Start();
                two.Start();
                Client = ((IPEndPoint)one.LocalEndpoint).Port;
                Ssr = ((IPEndPoint)two.LocalEndpoint).Port;
            }
            factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Production")
                .UseSetting("Listeners:ClientPort", Client.ToString()).UseSetting("Listeners:SsrPort", Ssr.ToString())
                .UseSetting("DataProtection:KeysPath", TestKeys.Shared)
                .ConfigureServices(s => s.Replace(ServiceDescriptor.Singleton<IPublicMenuReader>(Reader))));
            factory.UseKestrel();
            factory.StartServer();
        }

        public static HttpClient Http(IPAddress from) => new(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(from, 0));
                    await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        });

        public async Task<HttpResponseMessage> Send(int port, string path, string? address = null, bool post = false, string? host = null, HttpClient? http = null)
        {
            using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, "http://127.0.0.1:" + port + path);
            if (address is not null)
            {
                request.Headers.Add("X-Forwarded-For", address);
                request.Headers.Add("X-Forwarded-Proto", "https");
            }
            if (host is not null) request.Headers.Host = host;
            if (post) request.Content = JsonContent.Create(new LoginRequest("owner@example.test", "not-a-real-password"));
            return await (http ?? proxy).SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            proxy.Dispose();
            await factory.DisposeAsync();
        }
    }
}
