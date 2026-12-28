using System.Net;
using DigitalMenu.Api.Public;
using Microsoft.AspNetCore.HttpOverrides;

namespace DigitalMenu.Api.Hosting;

/// <summary>
/// Two loopback listeners. The reverse proxy connects to the client listener and is the only
/// sender whose forwarded headers are read. Server rendering connects to the SSR listener, which serves
/// public menu reads only. The local port decides which is which, never Host or a header.
/// </summary>
public sealed record Listeners(int ClientPort, int SsrPort)
{
    // Both, or neither in Development only: elsewhere, missing settings would silently put every visitor
    // in one allowance. With neither, the app listens as usual and trusts no forwarded header.
    public static Listeners? Read(IConfiguration config, IHostEnvironment environment)
    {
        var client = config.GetValue<int?>("Listeners:ClientPort");
        var ssr = config.GetValue<int?>("Listeners:SsrPort");
        if (client is null && ssr is null && environment.IsDevelopment()) return null;
        if (client is not (>= 1024 and <= 65535) || ssr is not (>= 1024 and <= 65535) || client == ssr)
            throw new InvalidOperationException("Listeners:ClientPort and Listeners:SsrPort must be two different ports from 1024 to 65535.");
        return new(client.Value, ssr.Value);
    }
}

public static class ListenerExtensions
{
    public static Listeners? AddListeners(this WebApplicationBuilder builder)
    {
        if (Listeners.Read(builder.Configuration, builder.Environment) is not { } listeners) return null;
        builder.Services.AddSingleton(listeners);
        // Bound here, not in ASPNETCORE_URLS, so that no setting can expose them beyond this machine.
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, listeners.ClientPort);
            kestrel.Listen(IPAddress.Loopback, listeners.SsrPort);
        });
        return listeners;
    }

    /// <summary>Must run before every other middleware: HTTPS checks and limits depend on it.</summary>
    public static void UseProxyClientAddress(this WebApplication app, Listeners? listeners)
    {
        if (listeners is null) return;
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1,
            // The proxy overwrites both headers. Uneven counts mean it appended a visitor's own value:
            // ignore them all, so sign-in fails with 400 instead of trusting a forged address.
            RequireHeaderSymmetry = true
        };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        options.KnownProxies.Add(IPAddress.Loopback);
        app.UseWhen(context => context.Connection.LocalPort == listeners.ClientPort, branch => branch.UseForwardedHeaders(options));
    }

    public static void UseSsrListenerBoundary(this WebApplication app, Listeners? listeners)
    {
        if (listeners is null) return;
        app.Use((context, next) => !context.IsSsrListener() || (HttpMethods.IsGet(context.Request.Method) &&
            context.GetEndpoint()?.Metadata.GetMetadata<PublicMenuMetadata>() is not null)
                ? next(context)
                : Results.Problem(statusCode: 404, title: "Not found.").ExecuteAsync(context));
    }

    public static bool IsSsrListener(this HttpContext context) =>
        context.RequestServices.GetService<Listeners>() is { } listeners && context.Connection.LocalPort == listeners.SsrPort;
}
