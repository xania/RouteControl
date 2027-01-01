using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authorization;
using ServiceHub.Authentication;
using ServiceHub.Domain;
using ServiceHub.Storage;

namespace ServiceHub.Web;

public static class ServiceHubApplication
{
    internal static string DefaultStorageRoot(string contentRoot, Func<string, FileAttributes> getAttributes)
    {
        var root = contentRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFileName(root), "ServiceHub.Web", comparison))
            return contentRoot;

        // Git leaves ignored data in the previous project directory across the rename.
        var legacyRoot = Path.GetFullPath("../RouteControl.Web", contentRoot);
        return ExistingDirectory(legacyRoot, getAttributes)
            && ExistingDirectory(Path.Combine(legacyRoot, "data"), getAttributes)
            ? legacyRoot : contentRoot;
    }

    private static bool ExistingDirectory(string path, Func<string, FileAttributes> getAttributes)
    {
        FileAttributes attributes;
        try
        {
            attributes = getAttributes(path);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }

        // Unlike Directory.Exists, do not treat access or I/O failure as absence.
        // Do not create a new database when an existing legacy path is unusable.
        if ((attributes & FileAttributes.Directory) == 0 ||
            (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Legacy storage path must be an ordinary directory.");

        return true;
    }

    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var contentRoot = builder.Environment.ContentRootPath;
        var defaultStorageRoot = configuration["Storage:Path"] is null ||
            configuration["Marketplace:Directory"] is null || configuration["Storage:WorkspaceRoot"] is null
            ? DefaultStorageRoot(contentRoot, File.GetAttributes) : contentRoot;
        var path = Path.GetFullPath(configuration["Storage:Path"] ??
            Path.Combine(defaultStorageRoot, "data/routecontrol.db"), contentRoot);
        var marketplaceDirectory = Path.GetFullPath(configuration["Marketplace:Directory"] ??
            Path.Combine(defaultStorageRoot, "data/marketplace"), contentRoot);
        var workspaceRoot = Path.GetFullPath(configuration["Storage:WorkspaceRoot"] ??
            Path.Combine(defaultStorageRoot, "data/workspaces"), contentRoot);
        var webRoot = builder.Environment.WebRootPath ?? Path.Combine(contentRoot, "wwwroot");
        var marketplacePath = SqliteFreightOffers.DatabasePath(marketplaceDirectory);
        SqliteStoragePaths.RequireSeparate(path, marketplacePath);
        if (IsWithin(webRoot, workspaceRoot) || IsWithin(workspaceRoot, webRoot) ||
            IsWithin(workspaceRoot, marketplaceDirectory) || IsWithin(marketplaceDirectory, workspaceRoot) ||
            new[] { path, path + "-journal", path + "-wal", path + "-shm" }.Any(file => IsWithin(workspaceRoot, file)))
        {
            throw new InvalidOperationException("Workspace storage must be separate from public files, the central database and the marketplace.");
        }
        var users = new SqliteUsers(path);
        users.Initialize();
        builder.Services.AddSingleton<IUserProfiles>(users);
        builder.Services.AddSingleton<IExternalSignIns>(users);
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton<IWorkspaceStorage>(new SqliteWorkspaceStorage(workspaceRoot, path, marketplacePath));
        builder.Services.AddSingleton<WorkspaceAccess>();
        builder.Services.AddAntiforgery();
        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddTransient<IInvitationEmailTransport, PreviewInvitationEmailTransport>();
        }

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
        app.MapGet("/login/google", (HttpContext context, SqliteUsers signInUsers, IDataProtectionProvider protection) => googleEnabled
            ? Results.Challenge(new AuthenticationProperties { RedirectUri = InvitationEndpoints.SignInDestination(context, signInUsers, protection) },
                [GoogleDefaults.AuthenticationScheme])
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).AllowAnonymous();
        app.MapGet("/dashboard", Dashboard).RequireAuthorization();
        app.MapGet("/profile", Profile).RequireAuthorization();
        MarketplaceEndpoints.Map(app);
        WorkspaceEndpoints.Map(app);
        InvitationEndpoints.Map(app);
        return app;
    }

    private static IResult Dashboard(HttpContext context, SqliteUsers users, IAntiforgery antiforgery)
    {
        context.Response.Headers.CacheControl = "no-store";
        var profile = CurrentProfile(context.User, users);
        if (profile is null)
        {
            return Results.NotFound();
        }

        var name = HtmlEncoder.Default.Encode(profile.DisplayName ?? "");
        var email = HtmlEncoder.Default.Encode(profile.Email ?? "");
        var workspaces = WorkspaceEndpoints.Controls(users.ListWorkspaces(profile.Id),
            antiforgery.GetAndStoreTokens(context));
        return Page("ServiceHub dashboard", $"""
            <h2>Your profile</h2>
            <dl><dt>Name</dt><dd>{name}</dd><dt>Email</dt><dd>{email}</dd></dl>
            <p><a href="/marketplace">Freight marketplace</a></p>
            {workspaces}
            """);
    }

    private static IResult Profile(ClaimsPrincipal principal, IUserProfiles users, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        var profile = CurrentProfile(principal, users);
        return profile is null ? Results.NotFound() : Results.Ok(profile);
    }

    internal static UserId? CurrentUser(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? new UserId(id) : null;

    private static UserProfile? CurrentProfile(ClaimsPrincipal principal, IUserProfiles users) =>
        CurrentUser(principal) is { } id ? users.Find(id) : null;

    private static bool IsWithin(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static IResult Page(string heading, string body) =>
        Results.Content($"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{heading}</title></head>
            <body><main><h1>{heading}</h1>{body}</main></body>
            </html>
            """, "text/html; charset=utf-8");
}
