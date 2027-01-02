using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.TranslatorOnboarding;

internal static class TranslatorPages
{
    public static IResult Applicant(Application? application, bool canReview, AntiforgeryTokenSet tokens)
    {
        var details = application is null
            ? $"""
                <form method="post" action="/translator/application">
                  {Token(tokens)}
                  <p><label>Language pairs (comma separated, e.g. en&gt;nl,nl&gt;en)
                    <input name="pairs" maxlength="512" required></label></p>
                  <p><label>Qualifications <textarea name="qualifications" maxlength="4000" required></textarea></label></p>
                  <p><label>Supporting evidence (optional text)
                    <textarea name="evidence" maxlength="8000"></textarea></label></p>
                  <button>Submit for review</button>
                </form>
                """
            : Describe(application);
        var reviewLink = canReview ? """<p><a href="/translator/review">Review applications</a></p>""" : "";
        return Page("Translator application", $"""
            <p>Applications are reviewed manually. Approval does not confer sworn or legal translator status.</p>
            <p>Qualifications and evidence are visible to you and designated reviewers.</p>
            {details}
            {reviewLink}
            """);
    }

    public static IResult Queue(IEnumerable<(Guid UserId, ApplicationStatus Status)> entries) =>
        Page("Translator review", "<ul>" + string.Concat(entries.Select(entry =>
            $"""<li><a href="/translator/review/{entry.UserId:D}">{entry.UserId:D}</a> ({entry.Status})</li>""")) + "</ul>");

    public static IResult Review(Application application, AntiforgeryTokenSet tokens)
    {
        var actions = application.Status switch
        {
            ApplicationStatus.Pending => """
                <button name="decision" value="approve">Approve</button>
                <button name="decision" value="reject">Reject</button>
                """,
            ApplicationStatus.Approved => """<button name="decision" value="revoke">Revoke</button>""",
            _ => ""
        };
        var form = actions.Length == 0 ? "" : $"""
            <form method="post" action="/translator/review/{application.UserId:D}">
              {Token(tokens)}
              {actions}
            </form>
            """;
        return Page("Review translator application", Describe(application) + form +
            """<p><a href="/translator/review">Review applications</a></p>""");
    }

    private static string Describe(Application application) => $"""
        <dl>
          <dt>Status</dt><dd>{application.Status}</dd>
          <dt>Language pairs</dt><dd>{Encode(application.LanguagePairs)}</dd>
          <dt>Qualifications</dt><dd>{Encode(application.Qualifications)}</dd>
          <dt>Supporting evidence</dt><dd>{Encode(application.Evidence ?? "")}</dd>
        </dl>
        """;

    private static string Token(AntiforgeryTokenSet tokens) => $"""
        <input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(tokens.RequestToken!)}">
        """;

    private static string Encode(string value) => HtmlEncoder.Default.Encode(value);

    private static IResult Page(string title, string body) => Results.Content($"""
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{title}</title></head>
        <body><main><h1>{title}</h1>{body}</main></body>
        </html>
        """, "text/html; charset=utf-8");
}
