using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using RouteControl.Domain;

namespace RouteControl.Authentication;

internal static class ExternalAuthentication
{
    public const string SessionScheme = CookieAuthenticationDefaults.AuthenticationScheme;

    public static void AddSession(AuthenticationBuilder authentication)
    {
        authentication.AddCookie(options =>
        {
            options.LoginPath = "/login";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
    }

    public static void AddGoogle(AuthenticationBuilder authentication, string clientId, string secret)
    {
        authentication.AddGoogle(options =>
        {
            options.ClientId = clientId;
            options.ClientSecret = secret;
            options.UsePkce = true;
            options.SaveTokens = false;
            options.Events.OnCreatingTicket = CreateGoogleSession;
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return context.Response.WriteAsync("Google sign-in failed.");
            };
        });
    }

    private static Task CreateGoogleSession(OAuthCreatingTicketContext context)
    {
        // GoogleHandler retrieves these claims from Google's authenticated user-info endpoint.
        var subject = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new InvalidOperationException("Google did not supply a stable subject.");
        }

        var identity = new ExternalIdentity("https://accounts.google.com", subject);
        var profile = new ExternalProfile(context.Principal?.FindFirstValue(ClaimTypes.Name),
            context.Principal?.FindFirstValue(ClaimTypes.Email));
        var users = context.HttpContext.RequestServices.GetRequiredService<IExternalSignIns>();
        context.Principal = CreateSession(users.GetOrCreate(identity, profile));
        return Task.CompletedTask;
    }

    private static ClaimsPrincipal CreateSession(UserId id) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.Value.ToString("D"))],
            SessionScheme));
}
