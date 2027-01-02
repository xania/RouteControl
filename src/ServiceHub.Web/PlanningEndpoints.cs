using System.Collections.Immutable;
using System.Data.Common;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Data.Sqlite;
using ServiceHub.Domain;
using ServiceHub.Storage;

namespace ServiceHub.Web;

internal static class PlanningEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/workspaces/{id}/planning").RequireAuthorization();
        group.MapPut("/facts", ReplaceFacts);
        group.MapPost("/preview", Preview);
    }

    private static Task<IResult> ReplaceFacts(string id, PlanningFacts facts, HttpContext context,
        WorkspaceAccess access, IPlanningEntitlement entitlement, IAntiforgery antiforgery) =>
        Run(id, context, access, entitlement, antiforgery, database =>
        {
            if (!facts.IsValid())
                return Results.BadRequest("Supply nonnegative handling times and unique directed travel legs.");

            WorkspacePlanningFacts.Replace(database, facts);
            return Results.NoContent();
        });

    private static Task<IResult> Preview(string id, PlanningPreview request, HttpContext context,
        WorkspaceAccess access, IPlanningEntitlement entitlement, IAntiforgery antiforgery) =>
        Run(id, context, access, entitlement, antiforgery, database =>
        {
            if (!request.IsValid())
                return Results.BadRequest("Supply unique offer IDs, a start location, a valid horizon, currency and nonnegative costs.");

            var facts = WorkspacePlanningFacts.Read(database);
            if (facts is null)
                return Results.Conflict("Set workspace planning facts before previewing a route.");

            var catalogue = context.RequestServices.GetRequiredService<FreightMarketplace>();
            var offers = catalogue.List().Where(offer => request.OfferIds.Contains(offer.Id.Value)).ToImmutableArray();
            if (offers.Length != request.OfferIds.Length ||
                offers.Any(offer => offer.Details.Compensation.Currency != request.Currency))
                return Results.BadRequest("Select existing offers in the requested currency.");

            try
            {
                return Results.Ok(request.Calculate(offers, facts));
            }
            catch (OverflowException)
            {
                return Results.BadRequest("The route amounts exceed the supported range.");
            }
        });

    // The shared boundary owns the connection and requires access before invoking either operation.
    private static async Task<IResult> Run(string id, HttpContext context, WorkspaceAccess access,
        IPlanningEntitlement entitlement, IAntiforgery antiforgery, Func<DbConnection, IResult> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!WorkspaceId.TryParse(id, out var workspace) ||
            ServiceHubApplication.CurrentUser(context.User) is not { } user)
            return Results.NotFound();

        if (!await antiforgery.IsRequestValidAsync(context))
            return Results.BadRequest();

        try
        {
            using var database = access.OpenForPlanning(user, workspace, entitlement);
            return database is null ? Results.NotFound() : operation(database);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
