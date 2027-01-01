using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using ServiceHub.Domain;
using ServiceHub.Storage;

namespace ServiceHub.Web;

internal static class InvitationEndpoints
{
    // Retain the published cookie name and data protection purpose across the internal rename.
    private const string CookieName = "__Host-RouteControlInvitation";
    private const string AcceptPath = "/invitations/accept";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(2);

    public static void Map(WebApplication app)
    {
        var admin = app.MapGroup("/workspaces/{id}/invitations").RequireAuthorization();
        admin.MapGet("", List);
        admin.MapPost("", Create);
        admin.MapPost("/{invitation}/revoke", Revoke);

        app.MapGet("/invitations/open", Open).AllowAnonymous();
        app.MapPost("/invitations/open", Stage).AllowAnonymous();
        app.MapGet(AcceptPath, Confirm).AllowAnonymous();
        app.MapPost(AcceptPath, Accept).RequireAuthorization();
    }

    public static string SignInDestination(HttpContext context, SqliteUsers users,
        IDataProtectionProvider protection)
    {
        if (PendingHash(context, protection) is { } hash && users.FindInvitation(hash, Now()) is not null)
        {
            return AcceptPath;
        }

        ClearPendingCookie(context);
        return "/dashboard";
    }

    private static void ClearPendingCookie(HttpContext context)
    {
        if (context.Request.Cookies.ContainsKey(CookieName))
        {
            context.Response.Cookies.Delete(CookieName, PendingCookie());
        }
    }

    private static IResult List(string id, HttpContext context, SqliteUsers users, IAntiforgery antiforgery)
    {
        ProtectResponse(context);
        if (Administrator(context, users, id) is not { } admin)
        {
            return Results.NotFound();
        }

        var path = $"/workspaces/{admin.Workspace}/invitations";
        var csrf = FormToken(context, antiforgery);
        var rows = users.ListInvitations(admin.User, admin.Workspace, Now()).Select(invitation => $"""
            <li>{Encode(invitation.Email)} (expires {DateTimeOffset.FromUnixTimeSeconds(invitation.ExpiresAt):u})
            <form method="post" action="{path}/{invitation.Id}/revoke">
            {csrf}<button type="submit">Revoke</button></form></li>
            """);
        return ServiceHubApplication.Page("Workspace invitations", $"""
            <p>{Encode(admin.Name)}</p>
            <form method="post" action="{path}">
            {csrf}<label>Delivery email <input type="email" name="email" required maxlength="254"></label>
            <button type="submit">Send invitation</button></form>
            <ul>{string.Concat(rows)}</ul>
            <a href="/dashboard">Dashboard</a>
            """);
    }

    private static async Task<IResult> Create(string id, HttpContext context, SqliteUsers users,
        IAntiforgery antiforgery, IConfiguration configuration)
    {
        ProtectResponse(context);
        if (Administrator(context, users, id) is not { } admin)
        {
            return Results.NotFound();
        }
        if (!await ValidForm(context, antiforgery))
        {
            return Results.BadRequest();
        }

        var addresses = (await context.Request.ReadFormAsync(context.RequestAborted))["email"];
        var email = addresses.ToString().Trim();
        if (addresses.Count != 1 || email.Length > 254 ||
            !MailAddress.TryCreate(email, out var address) || address.Address != email)
        {
            return Results.BadRequest("Enter one delivery email address.");
        }
        var transport = context.RequestServices.GetService<IInvitationEmailTransport>();
        if (transport is null || !Uri.TryCreate(configuration["Invitations:Origin"], UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" ||
            origin.Query.Length != 0 || origin.Fragment.Length != 0)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var invitation = new PendingInvitation(Guid.NewGuid().ToString("N"), email,
            DateTimeOffset.UtcNow.Add(Lifetime).ToUnixTimeSeconds());
        if (!users.CreateInvitation(admin.User, admin.Workspace, invitation, Hash(token)))
        {
            return Results.NotFound();
        }

        var link = new Uri(origin, "/invitations/open#" + token);
        var preview = await transport.SendAsync(new(email, link), context.RequestAborted);
        var path = $"/workspaces/{admin.Workspace}/invitations";
        return preview is null
            ? Results.Redirect(path)
            : ServiceHubApplication.Page("Invitation delivery preview", $"""
                <p>{Encode(email)}</p>
                <p><a href="{Encode(preview.AbsoluteUri)}">Invitation link</a></p>
                <a href="{path}">Manage invitations</a>
                """);
    }

    private static async Task<IResult> Revoke(string id, string invitation, HttpContext context, SqliteUsers users,
        IAntiforgery antiforgery)
    {
        ProtectResponse(context);
        if (Administrator(context, users, id) is not { } admin)
        {
            return Results.NotFound();
        }
        if (!await ValidForm(context, antiforgery))
        {
            return Results.BadRequest();
        }
        return users.RevokeInvitation(admin.User, admin.Workspace, invitation, Now())
            ? Results.Redirect($"/workspaces/{admin.Workspace}/invitations")
            : Results.NotFound();
    }

    private static IResult Open(HttpContext context, IAntiforgery antiforgery)
    {
        ProtectResponse(context);
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
        context.Response.Headers.ContentSecurityPolicy =
            $"default-src 'none'; script-src 'nonce-{nonce}'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        // The fragment stays out of the HTTP URL. Strip it before posting the token in the form body.
        return ServiceHubApplication.Page("Workspace invitation", $$"""
            <form id="invitation" method="post" action="/invitations/open" hidden>
            {{FormToken(context, antiforgery)}}<input type="hidden" name="token">
            </form>
            <p id="message">This invitation link requires JavaScript.</p>
            <script nonce="{{nonce}}">
            const token = location.hash.slice(1);
            history.replaceState(null, "", "/invitations/open");
            if (/^[0-9A-F]{64}$/.test(token)) {
                const form = document.getElementById("invitation");
                form.elements.namedItem("token").value = token;
                form.submit();
            } else {
                document.getElementById("message").textContent = "Invitation unavailable.";
            }
            </script>
            """);
    }

    private static async Task<IResult> Stage(HttpContext context, SqliteUsers users, IAntiforgery antiforgery,
        IDataProtectionProvider protection)
    {
        ProtectResponse(context);
        if (!await ValidForm(context, antiforgery))
        {
            return Results.BadRequest();
        }
        var values = (await context.Request.ReadFormAsync(context.RequestAborted))["token"];
        var token = values.ToString();
        if (values.Count != 1 || token.Length != 64 || !token.All(char.IsAsciiHexDigitUpper))
        {
            return Results.NotFound();
        }

        var hash = Hash(token);
        if (users.FindInvitation(hash, Now()) is null)
        {
            return Results.NotFound();
        }

        var options = PendingCookie();
        options.MaxAge = Lifetime;
        context.Response.Cookies.Append(CookieName, protection.CreateProtector(CookieName).Protect(hash), options);
        return Results.Redirect(AcceptPath);
    }

    private static IResult Confirm(HttpContext context, SqliteUsers users, IAntiforgery antiforgery,
        IDataProtectionProvider protection)
    {
        ProtectResponse(context);
        if (PendingHash(context, protection) is not { } hash || users.FindInvitation(hash, Now()) is not { } target)
        {
            var hadPendingCookie = context.Request.Cookies.ContainsKey(CookieName);
            ClearPendingCookie(context);
            return hadPendingCookie && ServiceHubApplication.CurrentUser(context.User) is not null
                ? Results.Redirect("/dashboard")
                : Results.NotFound();
        }

        if (ServiceHubApplication.CurrentUser(context.User) is not { } user)
        {
            return Results.Redirect("/login");
        }
        if (users.Find(user) is not { } profile)
        {
            return Results.NotFound();
        }
        var account = profile.Email ?? profile.DisplayName ?? "this account";
        return ServiceHubApplication.Page("Accept workspace invitation", $"""
            <p>Join {Encode(target.Name)} as {Encode(account)} (account ID {user.Value:D}).</p>
            <form method="post" action="{AcceptPath}">
            {FormToken(context, antiforgery)}
            <input type="hidden" name="invitation" value="{target.Id}">
            <button type="submit">Accept invitation</button></form>
            """);
    }

    private static async Task<IResult> Accept(HttpContext context, SqliteUsers users, IAntiforgery antiforgery,
        IDataProtectionProvider protection)
    {
        ProtectResponse(context);
        if (!await ValidForm(context, antiforgery))
        {
            return Results.BadRequest();
        }

        var id = (await context.Request.ReadFormAsync(context.RequestAborted))["invitation"].ToString();
        if (ServiceHubApplication.CurrentUser(context.User) is not { } user ||
            PendingHash(context, protection) is not { } hash ||
            users.RedeemInvitation(user, id, hash) is null)
        {
            return Results.NotFound();
        }
        context.Response.Cookies.Delete(CookieName, PendingCookie());
        return Results.Redirect("/dashboard");
    }

    private static string? PendingHash(HttpContext context, IDataProtectionProvider protection)
    {
        if (!context.Request.Cookies.TryGetValue(CookieName, out var value))
        {
            return null;
        }
        try
        {
            return protection.CreateProtector(CookieName).Unprotect(value);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static CookieOptions PendingCookie() => new()
    {
        Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/"
    };

    private static (UserId User, WorkspaceId Workspace, string Name)? Administrator(
        HttpContext context, SqliteUsers users, string id) =>
        WorkspaceId.TryParse(id, out var workspace) &&
        ServiceHubApplication.CurrentUser(context.User) is { } user &&
        users.FindMembership(user, workspace) is { Role: "administrator" } membership
            ? (user, workspace, membership.Name)
            : null;

    private static async Task<bool> ValidForm(HttpContext context, IAntiforgery antiforgery) =>
        context.Request.HasFormContentType && await antiforgery.IsRequestValidAsync(context);

    private static string FormToken(HttpContext context, IAntiforgery antiforgery)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        return $"""<input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(tokens.RequestToken!)}">""";
    }

    private static void ProtectResponse(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Frame-Options"] = "DENY";
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
    private static string Encode(string value) => HtmlEncoder.Default.Encode(value);
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}
