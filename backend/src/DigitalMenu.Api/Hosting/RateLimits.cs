using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using DigitalMenu.Api.Media;

namespace DigitalMenu.Api.Hosting;

/// <summary>Every request limit in one place. Values: "Request limits" in docs/04.</summary>
public static class RateLimits
{
    /// <summary>Calls that can test a password or a setup link. They share one allowance.</summary>
    public const string SignIn = "sign-in";
    /// <summary>Session calls that cannot test a password.</summary>
    public const string Session = "session";
    public const string PublicMenu = "public-menu";
    public const string MediaUpload = "media-upload";

    public const int SignInPerMinute = 10;
    public const int SessionPerMinute = 60;
    public const int PublicMenuPerMinute = 120;
    public const int SsrConcurrent = 32;
    public const int SsrQueue = 100;
    public const int SsrPerSecond = 50;
    public const int SsrBurst = 200;

    public static IServiceCollection AddMenuRateLimits(this IServiceCollection services) => services.AddRateLimiter(options =>
    {
        options.OnRejected = async (context, _) =>
        {
            var wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? Math.Max(1, (int)Math.Ceiling(after.TotalSeconds)) : 1;
            context.HttpContext.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
            await Results.Problem(statusCode: 429, title: "Too many requests.").ExecuteAsync(context.HttpContext);
        };
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            context.IsSsrListener() ? RateLimitPartition.GetConcurrencyLimiter("ssr", _ => new ConcurrencyLimiterOptions
            { PermitLimit = SsrConcurrent, QueueLimit = SsrQueue, QueueProcessingOrder = QueueProcessingOrder.OldestFirst })
            : context.GetEndpoint()?.Metadata.GetMetadata<MediaUploadMetadata>() is not null
                ? RateLimitPartition.GetConcurrencyLimiter("media", _ => new ConcurrencyLimiterOptions { PermitLimit = 2, QueueLimit = 0 })
                : RateLimitPartition.GetNoLimiter("other"));
        options.AddPolicy(SignIn, context => PerMinute(ClientKey(context), SignInPerMinute));
        options.AddPolicy(Session, context => PerMinute(ClientKey(context), SessionPerMinute));
        options.AddPolicy(PublicMenu, context => context.IsSsrListener()
            // Only holders of a concurrency permit get here, so this queue never refuses: it paces.
            ? RateLimitPartition.GetTokenBucketLimiter("ssr", _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = SsrBurst,
                TokensPerPeriod = SsrPerSecond / 10,
                ReplenishmentPeriod = TimeSpan.FromMilliseconds(100),
                QueueLimit = SsrConcurrent,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            })
            : PerMinute(ClientKey(context), PublicMenuPerMinute));
        options.AddPolicy(MediaUpload, context => PerMinute(
            context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous", 10));
    });

    private static RateLimitPartition<string> PerMinute(string key, int permits) => RateLimitPartition.GetFixedWindowLimiter(key,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });

    private static string ClientKey(HttpContext context) => ClientKey(context.Connection.RemoteIpAddress);

    /// <summary>One subscriber usually controls a whole IPv6 /64, so it counts as one client.</summary>
    public static string ClientKey(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}
