using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ServiceHub.TranslatorOnboarding;

public static class TranslatorOnboardingModule
{
    public static void AddTranslatorOnboarding(this IServiceCollection services, string privateDatabasePath)
    {
        var store = new TranslatorStore(privateDatabasePath);
        store.Initialize();
        services.AddSingleton(store);
        services.AddSingleton<ITranslatorEligibility>(store);
        services.AddAntiforgery();
    }

    public static void MapTranslatorOnboarding(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/translator").RequireAuthorization();
        group.AddEndpointFilter(async (invocation, next) =>
        {
            invocation.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(invocation);
        });

        group.MapGet("", ApplicantPage);
        group.MapGet("/application", ApplicantDetails);
        group.MapPost("/application", Submit);
        group.MapGet("/review", ReviewQueue);
        group.MapGet("/review/{id:guid}", ReviewPage);
        group.MapGet("/review/{id:guid}/application", ReviewDetails);
        group.MapPost("/review/{id:guid}", Review);
    }

    private static IResult ApplicantPage(HttpContext context, ITranslatorIdentity identity,
        TranslatorStore store, IAntiforgery antiforgery) =>
        identity.Resolve(context) is { } actor
            ? TranslatorPages.Applicant(store.Find(actor.UserId), actor.CanReview, antiforgery.GetAndStoreTokens(context))
            : Results.Forbid();

    private static IResult ApplicantDetails(HttpContext context, ITranslatorIdentity identity,
        TranslatorStore store) =>
        identity.Resolve(context) is { } actor ? Details(store.Find(actor.UserId)) : Results.Forbid();

    private static async Task<IResult> Submit(HttpContext context, ITranslatorIdentity identity,
        TranslatorStore store, IAntiforgery antiforgery)
    {
        if (identity.Resolve(context) is not { } actor)
            return Results.Forbid();

        if (await ValidForm(context, antiforgery) is not { } form)
            return Results.BadRequest();

        if (form["pairs"].Count != 1 || form["qualifications"].Count != 1 || form["evidence"].Count > 1 ||
            !TranslatorApplication.TryCreate(actor.UserId, form["pairs"].ToString(),
                form["qualifications"].ToString(), form["evidence"].ToString(), out var application))
            return Results.BadRequest("Enter up to 20 source>target language pairs and your qualifications.");

        return store.Submit(application) ? Results.Redirect("/translator") : Results.Conflict();
    }

    private static IResult ReviewQueue(HttpContext context, ITranslatorIdentity identity, TranslatorStore store) =>
        identity.Resolve(context) is { CanReview: true } actor
            ? TranslatorPages.Queue(store.ReviewQueue().Where(entry => entry.UserId != actor.UserId))
            : Results.Forbid();

    private static IResult ReviewPage(Guid id, HttpContext context, ITranslatorIdentity identity,
        TranslatorStore store, IAntiforgery antiforgery)
    {
        if (!CanReview(identity.Resolve(context), id))
            return Results.Forbid();

        return store.Find(id) is { } application
            ? TranslatorPages.Review(application, antiforgery.GetAndStoreTokens(context))
            : Results.NotFound();
    }

    private static IResult ReviewDetails(Guid id, HttpContext context, ITranslatorIdentity identity,
        TranslatorStore store) =>
        CanReview(identity.Resolve(context), id) ? Details(store.Find(id)) : Results.Forbid();

    private static async Task<IResult> Review(Guid id, HttpContext context, ITranslatorIdentity identity,
        TranslatorStore store, IAntiforgery antiforgery)
    {
        if (!CanReview(identity.Resolve(context), id))
            return Results.Forbid();

        if (await ValidForm(context, antiforgery) is not { } form ||
            ReviewTransition.For(form["decision"].ToString()) is not { } transition)
            return Results.BadRequest();

        if (!store.Review(id, transition))
            return Results.Conflict();

        return context.Request.GetTypedHeaders().Accept.Any(value => value.MediaType.Value == "application/json")
            ? Results.Ok(new { status = transition.To.ToString(), roleChange = transition.RoleChange(id) })
            : Results.Redirect($"/translator/review/{id:D}");
    }

    private static bool CanReview(TranslatorActor? actor, Guid applicant) =>
        actor is { CanReview: true } reviewer && reviewer.UserId != applicant;

    private static IResult Details(Application? application) => application is null
        ? Results.NotFound()
        : Results.Ok(new
        {
            application.UserId,
            Status = application.Status.ToString(),
            LanguagePairs = application.LanguagePairs.Split(','),
            application.Qualifications,
            application.Evidence
        });

    private static async Task<IFormCollection?> ValidForm(HttpContext context, IAntiforgery antiforgery)
    {
        if (!string.Equals(context.Request.ContentType?.Split(';')[0],
                "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) ||
            !await antiforgery.IsRequestValidAsync(context))
            return null;

        return await context.Request.ReadFormAsync(context.RequestAborted);
    }
}
