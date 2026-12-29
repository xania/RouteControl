var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/", () => Results.Text("RouteControl development bootstrap"));
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Run();
