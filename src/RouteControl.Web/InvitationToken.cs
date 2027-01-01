using System.Security.Cryptography;
using System.Text;

namespace RouteControl.Web;

internal static class InvitationToken
{
    public static TimeSpan Lifetime => TimeSpan.FromDays(2);

    public static string Create() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    public static Uri Link(Uri origin, string token) => new(origin, "/invitations/open#" + token);

    public static bool TryOrigin(string? value, out Uri origin)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var candidate) &&
            candidate.Scheme == Uri.UriSchemeHttps && candidate.UserInfo.Length == 0 &&
            candidate.AbsolutePath == "/" && candidate.Query.Length == 0 && candidate.Fragment.Length == 0)
        {
            origin = candidate;
            return true;
        }
        origin = null!;
        return false;
    }
}
