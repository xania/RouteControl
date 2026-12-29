using RouteControl.Web;

var builder = WebApplication.CreateBuilder(args);
var app = RouteControlApplication.Build(builder);
app.Run();
