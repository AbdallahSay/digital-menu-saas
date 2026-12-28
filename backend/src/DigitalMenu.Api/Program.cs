using DigitalMenu.Api.Auth;
using DigitalMenu.Api.Catalog;
using DigitalMenu.Api.Hosting;
using DigitalMenu.Api.Media;
using DigitalMenu.Api.Platform;
using DigitalMenu.Api.Public;
using DigitalMenu.Application;
using DigitalMenu.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;

var builder = WebApplication.CreateBuilder(args);
var listeners = builder.AddListeners();
builder.AddMenuKeyStorage();
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<TenantProblemHandler>();
builder.Services.AddExceptionHandler<MediaProblemHandler>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IAuthenticatedActor, CookieAuthenticatedActor>();
builder.Services.AddScoped<TenantContext>();
builder.Services.AddScoped<ITenantContext>(s => s.GetRequiredService<TenantContext>());
builder.Services.AddScoped<ITenantDataSession, TenantDataSession>();
builder.Services.AddScoped<IAuthorizationHandler, TenantOwnerHandler>();
builder.Services.AddScoped<IAuthorizationHandler, TenantRestaurantHandler>();
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
builder.Services.AddMenuHealth();
builder.Services.AddMenuIdentity(builder.Configuration);
builder.Services.AddMenuMedia(builder.Environment, builder.Configuration);
builder.Services.AddPublicMenus();
builder.Services.AddMenuRateLimits();
builder.Services.AddDevelopmentOnboarding(builder.Environment, builder.Configuration);
builder.Services.AddSingleton<IRestaurantPublicCodeGenerator, CryptographicPublicCodeGenerator>();
builder.Services.Configure<Microsoft.AspNetCore.Identity.DataProtectionTokenProviderOptions>(options =>
    options.TokenLifespan = TimeSpan.FromHours(1));
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    options.AddPolicy("PlatformAdmin", policy => policy.RequireAuthenticatedUser().RequireRole("PlatformAdmin"));
    options.AddPolicy("Owner", policy => policy.RequireAuthenticatedUser().RequireRole("Owner"));
    options.AddPolicy("TenantOwner", policy => policy.RequireAuthenticatedUser().AddRequirements(new TenantOwnerRequirement()));
});

var app = builder.Build();
if (args.Contains("--bootstrap-admin=true", StringComparer.Ordinal))
{
    await DevelopmentBootstrap.RunAsync(app.Services, app.Environment, app.Configuration);
    return;
}
app.VerifyKeyStorage();
app.UseProxyClientAddress(listeners);
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    await next(context);
});
app.UseSsrListenerBoundary(listeners);
app.UseLocalOnlyEndpoints(listeners);
// Limits run before authentication, whose session check costs database queries. Photo upload is the
// exception: its allowance belongs to the signed-in owner, so it is limited after authorization.
app.UseWhen(context => !IsUpload(context), branch => branch.UseRateLimiter());
// Without this mark, WebApplication does not see the conditional call below and adds its own authentication
// before everything above, limits included. A test fails if a framework update renames the key.
((IApplicationBuilder)app).Properties["__AuthenticationMiddlewareSet"] = true;
// Public projections never authenticate cookies or produce identity-specific SQL/Set-Cookie.
app.UseWhen(context => context.GetEndpoint()?.Metadata.GetMetadata<PublicMenuMetadata>() is null && !context.IsHealthCheck(),
    branch => branch.UseAuthentication());
app.UseAuthorization();
app.UseWhen(IsUpload, branch => branch.UseRateLimiter());
app.Use(async (context, next) =>
{
    if ((context.Request.Path.StartsWithSegments("/api/v1/auth") || context.Request.Path.StartsWithSegments("/api/v1/platform") || context.Request.Path.StartsWithSegments("/api/v1/admin")) && !context.Request.IsHttps)
    {
        await Results.Problem(statusCode: 400, title: "HTTPS is required.").ExecuteAsync(context);
        return;
    }
    if ((context.Request.Path.StartsWithSegments("/api/v1/auth") || context.Request.Path.StartsWithSegments("/api/v1/platform") || context.Request.Path.StartsWithSegments("/api/v1/admin")) &&
        context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        bodySize.MaxRequestBodySize = context.GetEndpoint()?.Metadata.GetMetadata<MediaUploadMetadata>() is not null
            ? MediaEndpoints.BodyLimit : context.Request.Path.StartsWithSegments("/api/v1/admin/items") ? 32768 : 8192;
    if (context.Request.Path.StartsWithSegments("/api") &&
        !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) && !HttpMethods.IsOptions(context.Request.Method))
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<MediaUploadMetadata>() is not null &&
            string.IsNullOrEmpty(context.Request.Headers["X-XSRF-TOKEN"]))
        {
            await Results.Problem(statusCode: 400, title: "Invalid CSRF token.").ExecuteAsync(context);
            return;
        }
        if (!context.Request.IsHttps)
        {
            await Results.Problem(statusCode: 400, title: "HTTPS is required.").ExecuteAsync(context);
            return;
        }
        try { await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context); }
        catch (AntiforgeryValidationException)
        {
            await Results.Problem(statusCode: 400, title: "Invalid CSRF token.").ExecuteAsync(context);
            return;
        }
    }
    await next(context);
});
app.MapMenuAuthentication();
app.MapPlatformProvisioning();
app.MapCategories();
app.MapItems();
app.MapMenuMedia();
app.MapPublicMenus();
app.MapMenuHealth();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi("/api/openapi/{documentName}.json").AllowAnonymous();
}
app.Run();

static bool IsUpload(HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<MediaUploadMetadata>() is not null;

public partial class Program;
