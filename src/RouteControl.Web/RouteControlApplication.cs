using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using RouteControl.Authentication;
using RouteControl.Domain;
using RouteControl.Storage;

namespace RouteControl.Web;

public static class RouteControlApplication
{
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var path = Path.GetFullPath(configuration["Storage:Path"] ?? "data/routecontrol.db",
            builder.Environment.ContentRootPath);
        var marketplaceDirectory = Path.GetFullPath(configuration["Marketplace:Directory"] ?? "data/marketplace",
            builder.Environment.ContentRootPath);
        var marketplacePath = SqliteFreightOffers.DatabasePath(marketplaceDirectory);
        SqliteStoragePaths.RequireSeparate(path, marketplacePath);
        SqliteStoragePaths.RejectLinks(path);
        SqliteStoragePaths.RejectLinks(marketplacePath);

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
        app.MapGet("/", () => Page("RouteControl", """<a href="/dashboard">Dashboard</a>"""))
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
        return Page("RouteControl dashboard", $"""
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
