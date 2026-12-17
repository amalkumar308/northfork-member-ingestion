using Npgsql;
using System.Diagnostics;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{builder.Configuration["PORT"] ?? "8080"}");
builder.Logging.ClearProviders().AddJsonConsole().AddFilter((category, _) => category == "Northfork");
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = Rules.Json.PropertyNamingPolicy;
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});
builder.Services.AddScoped<Caller>();
var app = builder.Build();
var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Northfork");
var connection = builder.Configuration.GetConnectionString("Postgres");
var store = new Store(connection ?? "", new SourceKeys());
var sessions = new Sessions(TimeProvider.System);
var initialized = false;
app.Lifetime.ApplicationStarted.Register(() => _ = Initialize());

async Task Initialize()
{
    while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
    {
        try
        {
            await store.Import("northfork", Path.Combine(AppContext.BaseDirectory, "Exports"));
            Volatile.Write(ref initialized, true);
            log.LogInformation("Import committed");
            return;
        }
        catch (Exception e)
        {
            log.LogError("Import failed: {ErrorType}", e.GetType().Name);
            await Task.Delay(TimeSpan.FromSeconds(10), app.Lifetime.ApplicationStopping);
        }
    }
}

app.UseRouting();
app.Use(async (context, next) =>
{
    var start = Stopwatch.GetTimestamp();
    context.Response.Headers.CacheControl = "no-store";
    try
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<RequiresSession>() is { } auth)
        {
            var tenant = sessions.Authenticate(Bearer(context.Request), auth.Operator);
            if (tenant == null) context.Response.StatusCode = 401;
            else if (!Volatile.Read(ref initialized)) context.Response.StatusCode = 503;
            else
            {
                context.RequestServices.GetRequiredService<Caller>().Tenant = tenant;
                await next();
            }
        }
        else await next();
    }
    catch (Exception e)
    {
        log.LogError("Request failed: {ErrorType}", e.GetType().Name);
        if (context.Response.HasStarted) context.Abort();
        else context.Response.StatusCode = 500;
    }
    store.Metrics.Request(context.Response.StatusCode, Stopwatch.GetElapsedTime(start));
    log.LogInformation("HTTP {Route} {Status}", (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
        ?? "unmatched", context.Response.StatusCode);
});

static string Bearer(HttpRequest request)
{
    var header = request.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : "";
}

app.MapPost("/session", (HttpRequest request) =>
    sessions.Start(builder.Configuration, Bearer(request)) is { } token
        ? Results.Ok(new { token, idle_minutes = 15 }) : Results.Unauthorized());

var ops = app.MapGroup("/ops").WithMetadata(new RequiresSession(true));
ops.MapGet("/dead-letters", async (Caller caller) => Results.Ok(await store.Pending(caller.Tenant)));
ops.MapPost("/dead-letters/replay", async (Caller caller, Correction body) =>
    await store.Replay(caller.Tenant, body) switch
    {
        ReplayResult.Resolved => Results.NoContent(),
        ReplayResult.Missing => Results.NotFound(),
        ReplayResult.Unavailable => Results.Conflict(),
        _ => Results.UnprocessableEntity()
    });
ops.MapPost("/audit", async (Caller caller, LookupRequest body) =>
    string.IsNullOrWhiteSpace(body.MbrId) ? Results.BadRequest() :
        Results.Ok(await store.Audit(caller.Tenant, body.MbrId)));

var api = app.MapGroup("/api").WithMetadata(new RequiresSession(false));
api.MapPost("/lookup", async (Caller caller, LookupRequest body) =>
{
    if (string.IsNullOrWhiteSpace(body.MbrId)) return Results.BadRequest();
    var rows = await store.Lookup(caller.Tenant, body.MbrId);
    return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows.Single());
});

api.MapPost("/search", async (Caller caller, ManagerRequest body) =>
    string.IsNullOrWhiteSpace(body.CareManager) ? Results.BadRequest() :
        Results.Ok(await store.Search(caller.Tenant, body.CareManager)));

api.MapPost("/worklist", async (Caller caller, ManagerRequest body) =>
    string.IsNullOrWhiteSpace(body.CareManager) ? Results.BadRequest() :
        Results.Ok(Rules.Worklist(await store.Search(caller.Tenant, body.CareManager))));

api.MapPost("/outcomes", async (Caller caller, Contact body) =>
{
    if (string.IsNullOrWhiteSpace(body.MbrId) || body.At == default || body.At > DateTimeOffset.UtcNow ||
        Rules.Normalize(body.Outcome) is not ("reached" or "voicemail" or "no_answer" or "wrong_number") ||
        Rules.Normalize(body.Channel) is not ("" or "unknown" or "phone"))
        return Results.BadRequest();
    return await store.Record(caller.Tenant, body) ? Results.NoContent() : Results.NotFound();
});

app.MapGet("/", () => Results.Content("""
    <!doctype html><html lang="en"><meta charset="utf-8"><title>Northfork status</title>
    <main><h1>Northfork member service</h1><a href="/health">Health</a> &middot;
    <a href="/ready">Readiness</a><p>Member access requires authentication.</p></main></html>
    """, "text/html"));
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/metrics", () => Results.Text(store.Metrics.Render(), "text/plain; version=0.0.4; charset=utf-8"));
app.MapGet("/ready", async (CancellationToken ct) =>
{
    try
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var check = new NpgsqlCommand("SELECT 1", db);
        if (Volatile.Read(ref initialized) && Sessions.NorthforkConfigured(app.Configuration) &&
            await check.ExecuteScalarAsync(ct) is 1)
            return Results.Ok(new { status = "ready", postgres = "connected" });
    }
    catch (Exception e)
    {
        log.LogWarning("Readiness failed: {ErrorType}", e.GetType().Name);
    }
    return Results.Json(new { status = "unavailable" }, statusCode: 503);
});
app.Run();

record LookupRequest(string MbrId);
record ManagerRequest(string CareManager);
sealed record RequiresSession(bool Operator);
sealed class Caller
{
    public string Tenant { get; set; } = null!;
}
