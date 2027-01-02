using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;

namespace ServiceHub.TranslatorOnboarding;

public readonly record struct TranslatorActor(Guid UserId, bool CanReview);

public interface ITranslatorIdentity
{
    TranslatorActor? Resolve(HttpContext context);
}

public interface ITranslatorEligibility
{
    bool HasActiveRole(Guid userId);
    bool IsEligible(Guid userId, string sourceLanguage, string targetLanguage);
}

public sealed record TranslatorRoleChanged(Guid UserId, bool Active);

internal enum ApplicationStatus
{
    Pending,
    Approved,
    Rejected,
    Revoked
}

internal sealed record Application(Guid UserId, ApplicationStatus Status, string LanguagePairs,
    string Qualifications, string? Evidence);

internal static class TranslatorApplication
{
    public static bool TryCreate(Guid userId, string pairs, string qualifications, string evidence,
        [NotNullWhen(true)] out Application? application)
    {
        application = null;
        if (pairs.Length > 512 || qualifications.Length > 4000 || evidence.Length > 8000)
            return false;

        var normalized = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in pairs.Split(',', StringSplitOptions.TrimEntries))
        {
            var languages = entry.Split('>', StringSplitOptions.TrimEntries);
            if (languages.Length != 2 || NormalizePair(languages[0], languages[1]) is not { } pair)
                return false;

            normalized.Add(pair);
        }

        if (normalized.Count > 20 || string.IsNullOrWhiteSpace(qualifications))
            return false;

        application = new(userId, ApplicationStatus.Pending, string.Join(',', normalized),
            qualifications.Trim(), string.IsNullOrWhiteSpace(evidence) ? null : evidence.Trim());
        return true;
    }

    public static string? NormalizePair(string source, string target)
    {
        var from = NormalizeLanguage(source);
        var to = NormalizeLanguage(target);
        return from is null || to is null || from == to ? null : $"{from}>{to}";
    }

    private static string? NormalizeLanguage(string input)
    {
        var language = input.Trim().ToLowerInvariant();
        if (language.Length is < 2 or > 35)
            return null;

        var parts = language.Split('-');
        if (parts[0].Length is < 2 or > 8 || !parts[0].All(char.IsAsciiLetter) ||
            parts.Skip(1).Any(part => part.Length is < 1 or > 8 || !part.All(char.IsAsciiLetterOrDigit)))
            return null;

        return language;
    }
}

internal sealed record ReviewTransition(ApplicationStatus From, ApplicationStatus To)
{
    public static ReviewTransition? For(string decision) => decision switch
    {
        "approve" => new(ApplicationStatus.Pending, ApplicationStatus.Approved),
        "reject" => new(ApplicationStatus.Pending, ApplicationStatus.Rejected),
        "revoke" => new(ApplicationStatus.Approved, ApplicationStatus.Revoked),
        _ => null
    };

    public TranslatorRoleChanged? RoleChange(Guid userId) => To switch
    {
        ApplicationStatus.Approved => new(userId, true),
        ApplicationStatus.Revoked => new(userId, false),
        _ => null
    };
}
