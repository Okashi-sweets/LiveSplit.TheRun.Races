using System.Net;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 48650));
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();
var lab = new RaceLab(app.Lifetime.ApplicationStopping);

app.Use(async (context, next) =>
{
    if (context.Request.Host.Host != "127.0.0.1" || context.Request.Host.Port != 48650)
    {
        context.Response.StatusCode = 400;
        return;
    }
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
    context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseWebSockets();
var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var page = Path.Combine(webRoot, "index.html");
app.MapGet("/", (HttpContext context) => context.WebSockets.IsWebSocketRequest
    ? lab.Subscribe(context) : Results.File(page, "text/html; charset=utf-8").ExecuteAsync(context));
app.MapGet("/lab.js", () => Results.File(Path.Combine(webRoot, "lab.js"), "text/javascript; charset=utf-8"));
app.MapGet("/lab.css", () => Results.File(Path.Combine(webRoot, "lab.css"), "text/css; charset=utf-8"));
app.MapGet("/races", () => Results.File(page, "text/html; charset=utf-8"));
app.MapGet("/races/{id}", () => Results.File(page, "text/html; charset=utf-8"));
app.MapGet("/state", lab.Inspect);
app.MapGet("/health", () => Results.Text("LiveSplit.TheRun.Races Phase 6.5"));
app.MapGet("/favicon.ico", () => Results.NoContent());
app.MapPost("/control", (Command cmd, HttpRequest request) =>
    request.Headers.TryGetValue("Origin", out var origin) && origin != "http://127.0.0.1:48650"
        ? Results.StatusCode(403) : lab.Apply(cmd));
app.MapGet("/active", () => lab.Read("active"));
app.MapGet("/session", (HttpRequest request) => lab.Read("session", request.Query["id"]));
app.MapGet("/{id}", (string id) => lab.Read(id));
await app.StartAsync();
Console.WriteLine("Race test server: http://127.0.0.1:48650/");
await app.WaitForShutdownAsync();
