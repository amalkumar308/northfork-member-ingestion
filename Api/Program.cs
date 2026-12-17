using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{builder.Configuration["PORT"] ?? "8080"}");
builder.Logging.ClearProviders().AddJsonConsole().AddFilter((category, _) => category == "Northfork");
var app = builder.Build();
var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Northfork");
var connection = builder.Configuration.GetConnectionString("Postgres");

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    try
    {
        await next();
    }
    catch (Exception e)
    {
        log.LogError("Request failed: {ErrorType}", e.GetType().Name);
        if (context.Response.HasStarted) context.Abort();
        else context.Response.StatusCode = 500;
    }
    log.LogInformation("HTTP {Route} {Status}", (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
        ?? "unmatched", context.Response.StatusCode);
});

app.MapGet("/", () => Results.Content("""
    <!doctype html><html lang="en"><meta charset="utf-8"><title>Northfork status</title>
    <main><h1>Northfork member service</h1><a href="/health">Health</a> &middot;
    <a href="/ready">Readiness</a><p>Member access requires authentication.</p></main></html>
    """, "text/html"));
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/ready", async (CancellationToken ct) =>
{
    try
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var check = new NpgsqlCommand("SELECT 1", db);
        if (await check.ExecuteScalarAsync(ct) is 1)
            return Results.Ok(new { status = "ready", postgres = "connected" });
    }
    catch (Exception e)
    {
        log.LogWarning("Readiness failed: {ErrorType}", e.GetType().Name);
    }
    return Results.Json(new { status = "unavailable" }, statusCode: 503);
});
app.Run();
