using ServiceHub.Web;

var builder = WebApplication.CreateBuilder(args);
var app = ServiceHubApplication.Build(builder);
app.Run();
