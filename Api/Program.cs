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
builder.Services.AddApiDocs();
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
            var enableV2 = app.Configuration.GetValue("Ingestion:EnableV2", true);
            var enableV1 = app.Configuration.GetValue("Ingestion:EnableV1", true);
            await store.Import("northfork", Path.Combine(AppContext.BaseDirectory, "Exports"),
                includeV2: enableV2, includeV1: enableV1);
            Volatile.Write(ref initialized, true);
            log.LogInformation("Import committed; v1 enabled: {V1Enabled}; v2 enabled: {V2Enabled}", enableV1, enableV2);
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
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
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

app.UseApiDocs();

static string Bearer(HttpRequest request)
{
    var header = request.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : "";
}

app.MapPost("/session", (HttpRequest request) =>
    sessions.Start(builder.Configuration, Bearer(request)) is { } token
        ? Results.Ok(new SessionResponse(token, 15)) : Results.Unauthorized())
    .WithTags("Session").WithSummary("Exchange a private member or operator key for a temporary token.")
    .Produces<SessionResponse>().Produces(401);

var ops = app.MapGroup("/ops").WithMetadata(new RequiresSession(true)).WithTags("Operator");
ops.MapGet("/dead-letters", async (Caller caller) => Results.Ok(await store.Pending(caller.Tenant)))
    .WithSummary("List pending ticket metadata without rejected payloads.").Produces<DeadLetter[]>();
ops.MapPost("/dead-letters/replay", async (Caller caller, Correction body) =>
    await store.Replay(caller.Tenant, body) switch
    {
        ReplayResult.Resolved => Results.NoContent(),
        ReplayResult.Missing => Results.NotFound(),
        ReplayResult.Unavailable => Results.Conflict(),
        _ => Results.UnprocessableEntity()
    }).WithSummary("Replay a corrected ticket (writes data).")
    .WithDescription("Use a local test database. Supply only the contact pair for contacts, or the complete corrected source row for members or claims. 404: missing or resolved; 409: unavailable original; 422: rejected correction.")
    .Produces(204).Produces(404).Produces(409).Produces(422);
ops.MapPost("/audit", async (Caller caller, LookupRequest body) =>
    string.IsNullOrWhiteSpace(body.MbrId) ? Results.BadRequest() :
        Results.Ok(await store.Audit(caller.Tenant, body.MbrId)))
    .WithSummary("Read up to 100 latest merge and contact audit entries for a member.").Produces<AuditEntry[]>();

var api = app.MapGroup("/api").WithMetadata(new RequiresSession(false)).WithTags("Member");
api.MapPost("/lookup", async (Caller caller, LookupRequest body) =>
{
    if (string.IsNullOrWhiteSpace(body.MbrId)) return Results.BadRequest();
    var rows = await store.Lookup(caller.Tenant, body.MbrId);
    return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows.Single());
}).WithSummary("Look up an exact ID, including closed and suppressed members.").Produces<Golden>().Produces(404);

api.MapPost("/search", async (Caller caller, ManagerRequest body) =>
    string.IsNullOrWhiteSpace(body.CareManager) ? Results.BadRequest() :
        Results.Ok(await store.Search(caller.Tenant, body.CareManager)))
    .WithSummary("Find all assignments by exact care manager, ignoring case and surrounding spaces.").Produces<Golden[]>();

api.MapPost("/worklist", async (Caller caller, ManagerRequest body) =>
    string.IsNullOrWhiteSpace(body.CareManager) ? Results.BadRequest() :
        Results.Ok(Rules.Worklist(await store.Search(caller.Tenant, body.CareManager))))
    .WithSummary("List eligible assignments by risk, gap count, oldest contact and ID.").Produces<Golden[]>();

api.MapPost("/outcomes", async (Caller caller, Contact body) =>
{
    if (string.IsNullOrWhiteSpace(body.MbrId) || body.At == default || body.At > DateTimeOffset.UtcNow ||
        Rules.Normalize(body.Outcome) is not ("reached" or "voicemail" or "no_answer" or "wrong_number") ||
        Rules.Normalize(body.Channel) is not ("" or "unknown" or "phone"))
        return Results.BadRequest();
    return await store.Record(caller.Tenant, body) ? Results.NoContent() : Results.NotFound();
}).WithSummary("Persist a contact outcome (writes data).")
    .WithDescription("Use a local test database. Supply an ISO timestamp with offset, not in the future. Repeating the same event returns 204 without another write.")
    .Produces(204).Produces(404);

app.MapGet("/", () => Results.Content("""
    <!doctype html><html lang="en"><meta charset="utf-8"><title>Northfork status</title>
    <main><h1>Northfork member service</h1><a href="/health">Health</a> &middot;
    <a href="/ready">Readiness</a> &middot; <a href="/swagger">Swagger API docs</a>
    <p>Member access requires authentication.</p></main></html>
    """, "text/html")).WithTags("Status").WithSummary("Open the service status page.").Produces<string>(200, "text/html");
app.MapGet("/health", () => Results.Ok(new StatusResponse("healthy")))
    .WithTags("Status").WithSummary("Check process liveness.").Produces<StatusResponse>();
app.MapGet("/metrics", () => Results.Text(store.Metrics.Render(), "text/plain; version=0.0.4; charset=utf-8"))
    .WithTags("Status").WithSummary("Read aggregate Prometheus counters.").Produces<string>(200, "text/plain");
app.MapGet("/ready", async (CancellationToken ct) =>
{
    try
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var check = new NpgsqlCommand("SELECT 1", db);
        if (Volatile.Read(ref initialized) && Sessions.NorthforkConfigured(app.Configuration) &&
            await check.ExecuteScalarAsync(ct) is 1)
            return Results.Ok(new ReadyResponse("ready", "connected"));
    }
    catch (Exception e)
    {
        log.LogWarning("Readiness failed: {ErrorType}", e.GetType().Name);
    }
    return Results.Json(new StatusResponse("unavailable"), statusCode: 503);
}).WithTags("Status").WithSummary("Check import completion, access configuration and PostgreSQL.")
    .Produces<ReadyResponse>().Produces<StatusResponse>(503);
app.Run();

record LookupRequest(string MbrId);
record ManagerRequest(string CareManager);
record SessionResponse(string Token, int IdleMinutes);
record StatusResponse(string Status);
record ReadyResponse(string Status, string Postgres);
sealed record RequiresSession(bool Operator);
sealed class Caller
{
    public string Tenant { get; set; } = null!;
}
