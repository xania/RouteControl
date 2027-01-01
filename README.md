# ServiceHub

ServiceHub is a .NET 10 application for freight route planning. The
application supports Google sign-in, a private profile dashboard, and isolated
workspaces.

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
| `Storage__Path` | Optional central SQLite file path. Defaults to `data/routecontrol.db` under the application content root. |
| `Storage__WorkspaceRoot` | Optional workspace storage root. Defaults to `data/workspaces` under the application content root. |
| `Marketplace__Directory` | Optional directory for the global `marketplace.db` file. Defaults to `data/marketplace` under the application content root. |

The default central database filename `routecontrol.db` is retained for compatibility.
If the `ServiceHub.Web` content root has a sibling `RouteControl.Web/data`
directory from an older checkout, the default central, workspace, and marketplace
stores use that directory. When default storage is needed, startup fails on
legacy directory access or I/O errors rather than creating a replacement database.
Explicit storage settings take precedence and resolve relative paths against the
current content root.

The app creates or upgrades the central database at startup. Reuse all
configured storage locations across runs to preserve profiles, membership,
workspace selections, and workspace data. Use a local writable disk.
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
endpoints must check their workspace membership before opening storage and
enforce any additional permissions their operations require.

## Workspaces and storage operations

The dashboard shows the workspaces the signed-in user belongs to. Creating a
workspace gives its creator administrator membership. Accounts start with an
empty list. Switching updates the user's saved selection. Workspace URLs check
membership directly, including when the requested workspace differs from the
saved selection. The central database stores identity, registry, membership, and
selection data.

Each workspace directory is named with an application-generated opaque ID and
contains its own SQLite database. Keep the root outside public file serving and
restrict filesystem write access to the application account and trusted
operators. The application rejects linked path components and SQLite sidecars.
It provisions the database before publishing the registry entry and creator
membership in one central transaction. A failed provisioning attempt can leave
an unregistered directory. Retrying uses a fresh ID and never adopts those files.

The workspace directory is the unit of storage export, backup, restore, and
deletion. For offline maintenance, stop the application before copying, replacing,
or removing workspace files so that SQLite sidecars remain consistent with the
database. Restore a backup to its original workspace ID. Back up central identity
and membership metadata separately. Removing a workspace directory takes that
workspace's data offline and leaves its registry and membership intact. These
operations are operator-managed and have no HTTP endpoints.

## Workspace invitations

Workspace administrators can create and revoke invitations from the dashboard.
For local testing, set the environment to Development and set
`Invitations__Origin=https://localhost:7043` to match the app's HTTPS URL. The
development transport displays a delivery preview for the supplied address so
you can copy the link into a separate browser session. It sends no email.
A production transport has not been configured.

The existing invitation cookie name and data protection purpose, __Host-RouteControlInvitation, are retained for compatibility across the internal rename.

Invitation links expire after 48 hours and should be handled like passwords.
The recipient signs in with their own account and confirms acceptance before
receiving member access to the named workspace.

## Verification

    pwsh -NoProfile -File ./verify.ps1

The script builds in Release, runs integration tests against a simulated Google
backchannel and temporary SQLite files, and checks the compiled application over
loopback HTTP. CI runs the same script. Verification requires no OAuth
credentials, external database, or live profile data.

NuGet audit remains enabled for all packages and severities. NU1900-NU1904 are
nonblocking diagnostics locally and in CI; IssuePilot records them as low-priority
follow-ups. Invalid audit sources (NU1905) and actual restore, build, test, or
smoke failures still fail verification. Full CI is still mandatory.
