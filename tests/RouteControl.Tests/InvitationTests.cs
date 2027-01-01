using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace RouteControl.Tests;

public sealed partial class SignInTests
{
    [Fact]
    public async Task GuestExplicitlyAcceptsOnlyTheInvitedWorkspaceWithTheirOwnAccount()
    {
        await using var app = await Start(invitations: true);
        using var client = app.GetTestClient();
        var alice = await SignIn(client, "alice");
        var adminForm = await FormCredentials(client, alice);
        await Expect(Post(client, "/workspaces", alice, adminForm, "A1"), HttpStatusCode.Redirect);
        await Expect(Post(client, "/workspaces", alice, adminForm, "A2"), HttpStatusCode.Redirect);
        var workspaces = await Workspaces(client, alice);
        var first = workspaces[0].Id;
        var second = workspaces[1].Id;
        var path = $"/workspaces/{first}/invitations";
        var token = await Issue(client, path, alice, adminForm);
        using var staged = await StageInvitation(client, token);
        Assert.Equal(HttpStatusCode.Redirect, staged.StatusCode);
        Assert.Equal("/invitations/accept", staged.Headers.Location!.OriginalString);
        var pending = Cookie(staged);
        Assert.Contains("httponly", staged.Headers.GetValues("Set-Cookie").Single(), StringComparison.OrdinalIgnoreCase);
        Assert.False(pending.Contains(token, StringComparison.Ordinal));
        using var guest = await Get(client, "/invitations/accept", pending);
        Assert.Equal("/login", guest.Headers.Location!.OriginalString);

        var bob = await SignIn(client, "bob", pending);
        Assert.Empty(await Workspaces(client, bob));
        var bobForm = await FormCredentials(client, bob);
        await Expect(Get(client, path, bob), HttpStatusCode.NotFound);
        await Expect(InvitationPost(client, path, bob, bobForm, "email", "outside@example.test"),
            HttpStatusCode.NotFound);
        using var confirm = await Get(client, "/invitations/accept", bob + "; " + pending);
        confirm.EnsureSuccessStatusCode();
        var html = await confirm.Content.ReadAsStringAsync();
        var bobProfile = await GetProfile(client, bob);
        var aliceProfile = await GetProfile(client, alice);
        Assert.Contains($"Join A1 as shared@example.test (account ID {bobProfile.Id.Value:D})", html);
        Assert.DoesNotContain(aliceProfile.Id.Value.ToString("D"), html);
        Assert.DoesNotContain("delivery@example.test", html);
        var id = Field(html, "invitation");
        await Expect(InvitationPost(client, $"{path}/{id}/revoke", bob, bobForm), HttpStatusCode.NotFound);
        await Expect(InvitationPost(client, $"/workspaces/{second}/invitations/{id}/revoke", alice, adminForm),
            HttpStatusCode.NotFound);
        Assert.Empty(await Workspaces(client, bob));

        await Expect(Post(client, "/invitations/accept", bob + "; " + pending, null), HttpStatusCode.BadRequest);
        var form = (Cookie(confirm), Field(html, "__RequestVerificationToken"));
        Task<HttpResponseMessage> Redeem() =>
            InvitationPost(client, "/invitations/accept", bob + "; " + pending, form, "invitation", id);
        var results = await Task.WhenAll(Task.Run(Redeem), Task.Run(Redeem));
        using var successful = Assert.Single(results, response => response.StatusCode == HttpStatusCode.Redirect);
        Assert.Equal("/dashboard", successful.Headers.Location!.OriginalString);
        using var duplicate = Assert.Single(results, response => response.StatusCode == HttpStatusCode.NotFound);
        await Expect(Redeem(), HttpStatusCode.NotFound);
        await Expect(StageInvitation(client, token), HttpStatusCode.NotFound);

        var membership = Assert.Single(await Workspaces(client, bob));
        Assert.Equal(first, membership.Id);
        Assert.Equal("member", membership.Role);
        await Expect(Get(client, $"/workspaces/{first}", bob), HttpStatusCode.OK);
        await Expect(Get(client, "/modules/example", bob), HttpStatusCode.Forbidden);
        await Expect(Get(client, $"/workspaces/{second}", bob), HttpStatusCode.NotFound);
        await Expect(Get(client, path, bob), HttpStatusCode.NotFound);
        await Expect(InvitationPost(client, path, bob, bobForm, "email", "member@example.test"),
            HttpStatusCode.NotFound);
        await Expect(InvitationPost(client, $"{path}/{id}/revoke", bob, bobForm), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task InvalidExpiredAndRevokedInvitationsCannotBeOpenedOrRedeemed()
    {
        await using var app = await Start(invitations: true);
        using var client = app.GetTestClient();
        var alice = await SignIn(client, "alice");
        var bob = await SignIn(client, "bob");
        var adminForm = await FormCredentials(client, alice);
        await Expect(Post(client, "/workspaces", alice, adminForm, "A1"), HttpStatusCode.Redirect);
        var workspace = Assert.Single(await Workspaces(client, alice));
        var path = $"/workspaces/{workspace.Id}/invitations";
        await Expect(StageInvitation(client, new string('A', 64)), HttpStatusCode.NotFound);
        await Expect(StageInvitation(client, "invalid"), HttpStatusCode.NotFound);

        foreach (var revoke in new[] { true, false })
        {
            var token = await Issue(client, path, alice, adminForm);
            using var staged = await StageInvitation(client, token, bob);
            Assert.Equal(HttpStatusCode.Redirect, staged.StatusCode);
            var session = bob + "; " + Cookie(staged);
            using var confirmation = await Get(client, "/invitations/accept", session);
            confirmation.EnsureSuccessStatusCode();
            var html = await confirmation.Content.ReadAsStringAsync();
            var id = Field(html, "invitation");
            var form = (Cookie(confirmation), Field(html, "__RequestVerificationToken"));
            if (revoke)
            {
                await Expect(InvitationPost(client, $"{path}/{id}/revoke", alice, adminForm), HttpStatusCode.Redirect);
            }
            else
            {
                ExecuteCentral("UPDATE workspace_invitations SET expires_at = 0 WHERE id = $id", ("$id", id));
            }
            await Expect(StageInvitation(client, token), HttpStatusCode.NotFound);
            await Expect(InvitationPost(client, "/invitations/accept", session, form, "invitation", id),
                HttpStatusCode.NotFound);
        }

        Assert.Empty(await Workspaces(client, bob));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task StalePendingInvitationDoesNotTrapSignIn(bool revoke, bool invalidateBeforeSignIn)
    {
        await using var app = await Start(invitations: true);
        using var client = app.GetTestClient();
        var alice = await SignIn(client, "alice");
        var adminForm = await FormCredentials(client, alice);
        await Expect(Post(client, "/workspaces", alice, adminForm, "A1"), HttpStatusCode.Redirect);
        var workspace = Assert.Single(await Workspaces(client, alice));
        var path = $"/workspaces/{workspace.Id}/invitations";
        var token = await Issue(client, path, alice, adminForm);
        using var staged = await StageInvitation(client, token);
        var pending = Cookie(staged);
        using var confirmation = await Get(client, "/invitations/accept", alice + "; " + pending);
        confirmation.EnsureSuccessStatusCode();
        var id = Field(await confirmation.Content.ReadAsStringAsync(), "invitation");

        async Task Invalidate()
        {
            if (revoke)
                await Expect(InvitationPost(client, $"{path}/{id}/revoke", alice, adminForm), HttpStatusCode.Redirect);
            else
                ExecuteCentral("UPDATE workspace_invitations SET expires_at = 0 WHERE id = $id", ("$id", id));
        }

        if (invalidateBeforeSignIn)
            await Invalidate();
        var bob = await SignIn(client, "bob", pending, stalePendingInvitation: invalidateBeforeSignIn);
        if (!invalidateBeforeSignIn)
            await Invalidate();

        using var recovered = await Get(client, "/invitations/accept", bob + "; " + pending);
        Assert.Equal(HttpStatusCode.Redirect, recovered.StatusCode);
        Assert.Equal("/dashboard", recovered.Headers.Location!.OriginalString);
        Assert.Contains(recovered.Headers.GetValues("Set-Cookie"), cookie =>
            cookie.StartsWith("__Host-RouteControlInvitation=;", StringComparison.Ordinal) &&
            cookie.Contains("expires=", StringComparison.OrdinalIgnoreCase));
        await Expect(Get(client, "/dashboard", bob), HttpStatusCode.OK);
        Assert.Empty(await Workspaces(client, bob));
    }

    private static async Task<string> Issue(HttpClient client, string path, string session,
        (string Cookie, string Token) form)
    {
        using var response = await InvitationPost(client, path, session, form, "email", "delivery@example.test");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("delivery@example.test", html);
        var match = Regex.Match(html, "href=\"https://localhost/invitations/open#([0-9A-F]{64})\"");
        Assert.True(match.Success);
        return match.Groups[1].Value;
    }

    private static async Task<HttpResponseMessage> StageInvitation(HttpClient client, string token, string session = "")
    {
        using var response = await Get(client, "/invitations/open", session);
        response.EnsureSuccessStatusCode();
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        var form = (Cookie(response), Field(await response.Content.ReadAsStringAsync(), "__RequestVerificationToken"));
        return await InvitationPost(client, "/invitations/open", session, form, "token", token);
    }

    private static async Task<HttpResponseMessage> InvitationPost(HttpClient client, string path, string session,
        (string Cookie, string Token) form, string? name = null, string? value = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost" + path);
        var fields = new Dictionary<string, string> { ["__RequestVerificationToken"] = form.Token };
        if (name is not null)
        {
            fields.Add(name, value!);
        }
        request.Headers.Add("Cookie", string.IsNullOrEmpty(session) ? form.Cookie : session + "; " + form.Cookie);
        request.Content = new FormUrlEncodedContent(fields);
        return await client.SendAsync(request);
    }

    private static string Cookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

    private static string Field(string html, string name)
    {
        var match = Regex.Match(html, $"name=\"{Regex.Escape(name)}\" value=\"([^\"]+)\"");
        Assert.True(match.Success);
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }
}
