using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DigitalMenu.Api.Hosting;
using DigitalMenu.Domain;
using DigitalMenu.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static DigitalMenu.IntegrationTests.AuthenticationTests;

namespace DigitalMenu.IntegrationTests;

internal static class TestKeys
{
    /// <summary>For tests that need a Production start but not a specific key set.</summary>
    public static string Shared { get; } = Create();

    public static string Create()
    {
        var path = Path.Combine(Path.GetTempPath(), "DigitalMenu.Tests.Keys", Guid.NewGuid().ToString("N"));
        return OperatingSystem.IsWindows() ? Directory.CreateDirectory(path).FullName
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
    }
}

public sealed class KeysAndReadinessTests
{
    private const string Session = "__Host-DigitalMenu.Session";

    [SqlServerFact]
    public async Task Sessions_csrf_tokens_and_setup_links_survive_a_new_release_folder()
    {
        await using var fixture = await AuthFixture.Create();
        var keys = TestKeys.Create();
        string setup;
        Browser before;
        await using (var release = Release(fixture.Connection, keys, TestKeys.Create()))
        {
            before = new Browser(release);
            await before.Csrf();
            Assert.Equal(HttpStatusCode.NoContent, (await before.Login(fixture.Password)).StatusCode);
            await before.Csrf();
            setup = await WithOwner(release, (users, owner) => users.GeneratePasswordResetTokenAsync(owner));
        }
        // Checking a session needs SQL, so without SQL these answers prove that it was not checked.
        await using (var noSql = Release(Unreachable, keys, TestKeys.Create()))
        {
            using var client = new Browser(noSql).Client;
            async Task<HttpStatusCode> Get(string path, bool session = true)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                if (session) request.Headers.Add("Cookie", Session + "=" + before.Cookies[Session]);
                return (await client.SendAsync(request)).StatusCode;
            }
            Assert.Equal(HttpStatusCode.OK, await Get("/api/health/live"));
            // 400: invalid language, refused before the menu is read.
            Assert.Equal(HttpStatusCode.BadRequest, await Get("/api/v1/public/restaurants/by-slug/a?lang=xx"));
            for (var i = 0; i < RateLimits.SessionPerMinute; i++) Assert.Equal(HttpStatusCode.OK, await Get("/api/v1/auth/csrf", session: false));
            Assert.Equal(HttpStatusCode.TooManyRequests, await Get("/api/v1/auth/me"));
        }
        // Same folder change, but with a new key set: this is what the setting prevents.
        await using (var lostKeys = Release(fixture.Connection, TestKeys.Create(), TestKeys.Create()))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Resume(before, lostKeys).Send(HttpMethod.Get, "/me")).StatusCode);
            Assert.False(await WithOwner(lostKeys, (users, owner) => Valid(users, owner, setup)));
        }
        await using (var release = Release(fixture.Connection, keys, TestKeys.Create()))
        {
            var after = Resume(before, release);
            Assert.Equal(HttpStatusCode.OK, (await after.Send(HttpMethod.Get, "/me")).StatusCode);
            Assert.True(await WithOwner(release, (users, owner) => Valid(users, owner, setup)));
            Assert.Equal(HttpStatusCode.NoContent, (await after.Send(HttpMethod.Post, "/logout")).StatusCode);
        }
    }

    [Theory]
    [InlineData(null, "is required")]
    [InlineData("  ", "is required")]
    [InlineData("keys", "absolute path")]
    [InlineData("missing", "existing directory")]
    [InlineData("root", "outside the application folder")]
    [InlineData("inside", "outside the application folder")]
    public async Task Unsafe_key_storage_stops_the_start(string? kind, string problem)
    {
        var root = TestKeys.Create();
        var path = kind switch
        {
            "missing" => Path.Combine(TestKeys.Create(), "typo"),
            "root" => root + Path.DirectorySeparatorChar,
            "inside" => Directory.CreateDirectory(Path.Combine(root, "keys")).FullName,
            _ => kind
        };
        await using var factory = Release("", path, root);
        var message = Assert.Throws<InvalidOperationException>(() => factory.CreateClient()).Message;
        Assert.Contains("DataProtection:KeysPath", message);
        Assert.Contains(problem, message);
        if (kind is "missing" or "root" or "inside") Assert.DoesNotContain(path!, message);
    }

    [Fact]
    public async Task Keys_reached_through_a_release_link_stop_the_start()
    {
        var root = TestKeys.Create();
        var release = Directory.CreateDirectory(Path.Combine(root, "releases", "1")).FullName;
        Directory.CreateDirectory(Path.Combine(release, "keys"));
        var current = Path.Combine(root, "current");
        Link(current, release);
        // Either side may be the one that names the link.
        foreach (var (keys, folder) in new[] { (Path.Combine(current, "keys"), release), (Path.Combine(release, "keys"), current) })
        {
            await using var factory = Release("", keys, folder);
            Assert.Contains("outside the application folder", Assert.Throws<InvalidOperationException>(() => factory.CreateClient()).Message);
        }
    }

    [Fact]
    public async Task An_unreadable_key_file_stops_the_start_without_naming_the_path()
    {
        var path = TestKeys.Create();
        File.WriteAllText(Path.Combine(path, $"key-{Guid.NewGuid()}.xml"), "<key");
        await using var factory = Release("", path, TestKeys.Create());
        var message = Assert.Throws<InvalidOperationException>(() => factory.CreateClient()).Message;
        Assert.Equal("DataProtection:KeysPath holds a key file that cannot be read.", message);
    }

    [Fact]
    public async Task A_filesystem_root_as_working_directory_gets_its_own_error()
    {
        await using var factory = Release("", TestKeys.Create(), Path.GetPathRoot(Path.GetTempPath())!);
        Assert.Contains("working directory", Assert.Throws<InvalidOperationException>(() => factory.CreateClient()).Message);
    }

    // Windows has no mode bits, so this proves nothing there. CI runs it on Linux.
    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead, "0700")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherExecute, "0700")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserExecute, "writable")]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.SetGroup, null)]
    public async Task Linux_key_folder_must_be_private_and_writable(UnixFileMode mode, string? problem)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = TestKeys.Create();
        File.SetUnixFileMode(path, mode);
        await using var factory = Release("", path, TestKeys.Create());
        if (problem is null) using (factory.CreateClient()) return;
        Assert.Contains(problem, Assert.Throws<InvalidOperationException>(() => factory.CreateClient()).Message);
    }

    [SqlServerFact]
    public async Task Ready_needs_the_menu_database_and_live_does_not()
    {
        await using var fixture = await AuthFixture.Create(empty: true);
        await AssertHealth(fixture.Connection, HttpStatusCode.OK, "Healthy");
        // The server answers and the login works, but the menu tables are not there.
        await AssertHealth(new SqlConnectionStringBuilder(fixture.Connection) { InitialCatalog = "master", AttachDBFilename = "" }.ConnectionString,
            HttpStatusCode.ServiceUnavailable, "Unhealthy");
    }

    [Theory]
    [InlineData("")]
    [InlineData(Unreachable)]
    public Task Without_a_database_ready_fails_and_the_response_names_nothing(string connection) =>
        AssertHealth(connection, HttpStatusCode.ServiceUnavailable, "Unhealthy");

    [Fact]
    public async Task A_silent_database_fails_readiness_within_seconds()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0); // Accepts connections, never answers.
        silent.Start();
        var elapsed = await AssertHealth(Unreachable.Replace("127.0.0.1,1;", $"127.0.0.1,{((IPEndPoint)silent.LocalEndpoint).Port};"),
            HttpStatusCode.ServiceUnavailable, "Unhealthy");
        Assert.InRange(elapsed.TotalSeconds, 2, 10); // The check stops at 3; the connection string allows 30.
    }

    private const string Unreachable = "Server=127.0.0.1,1;Database=secret-name;User ID=secret-user;Password=not-a-real-password;Connect Timeout=30;Encrypt=false";

    private static async Task<TimeSpan> AssertHealth(string connection, HttpStatusCode ready, string text)
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseEnvironment("Development").UseSetting("ConnectionStrings:MenuDatabase", connection));
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health/live")).StatusCode);
        var clock = Stopwatch.StartNew();
        using var response = await client.GetAsync("/api/health/ready");
        clock.Stop();
        Assert.Equal(ready, response.StatusCode);
        Assert.Equal(text, await response.Content.ReadAsStringAsync());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString().Split(',')[0]);
        return clock.Elapsed;
    }

    private static WebApplicationFactory<Program> Release(string connection, string? keys, string folder) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Production").UseContentRoot(folder)
            .UseSetting("ConnectionStrings:MenuDatabase", connection).UseSetting("DataProtection:KeysPath", keys)
            .UseSetting("Listeners:ClientPort", "5080").UseSetting("Listeners:SsrPort", "5081"));

    // A junction on Windows: a symbolic link needs a privilege there.
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static Browser Resume(Browser before, WebApplicationFactory<Program> release)
    {
        var browser = new Browser(release) { Token = before.Token };
        foreach (var (name, value) in before.Cookies) browser.Cookies[name] = value;
        Assert.Contains(Session, browser.Cookies.Keys);
        return browser;
    }

    private static Task<bool> Valid(UserManager<ApplicationUser> users, ApplicationUser owner, string token) =>
        users.VerifyUserTokenAsync(owner, users.Options.Tokens.PasswordResetTokenProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token);

    private static async Task<T> WithOwner<T>(WebApplicationFactory<Program> release, Func<UserManager<ApplicationUser>, ApplicationUser, Task<T>> action)
    {
        using var scope = release.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await action(users, (await users.FindByEmailAsync("owner@example.test"))!);
    }
}
