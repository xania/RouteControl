using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using ServiceHub.Authentication;
using ServiceHub.Domain;
using ServiceHub.Storage;

namespace ServiceHub.Web;

public static class ServiceHubApplication
{
    private static string DefaultStorageRoot(string contentRoot)
    {
        var root = contentRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetFileName(root) != "ServiceHub.Web")
            return contentRoot;

        // Git leaves ignored data in the previous project directory across the rename.
        var legacyRoot = Path.GetFullPath("../RouteControl.Web", contentRoot);
        return Directory.Exists(Path.Combine(legacyRoot, "data")) ? legacyRoot : contentRoot;
    }

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var contentRoot = builder.Environment.ContentRootPath;
        var defaultStorageRoot = DefaultStorageRoot(contentRoot);
        var path = Path.GetFullPath(configuration["Storage:Path"] ??
            Path.Combine(defaultStorageRoot, "data/routecontrol.db"), contentRoot);
        var marketplaceDirectory = Path.GetFullPath(configuration["Marketplace:Directory"] ??
            Path.Combine(defaultStorageRoot, "data/marketplace"), contentRoot);
        var marketplacePath = SqliteFreightOffers.DatabasePath(marketplaceDirectory);
        SqliteStoragePaths.RequireSeparate(path, marketplacePath);

        var users = new SqliteUsers(path);
        users.Initialize();
        builder.Services.AddSingleton<IUserProfiles>(users);
        builder.Services.AddSingleton<IExternalSignIns>(users);

        builder.Services.AddSingleton<IFreightOfferRepository>(_ => new SqliteFreightOffers(marketplaceDirectory));
        builder.Services.AddSingleton<FreightMarketplace>();

        var authentication = builder.Services.AddAuthentication(ExternalAuthentication.SessionScheme);
        ExternalAuthentication.AddSession(authentication);
        var clientId = configuration["Authentication:Google:ClientId"];
        var secret = configuration["Authentication:Google:ClientSecret"];
        var googleEnabled = !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(secret);
        if (googleEnabled)
        {
            ExternalAuthentication.AddGoogle(authentication, clientId!, secret!);
        }

        builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(
            new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
        app.MapGet("/", () => Page("ServiceHub", """<a href="/dashboard">Dashboard</a>"""))
            .AllowAnonymous();
        app.MapGet("/login", () => googleEnabled
            ? Page("Sign in", """<a href="/login/google">Sign in with Google</a>""")
            : Page("Sign in", "<p>Google sign-in is not configured.</p>")).AllowAnonymous();
        app.MapGet("/login/google", () => googleEnabled
            ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/dashboard" },
                [GoogleDefaults.AuthenticationScheme])
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).AllowAnonymous();
        app.MapGet("/dashboard", Dashboard).RequireAuthorization();
        app.MapGet("/profile", Profile).RequireAuthorization();
        return app;
    }

    private static IResult Dashboard(ClaimsPrincipal principal, IUserProfiles users, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        var profile = CurrentProfile(principal, users);
        if (profile is null)
        {
            return Results.NotFound();
        }

        var name = HtmlEncoder.Default.Encode(profile.DisplayName ?? "");
        var email = HtmlEncoder.Default.Encode(profile.Email ?? "");
        return Page("ServiceHub dashboard", $"""
            <h2>Your profile</h2>
            <dl><dt>Name</dt><dd>{name}</dd><dt>Email</dt><dd>{email}</dd></dl>
            """);
    }

    private static IResult Profile(ClaimsPrincipal principal, IUserProfiles users, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        var profile = CurrentProfile(principal, users);
        return profile is null ? Results.NotFound() : Results.Ok(profile);
    }

    private static UserProfile? CurrentProfile(ClaimsPrincipal principal, IUserProfiles users) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? users.Find(new UserId(id))
            : null;

    private static IResult Page(string heading, string body) =>
        Results.Content($"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{heading}</title></head>
            <body><main><h1>{heading}</h1>{body}</main></body>
            </html>
            """, "text/html; charset=utf-8");
}
