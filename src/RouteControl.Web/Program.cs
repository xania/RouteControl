using Microsoft.Data.Sqlite;
using RouteControl.Demo;
using RouteControl.Web;
using System.Text.Json;

if (args.FirstOrDefault() is "--demo-build" or "--demo-invite" or "--demo-serve")
{
    try
    {
        if (args.Length < 3)
        {
            throw new ArgumentException("Demo commands require an explicit mode and marked root.");
        }
        var root = DemoRoot.Open(args[1], args[2]);
        switch (args[0])
        {
            case "--demo-build" when args.Length == 4:
                using (var snapshot = File.OpenRead(args[3]))
                {
                    DemoRelease.Build(root, snapshot);
                }
                return 0;
            case "--demo-invite" when args.Length == 5:
                if (Console.IsInputRedirected || Console.IsOutputRedirected ||
                    Environment.GetEnvironmentVariable("CI") is not null ||
                    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is not null)
                {
                    throw new InvalidOperationException("Invitation delivery requires an interactive local admin terminal.");
                }
                if (!InvitationToken.TryOrigin(args[4], out var origin))
                {
                    throw new ArgumentException("Specify an HTTPS origin.");
                }
                Console.WriteLine(DemoInvitations.Create(root, args[3], origin).AbsoluteUri);
                return 0;
            case "--demo-serve":
                var demoBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    Args = args[3..],
                    EnvironmentName = args[1]
                });
                RouteControlApplication.Build(demoBuilder, root).Run();
                return 0;
            default:
                throw new ArgumentException("Invalid demo command arguments.");
        }
    }
    catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or IOException
        or UnauthorizedAccessException or JsonException or SqliteException)
    {
        Console.Error.WriteLine("Demo command failed. Verify mode, root, snapshot and command arguments.");
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
RouteControlApplication.Build(builder).Run();
return 0;
