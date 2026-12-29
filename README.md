# RouteControl

Internal project for freight route planning. This commit is only a runnable
ASP.NET Core / .NET 10 bootstrap; authentication and workspace isolation are
not implemented yet. See issues #1–#3 for the agreed first increments.

## Local development

Requires the .NET 10 SDK and PowerShell 7.

    dotnet run --project src/RouteControl.Web/RouteControl.Web.csproj

The public development placeholder is available at the printed URL.
The /health endpoint returns a simple readiness response without personal data.

    pwsh -NoProfile -File ./verify.ps1

Verification restores and builds in Release, then launches the compiled
application on loopback and checks its health endpoint. The CI workflow uses
the same script. No real OAuth credentials, email provider, external database
or freight data are needed. Never commit secrets or real database files.
