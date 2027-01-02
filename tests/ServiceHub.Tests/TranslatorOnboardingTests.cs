using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ServiceHub.Authentication;
using ServiceHub.Domain;
using ServiceHub.Storage;
using ServiceHub.TranslatorOnboarding;
using ServiceHub.Web;
using Xunit;

namespace ServiceHub.Tests;

public sealed class TranslatorOnboardingTests : IDisposable
{
    private const string Evidence = "<script>private qualification evidence</script>";
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("servicehub-translators-");

    [Fact]
    public async Task MainHostProjectsOnlyTheTranslatorGrantAndRevokesItForExistingSessions()
    {
        var builder = Builder();
        var path = Path.Combine(directory.FullName, "profiles.db");
        builder.Configuration["Storage:Path"] = path;
        var users = new SqliteUsers(path);
        users.Initialize();
        var applicant = CreateUser(users, "applicant");
        var reviewer = CreateUser(users, "reviewer");
        var workspace = new WorkspaceId(Guid.NewGuid());
        users.RegisterWorkspace(new UserId(applicant), workspace, "Applicant workspace");
        builder.Configuration["TranslatorOnboarding:ReviewerIds"] = reviewer.ToString("D");

        await using var app = ServiceHubApplication.Build(builder);
        AddTestSignIn(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var applicantCookie = await Login(client, applicant);
        var reviewerCookie = await Login(client, reviewer);
        var eligibility = app.Services.GetRequiredService<ITranslatorEligibility>();

        Assert.False(await ProfileHasRole(client, applicantCookie));
        Assert.False(eligibility.IsEligible(applicant, "en", "nl"));
        await Apply(client, applicantCookie);
        Assert.False(await ProfileHasRole(client, applicantCookie));

        var reviewPath = $"/translator/review/{applicant:D}";
        using var approved = await Decide(client, reviewerCookie, reviewPath, "approve", json: true);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var decision = await approved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new TranslatorRoleChanged(applicant, true),
            decision.GetProperty("roleChange").Deserialize<TranslatorRoleChanged>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.True(await ProfileHasRole(client, applicantCookie));
        Assert.False(await ProfileHasRole(client, reviewerCookie));
        Assert.True(eligibility.IsEligible(applicant, " EN ", "Nl"));
        Assert.False(eligibility.IsEligible(applicant, "nl", "en"));
        Assert.Equal("administrator", users.FindMembership(new UserId(applicant), workspace)?.Role);

        using var revoked = await Decide(client, reviewerCookie, reviewPath, "revoke", json: true);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.False(await ProfileHasRole(client, applicantCookie));
        Assert.False(eligibility.IsEligible(applicant, "en", "nl"));
        Assert.Equal("administrator", users.FindMembership(new UserId(applicant), workspace)?.Role);

        using var staleApproval = await PostForm(client, reviewerCookie, "/translator", reviewPath,
            new() { ["decision"] = "approve" });
        Assert.Equal(HttpStatusCode.Conflict, staleApproval.StatusCode);
    }

    [Fact]
    public async Task MinimalHostPersistsApplicationsAndGrantsAndProtectsEvidence()
    {
        var approvedApplicant = Guid.NewGuid();
        var rejectedApplicant = Guid.NewGuid();
        var reviewer = Guid.NewGuid();
        await using (var first = await StartMinimal(reviewer))
        {
            using var client = first.GetTestClient();
            var approvedCookie = await Login(client, approvedApplicant);
            var rejectedCookie = await Login(client, rejectedApplicant);
            var reviewerCookie = await Login(client, reviewer);
            using var anonymous = await Send(client, "/translator/application");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using var forged = await Send(client, "/translator/application", approvedCookie, new()
            {
                ["pairs"] = "en>nl", ["qualifications"] = "Translator", ["evidence"] = Evidence
            });
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

            await Apply(client, approvedCookie);
            await Apply(client, rejectedCookie);
            var reviewPath = $"/translator/review/{approvedApplicant:D}";
            using var forbidden = await Send(client, reviewPath + "/application", rejectedCookie);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var forbiddenDecision = await Send(client, reviewPath, rejectedCookie, new() { ["decision"] = "approve" });
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenDecision.StatusCode);
            using var queue = await Send(client, "/translator/review", reviewerCookie);
            Assert.Contains(approvedApplicant.ToString("D"), await queue.Content.ReadAsStringAsync());
            Assert.DoesNotContain("private qualification", await queue.Content.ReadAsStringAsync());
            using var review = await Send(client, reviewPath, reviewerCookie);
            var reviewHtml = await review.Content.ReadAsStringAsync();
            Assert.DoesNotContain(Evidence, reviewHtml);
            Assert.Contains("&lt;script&gt;", reviewHtml);
            Assert.True(review.Headers.CacheControl!.NoStore);

            using var approved = await Decide(client, reviewerCookie, reviewPath, "approve");
            Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
            using var rejected = await Decide(client, reviewerCookie,
                $"/translator/review/{rejectedApplicant:D}", "reject");
            Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
        }

        await using var second = await StartMinimal(reviewer);
        using var restarted = second.GetTestClient();
        var eligibility = second.Services.GetRequiredService<ITranslatorEligibility>();
        Assert.True(eligibility.IsEligible(approvedApplicant, "en", "nl"));
        Assert.False(eligibility.HasActiveRole(rejectedApplicant));

        var cookie = await Login(restarted, rejectedApplicant);
        using var details = await Send(restarted, "/translator/application", cookie);
        Assert.True(details.Headers.CacheControl!.NoStore);
        var application = await details.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Rejected", application.GetProperty("status").GetString());
        Assert.Equal(Evidence, application.GetProperty("evidence").GetString());
    }

    private WebApplicationBuilder Builder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = directory.FullName,
            EnvironmentName = "Test"
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        return builder;
    }

    private async Task<WebApplication> StartMinimal(Guid reviewer)
    {
        var builder = Builder();
        builder.Services.AddAuthentication("test").AddCookie("test", options =>
        {
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ITranslatorIdentity>(new TestIdentity(reviewer));
        builder.Services.AddTranslatorOnboarding(Path.Combine(directory.FullName, "translator.db"));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapTranslatorOnboarding();
        AddTestSignIn(app);
        await app.StartAsync();
        return app;
    }

    private static Guid CreateUser(SqliteUsers users, string subject) =>
        users.GetOrCreate(new ExternalIdentity("https://test.example", subject), new ExternalProfile(subject, null)).Value;

    private static void AddTestSignIn(WebApplication app) =>
        app.MapPost("/test/sign-in/{id:guid}", async (Guid id, HttpContext context) =>
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString("D"))], "test");
            await context.SignInAsync(new ClaimsPrincipal(identity));
            return Results.NoContent();
        }).AllowAnonymous();

    private static async Task<string> Login(HttpClient client, Guid id)
    {
        using var response = await client.PostAsync($"https://localhost/test/sign-in/{id:D}", null);
        response.EnsureSuccessStatusCode();
        return SetCookie(response);
    }

    private static async Task<bool> ProfileHasRole(HttpClient client, string cookie)
    {
        using var response = await Send(client, "/profile", cookie);
        response.EnsureSuccessStatusCode();
        var profile = await response.Content.ReadFromJsonAsync<JsonElement>();
        return profile.GetProperty("isTranslator").GetBoolean();
    }

    private static async Task Apply(HttpClient client, string cookie)
    {
        using var response = await PostForm(client, cookie, "/translator", "/translator/application", new()
        {
            ["pairs"] = "en>nl", ["qualifications"] = "Professional translation experience", ["evidence"] = Evidence
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    private static Task<HttpResponseMessage> Decide(HttpClient client, string cookie, string path, string decision,
        bool json = false) => PostForm(client, cookie, path, path, new() { ["decision"] = decision }, json);

    private static async Task<HttpResponseMessage> PostForm(HttpClient client, string cookie, string page,
        string path, Dictionary<string, string> form, bool json = false)
    {
        using var response = await Send(client, page, cookie);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
        Assert.True(token.Success);
        form["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
        return await Send(client, path, cookie + "; " + SetCookie(response), form, json);
    }

    private static string SetCookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

    private static async Task<HttpResponseMessage> Send(HttpClient client, string path, string? cookie = null,
        Dictionary<string, string>? form = null, bool json = false)
    {
        using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post,
            "https://localhost" + path);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        if (form is not null)
            request.Content = new FormUrlEncodedContent(form);
        if (json)
            request.Headers.Add("Accept", "application/json");
        return await client.SendAsync(request);
    }

    public void Dispose() => directory.Delete(recursive: true);

    private sealed class TestIdentity(Guid reviewer) : ITranslatorIdentity
    {
        public TranslatorActor? Resolve(HttpContext context) =>
            Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
                ? new(id, id == reviewer)
                : null;
    }
}
