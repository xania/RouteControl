using Microsoft.Data.Sqlite;
using RouteControl.Demo;
using RouteControl.Storage;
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
        DemoRoot.RequireMode(args[1]);
        var demoBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args[0] == "--demo-serve" ? args[3..] : [],
            EnvironmentName = args[1]
        });
        var ordinaryStorage = RouteControlApplication.OrdinaryStorage(demoBuilder);
        var root = DemoRoot.Open(args[1], args[2], RouteControlApplication.PublicRoot(demoBuilder.Environment),
            ordinaryStorage.ProtectedPaths);
        switch (args[0])
        {
            case "--demo-build" when args.Length == 4:
                var snapshotPath = Path.GetFullPath(args[3]);
                SqliteStoragePaths.RejectLinkedFile(snapshotPath);
                using (var snapshot = File.OpenRead(snapshotPath))
                {
                    DemoRelease.Build(root, snapshot);
                }
                return 0;
            case "--demo-invite" when args.Length == 5:
                DemoInvitations.RequireInteractiveDelivery(Console.IsInputRedirected, Console.IsOutputRedirected,
                    Environment.GetEnvironmentVariable("CI"), Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
                if (!InvitationToken.TryOrigin(args[4], out var origin))
                {
                    throw new ArgumentException("Specify an HTTPS origin.");
                }
                Console.WriteLine(DemoInvitations.Create(root, args[3], origin).AbsoluteUri);
                return 0;
            case "--demo-serve":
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
