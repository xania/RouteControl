# ServiceHub

ServiceHub is a .NET 10 application for freight route planning. The first
increment supports Google sign-in and a private profile dashboard.

## Local development

Install the .NET 10 SDK and PowerShell 7.4 or later. Trust the ASP.NET Core
development certificate once, then run the app on the documented local HTTPS URL.

    dotnet dev-certs https --trust
    dotnet run --project src/ServiceHub.Web -- --urls https://localhost:7043

Open https://localhost:7043. The home page and `/health` are available without
Google configuration. To enable sign-in, create a Google OAuth **Web application**
client with `https://localhost:7043/signin-google` as an authorized redirect URI.
Configure the Google consent screen for an external audience and make it available
to the intended accounts. Google's Testing publication status limits access to
its configured test users. ServiceHub applies no email or domain allowlist.

Set these environment variables in the process that runs the app. Supply the
client secret through a private environment or secret manager.

| Variable | Purpose |
| --- | --- |
| `Authentication__Google__ClientId` | Google OAuth web client ID |
| `Authentication__Google__ClientSecret` | Google OAuth web client secret |
| `Storage__Path` | Optional SQLite file path. Defaults to `data/routecontrol.db` under the application content root. |
| `Marketplace__Directory` | Optional directory for the global `marketplace.db` file. Defaults to `data/marketplace` under the application content root. |

The default profile filename `routecontrol.db` is retained for compatibility.
If the `ServiceHub.Web` content root has a sibling `RouteControl.Web/data`
directory from an older checkout, both default stores continue to use that
directory. Explicit storage settings still take precedence and resolve relative
paths against the current content root.

The app creates the database and initializes its schema on first start. Point
subsequent runs at the same file to preserve profiles. Use a local writable disk.
Verify filesystem locking and durability before using SQLite on network-backed
storage, including in Azure App Service. Keep databases, private configuration,
and secrets out of Git.

The marketplace store opens when the marketplace service is first used. Keep its
directory on application-controlled storage outside workspace storage.

## Identity and access

The Google adapter uses the ASP.NET Core OAuth handler's authorization-code flow
with PKCE and correlation checks. It maps the issuer and stable subject from
Google's user-info response to an internal user ID. The session contains the
internal ID. SQLite stores the external identity mapping and the initial profile
name and email. Email is profile data and is never used to link accounts.

`/dashboard` and `/profile` require an authenticated session. Both resolve the
profile from that session. Sign-in grants no module permissions. Endpoints
without explicit authorization metadata are denied by default. Future module
endpoints need a separate authorization policy.

## Verification

    pwsh -NoProfile -File ./verify.ps1

The script builds in Release, runs integration tests against a simulated Google
backchannel and temporary SQLite files, and checks the compiled application over
loopback HTTP. CI runs the same script. Verification requires no OAuth
credentials, external database, or live profile data.
