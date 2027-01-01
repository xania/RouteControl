using System.Globalization;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using RouteControl.Domain;

namespace RouteControl.Web;

internal static class MarketplaceEndpoints
{
    public static void Map(WebApplication app)
    {
        var marketplace = app.MapGroup("/marketplace").RequireAuthorization();
        marketplace.MapGet("", Browse);
        marketplace.MapPost("", Publish);
    }

    private static IResult Browse(HttpContext context, FreightMarketplace marketplace, IAntiforgery antiforgery,
        [FromServices] ILocationLookup? lookup = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RouteControlApplication.CurrentUser(context.User) is not { } user || user.Value == Guid.Empty)
        {
            return Results.Forbid();
        }

        var query = context.Request.Query;
        var oldestFirst = query["sort"].ToString() == "oldest";
        var search = new MarketplaceSearch(query["place"].ToString(), query["centre"].ToString(),
            query["radius"].ToString());
        var (radius, error) = query["place"].Count > 1 || query["centre"].Count > 1 || query["radius"].Count > 1
            ? (null, "Enter a single value for each search field.")
            : search.Resolve(lookup);
        IEnumerable<FreightOffer> matches = [];
        if (error is null)
        {
            var offers = marketplace.List(oldestFirst);
            matches = radius is null ? offers : radius.Match(offers);
        }
        var rows = string.Concat(matches.Select(OfferRow));
        var listing = error is not null
            ? $"""<p role="alert">{Encode(error)}</p>"""
            : rows.Length == 0 ? "<p>No offers found.</p>" : $"<ul>{rows}</ul>";

        var tokens = antiforgery.GetAndStoreTokens(context);
        return RouteControlApplication.Page("Freight marketplace", $"""
            <a href="/dashboard">Dashboard</a>
            <h2>Published offers</h2>
            {SearchForm(search, lookup is not null, oldestFirst)}
            {listing}
            <h2>Publish an offer</h2>
            <form method="post" action="/marketplace">
                <input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(tokens.RequestToken!)}">
                <p><label>Origin <input name="origin" required></label></p>
                <p><label>Pickup latitude, longitude <input name="pickupCoordinates" required></label></p>
                <p><label>Destination <input name="destination" required></label></p>
                <p><label>Pickup starts (UTC) <input type="datetime-local" name="pickupStart" required></label></p>
                <p><label>Pickup ends (UTC) <input type="datetime-local" name="pickupEnd" required></label></p>
                <p><label>Delivery starts (UTC, optional) <input type="datetime-local" name="deliveryStart"></label></p>
                <p><label>Delivery ends or deadline (UTC) <input type="datetime-local" name="deliveryEnd" required></label></p>
                <p><label>Compensation <input type="number" name="amount" min="0" step="any" required></label>
                <label>Currency <input name="currency" pattern="[A-Z][A-Z][A-Z]" placeholder="EUR" required></label></p>
                <p><label>Freight requirements <textarea name="description" required></textarea></label></p>
                <p><label>Vehicle requirements (optional) <textarea name="vehicleRequirements"></textarea></label></p>
                <button type="submit">Publish offer</button>
            </form>
            """);
    }

    private static string SearchForm(MarketplaceSearch search, bool placeLookupAvailable, bool oldestFirst)
    {
        var placeField = placeLookupAvailable
            ? $"""<p><label>Place <input name="place" value="{Encode(search.Place)}" placeholder="Alder depot"></label></p>"""
            : "";
        var clearFilterUrl = oldestFirst ? "/marketplace?sort=oldest" : "/marketplace";
        return $"""
            <form method="get" action="/marketplace">
                <p><label>Publication order <select name="sort">
                    <option value="newest"{(oldestFirst ? "" : " selected")}>Newest first</option>
                    <option value="oldest"{(oldestFirst ? " selected" : "")}>Oldest first</option>
                </select></label></p>
                {placeField}
                <p><label>Search latitude, longitude <input name="centre" value="{Encode(search.Coordinates)}"></label></p>
                <p><label>Radius (km) <input name="radius" type="number" min="0" step="any" value="{Encode(search.Distance)}"></label></p>
                <button type="submit">Apply</button>
                <a href="{clearFilterUrl}">Clear filter</a>
            </form>
            """;
    }

    private static async Task<IResult> Publish(HttpContext context, FreightMarketplace marketplace,
        IAntiforgery antiforgery)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RouteControlApplication.CurrentUser(context.User) is not { } publisher || publisher.Value == Guid.Empty)
        {
            return Results.Forbid();
        }

        IFormCollection form;
        try
        {
            if (!context.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest("Reload the marketplace and submit the offer again.");
            }
            form = await context.Request.ReadFormAsync(context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            return Results.BadRequest("Invalid offer form.");
        }

        var (draft, error) = ParseDraft(form);
        if (draft is null)
        {
            return Results.BadRequest(error);
        }

        try
        {
            marketplace.Publish(publisher, draft);
        }
        catch (ArgumentException exception) when (exception.ParamName == "details")
        {
            return Results.BadRequest(exception.Message);
        }
        return Results.Redirect("/marketplace");
    }

    private static (FreightOfferDraft? Draft, string? Error) ParseDraft(IFormCollection form)
    {
        if (form.Any(field => field.Value.Count != 1))
        {
            return (null, "Enter a single value for each field.");
        }

        var deliveryStart = form["deliveryStart"].ToString();
        if (!ParseUtc(form["pickupStart"].ToString(), out var pickupStart) ||
            !ParseUtc(form["pickupEnd"].ToString(), out var pickupEnd) ||
            !ParseUtc(form["deliveryEnd"].ToString(), out var deliveryEnd))
        {
            return (null, "Enter valid UTC pickup times and a UTC delivery end or deadline.");
        }

        DateTimeOffset? startsAt = null;
        if (deliveryStart.Length != 0)
        {
            if (!ParseUtc(deliveryStart, out var start))
            {
                return (null, "Enter a valid UTC delivery start or leave it blank for a deadline.");
            }
            startsAt = start;
        }

        if (!ParseExactAmount(form["amount"].ToString(), out var amount))
        {
            return (null, "Enter a valid compensation amount.");
        }

        if (GeographicInput.ParseCoordinates(form["pickupCoordinates"].ToString()) is not { } pickupCoordinates)
        {
            return (null, "Enter valid pickup latitude and longitude, separated by a comma.");
        }

        var vehicle = form["vehicleRequirements"].ToString().Trim();
        return (new FreightOfferDraft(form["origin"].ToString().Trim(), form["destination"].ToString().Trim(),
            new(pickupStart, pickupEnd), new(startsAt, deliveryEnd),
            new(amount, form["currency"].ToString().Trim()),
            new(form["description"].ToString().Trim(), vehicle.Length == 0 ? null : vehicle))
            { PickupCoordinates = pickupCoordinates }, null);
    }

    private static bool ParseExactAmount(string value, out decimal amount)
    {
        return decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out amount) &&
            NormalizeAmount(value) == NormalizeAmount(amount.ToString(CultureInfo.InvariantCulture));
    }

    private static string NormalizeAmount(string value)
    {
        // Compare magnitudes for precision. The domain validates the parsed sign.
        var magnitude = value.TrimStart('+', '-').TrimStart('0');
        return magnitude.Contains('.') ? magnitude.TrimEnd('0').TrimEnd('.') : magnitude;
    }

    private static bool ParseUtc(string value, out DateTimeOffset time) =>
        DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out time);

    private static string OfferRow(FreightOffer publishedOffer)
    {
        var offer = publishedOffer.Details;
        var publication = publishedOffer.PublishedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var delivery = offer.Delivery.StartsAt is { } start
            ? $"{Utc(start)} to {Utc(offer.Delivery.EndsAt)}"
            : $"By {Utc(offer.Delivery.EndsAt)}";
        var vehicle = offer.Requirements.VehicleRequirements is { } requirements
            ? $"<dt>Vehicle requirements</dt><dd>{Encode(requirements)}</dd>"
            : "";
        return $"""
            <li>
                <h3>{Encode(offer.Origin)} to {Encode(offer.Destination)}</h3>
                <dl>
                    <dt>Published</dt><dd><time datetime="{publication}">{Utc(publishedOffer.PublishedAt)}</time></dd>
                    <dt>Pickup</dt><dd>{Utc(offer.Pickup.StartsAt)} to {Utc(offer.Pickup.EndsAt)}</dd>
                    <dt>Delivery</dt><dd>{delivery}</dd>
                    <dt>Compensation</dt><dd>{offer.Compensation.Amount.ToString(CultureInfo.InvariantCulture)} {Encode(offer.Compensation.Currency)}</dd>
                    <dt>Freight requirements</dt><dd>{Encode(offer.Requirements.Description)}</dd>
                    {vehicle}
                </dl>
            </li>
            """;
    }

    private static string Utc(DateTimeOffset time) => time.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture);
    private static string Encode(string value) => HtmlEncoder.Default.Encode(value);
}
