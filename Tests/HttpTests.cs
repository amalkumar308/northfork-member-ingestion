using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace Tests;

[Trait("Category", "Postgres")]
public class HttpTests(TestDatabase db) : IClassFixture<TestDatabase>
{
    readonly string key = Guid.NewGuid().ToString("N");
    readonly string otherKey = Guid.NewGuid().ToString("N");
    readonly string operatorKey = Guid.NewGuid().ToString("N");
    readonly string otherOperator = Guid.NewGuid().ToString("N");
    readonly string repairOperator = Guid.NewGuid().ToString("N");

    async Task<string> RunServer(Func<HttpClient, Task> check, string? invalidKeyCase = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var start = new ProcessStartInfo("dotnet", "Api.dll")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var name in start.Environment.Keys.Where(name =>
            name.StartsWith("AccessKeys__", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("OperatorKeys__", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["ConnectionStrings__Postgres"] = db.Connection;
        start.Environment["Ingestion__EnableV2"] = "true";
        start.Environment["Ingestion__EnableV1"] = "true";
        start.Environment["AccessKeys__northfork"] = key;
        start.Environment["AccessKeys__other"] = otherKey;
        start.Environment["OperatorKeys__northfork"] = operatorKey;
        start.Environment["OperatorKeys__other"] = otherOperator;
        start.Environment["OperatorKeys__repairs"] = repairOperator;
        if (invalidKeyCase == "missing") start.Environment.Remove("AccessKeys__northfork");
        if (invalidKeyCase == "short") start.Environment["AccessKeys__northfork"] = key[..31];
        if (invalidKeyCase == "duplicate") start.Environment["AccessKeys__duplicate"] = key;
        start.Environment["PORT"] = port.ToString();
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!process.HasExited)
            {
                try
                {
                    using var ready = await client.GetAsync(invalidKeyCase == null ? "/ready" : "/health", timeout.Token);
                    if (ready.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
                {
                    // Kestrel is not listening yet.
                }
                await Task.Delay(100, timeout.Token);
            }
            Assert.False(process.HasExited);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
            await check(client);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
        }
        return await stdout + await stderr;
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("short")]
    [InlineData("duplicate")]
    public async Task ReadinessRequiresUsableNorthforkKeyAfterImport(string scenario)
    {
        var logs = await RunServer(async client =>
        {
            await Login(client, otherKey);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                using var search = await client.PostAsJsonAsync("/api/search", new { care_manager = "test" }, timeout.Token);
                if (search.StatusCode == HttpStatusCode.OK) break;
                Assert.Equal(HttpStatusCode.ServiceUnavailable, search.StatusCode);
                await Task.Delay(100, timeout.Token);
            }
            client.DefaultRequestHeaders.Authorization = null;
            using var ready = await client.GetAsync("/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            Assert.Equal("{\"status\":\"unavailable\"}", await ready.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                scenario == "short" ? key[..31] : key);
            using var denied = await client.PostAsync("/session", null);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }, scenario);
        Assert.False(logs.Contains(key[..31], StringComparison.Ordinal));
    }

    static async Task<string> Login(HttpClient client, string key)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.PostAsync("/session", null);
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return token;
    }

    [Fact]
    public async Task SwaggerDocumentsWireContractsAndEnforcesEachCredentialBoundary()
    {
        await RunServer(async client =>
        {
            Assert.Contains("href=\"/swagger\"", await client.GetStringAsync("/"));
            using var ui = await client.GetAsync("/swagger");
            ui.EnsureSuccessStatusCode();
            Assert.True(ui.Headers.CacheControl?.NoStore);
            Assert.Contains("default-src 'self'", ui.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Contains("swagger-ui-bundle.js", await ui.Content.ReadAsStringAsync());
            var config = await client.GetStringAsync("/swagger/index.js");
            Assert.Contains("\"persistAuthorization\":false", config);
            Assert.Contains("\"validatorUrl\":\"none\"", config);
            Assert.Contains("/swagger/v1/swagger.json", config);

            var spec = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");
            Assert.False(spec.GetRawText().Contains(key) || spec.GetRawText().Contains(operatorKey));
            var paths = spec.GetProperty("paths");
            var components = spec.GetProperty("components");
            var schemas = components.GetProperty("schemas");
            Assert.Equal(12, paths.EnumerateObject().Count());
            foreach (var path in paths.EnumerateObject())
            {
                var operation = path.Value.EnumerateObject().Single().Value;
                var expected = path.Name switch
                {
                    "/session" => "AccessKey",
                    "/api/lookup" or "/api/search" or "/api/worklist" or "/api/outcomes" => "MemberToken",
                    "/ops/audit" or "/ops/dead-letters" or "/ops/dead-letters/replay" => "OperatorToken",
                    "/" or "/health" or "/ready" or "/metrics" => null,
                    _ => throw new InvalidOperationException("Unexpected OpenAPI path")
                };
                if (expected == null)
                {
                    Assert.False(operation.TryGetProperty("security", out _));
                    continue;
                }
                var scheme = operation.GetProperty("security").EnumerateArray().Single().EnumerateObject().Single().Name;
                Assert.Equal(expected, scheme);
                Assert.Equal("bearer", components.GetProperty("securitySchemes").GetProperty(scheme).GetProperty("scheme").GetString());
                Assert.True(operation.GetProperty("responses").TryGetProperty("401", out _));
                using var denied = path.Name == "/ops/dead-letters" ? await client.GetAsync(path.Name) :
                    await client.PostAsJsonAsync(path.Name, new { });
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            }

            var lookup = paths.GetProperty("/api/lookup").GetProperty("post");
            Assert.Equal("#/components/schemas/Golden", lookup.GetProperty("responses").GetProperty("200")
                .GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());
            Assert.True(schemas.GetProperty("Member").GetProperty("properties").TryGetProperty("last_contact_at", out _));
            Assert.True(schemas.GetProperty("SessionResponse").GetProperty("properties").TryGetProperty("idle_minutes", out _));
            var example = schemas.GetProperty("ManagerRequest").GetProperty("example");
            await Login(client, key);
            using var search = await client.PostAsJsonAsync("/api/search", example);
            Assert.Equal(HttpStatusCode.OK, search.StatusCode);
            using var wrongRole = await client.GetAsync("/ops/dead-letters");
            Assert.Equal(HttpStatusCode.Unauthorized, wrongRole.StatusCode);
            await Login(client, operatorKey);
            using var tickets = await client.GetAsync("/ops/dead-letters");
            Assert.Equal(HttpStatusCode.OK, tickets.StatusCode);
            using var wrongToken = await client.PostAsJsonAsync("/api/search", example);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
        });
    }

    [Fact]
    public async Task OperatorReplayIsTenantBoundAtomicAndDoesNotReopenOnStartup()
    {
        var dir = Directory.CreateTempSubdirectory();
        const string id = "synthetic-repair-test";
        try
        {
            void Write(string file, object value) => File.WriteAllText(Path.Combine(dir.FullName, file),
                JsonSerializer.Serialize(value, Rules.Json));
            Write("metadata.json", new { api_version = "v1", pagination = new { page_size = 2 } });
            var row = new
            {
                mbr_id = id, enrollment_status = "deceased", outreach_opt_out = "Y",
                last_contact_at = "invalid-date", last_contact_outcome = "no_answer",
                care_manager = "synthetic-team", open_gaps = new[] { "EED" }
            };
            Write("members_page_1.json", new { page = 1, total_pages = 1, page_size = 2,
                snapshot_date = Rules.Snapshot, data = new[] { row } });
            Write("recent_claims.json", new { data = new[] { new { mbr_id = id, code = "EED", service_date = "bad" } } });
            await db.Store.Import("repairs", dir.FullName);
            var logs = await RunServer(async client =>
            {
                const string endpoint = "/ops/dead-letters";
                const string replay = endpoint + "/replay";
                async Task<DeadLetter[]> Pending() =>
                    (await client.GetFromJsonAsync<DeadLetter[]>(endpoint, Rules.Json))!;
                async Task<HttpStatusCode> Submit(Guid ticket, object corrected)
                {
                    using var response = await client.PostAsJsonAsync(replay, new { ticket, corrected }, Rules.Json);
                    return response.StatusCode;
                }
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(endpoint)).StatusCode);
                await Login(client, key);
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(endpoint)).StatusCode);
                await Login(client, repairOperator);
                var pending = await Pending();
                Assert.Equal(2, pending.Length);
                var ticket = Assert.Single(pending, t => t.Feed == "contacts");
                Assert.Equal("invalid_timestamp", ticket.Reason);
                Assert.Equal("members_page_1.json:data[0]", ticket.SourcePosition);
                Assert.Equal(1, ticket.Attempts);
                var corrected = new { last_contact_at = "2026-12-11T12:00:00Z", last_contact_outcome = "no_answer" };
                await Login(client, otherOperator);
                Assert.Empty(await Pending());
                Assert.Equal(HttpStatusCode.NotFound, await Submit(ticket.Ticket, corrected));
                await Login(client, repairOperator);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, await Submit(ticket.Ticket, new { tenant_id = "other" }));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, await Submit(ticket.Ticket,
                    corrected with { last_contact_at = "still-invalid" }));
                var retry = Assert.Single(await Pending(), t => t.Feed == "contacts");
                Assert.Equal(3, retry.Attempts);
                Assert.NotNull(retry.LastAttempt);
                Assert.Equal(new long[] { 1, 1, 0, 0, 2 }, await db.Counts("repairs"));
                var results = await Task.WhenAll(Submit(ticket.Ticket, corrected), Submit(ticket.Ticket, corrected));
                Assert.Contains(HttpStatusCode.NoContent, results);
                Assert.Contains(HttpStatusCode.NotFound, results);
                var claim = Assert.Single(await Pending());
                var fixedClaim = new Claim(id, "EED", Rules.AsOf, Rules.AsOf);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, await Submit(claim.Ticket, fixedClaim with { MbrId = "other" }));
                Assert.Equal(HttpStatusCode.NoContent, await Submit(claim.Ticket, fixedClaim));
                Assert.Empty(await Pending());
            });
            Assert.False(logs.Contains(id) || logs.Contains("invalid-date") || logs.Contains(repairOperator));
            await db.Store.Import("repairs", dir.FullName);
            Assert.Empty(await db.Store.Pending("repairs"));
            var member = Assert.Single(await db.Store.Lookup("repairs", id));
            Assert.Contains("opted_out", member.Reasons);
            Assert.Contains("deceased", member.Reasons);
            Assert.Contains("no_open_gap", member.Reasons);
            Assert.Equal("no_answer", member.Profile.LastContactOutcome);
            var history = await db.Store.Audit("repairs", id);
            Assert.Single(history, x => x.Decision == "contact_written" && x.Source == "replay");
            Assert.Single(history, x => x.Decision == "merge_changed" && x.Source == "replay");
            Assert.Single(history, x => x.Decision == "merge_unchanged" && x.Source == "replay");
            Assert.Equal(new long[] { 1, 2, 1, 1, 2 }, await db.Counts("repairs"));
        }
        finally
        {
            foreach (var file in dir.GetFiles("*.json")) file.Delete();
            dir.Delete();
        }
    }

    [Fact]
    public async Task TenantBoundaryPrivacyAndOutcomeSurviveProcessRestart()
    {
        var page = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Exports", "members_page_1.json")));
        var manager = new { care_manager = page.GetProperty("data")[0].GetProperty("care_manager").GetString()! };
        string token = "", id = "", name = "";
        var at = DateTimeOffset.UtcNow.AddSeconds(-1);
        var logs = await RunServer(async client =>
        {
            using var denied = await client.PostAsJsonAsync("/api/search", manager);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            token = await Login(client, key);
            using var list = await client.PostAsJsonAsync("/api/worklist", manager);
            var rows = await list.Content.ReadFromJsonAsync<Golden[]>(Rules.Json);
            Assert.NotEmpty(rows!);
            Assert.All(rows!, row => Assert.Empty(row.Reasons));
            var profile = rows![0].Profile;
            id = profile.MbrId;
            name = profile.LastName!;
            var write = new Contact(id, at, "wrong_number", "phone");
            using var invalid = await client.PostAsJsonAsync("/api/lookup", new { mbr_id = id, tenant_id = "other" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            await Login(client, otherKey);
            client.DefaultRequestHeaders.Add("X-Tenant-Id", "northfork");
            using var hidden = await client.PostAsJsonAsync("/api/lookup", new { mbr_id = id });
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            foreach (var path in new[] { "/api/search", "/api/worklist" })
            {
                using var empty = await client.PostAsJsonAsync(path, manager);
                Assert.Empty((await empty.Content.ReadFromJsonAsync<JsonElement[]>())!);
            }
            using var blocked = await client.PostAsJsonAsync("/api/outcomes", write, Rules.Json);
            Assert.Equal(HttpStatusCode.NotFound, blocked.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            for (var i = 0; i < 2; i++)
            {
                using var saved = await client.PostAsJsonAsync("/api/outcomes", write, Rules.Json);
                Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
            }
        });
        logs += await RunServer(async client =>
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var expired = await client.PostAsJsonAsync("/api/search", manager);
            Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
            await Login(client, key);
            using var result = await client.PostAsJsonAsync("/api/lookup", new { mbr_id = id });
            Assert.True(result.Headers.CacheControl?.NoStore);
            var member = (await result.Content.ReadFromJsonAsync<Golden>(Rules.Json))!;
            Assert.Equal(Rules.Utc(at), member.Profile.LastContactAt);
            Assert.Contains("wrong_number", member.Reasons);
            using var list = await client.PostAsJsonAsync("/api/worklist", manager);
            Assert.DoesNotContain((await list.Content.ReadFromJsonAsync<Golden[]>(Rules.Json))!, x => x.Profile.MbrId == id);
            using var restricted = await client.PostAsJsonAsync("/ops/audit", new { mbr_id = id });
            Assert.Equal(HttpStatusCode.Unauthorized, restricted.StatusCode);
            await Login(client, otherOperator);
            using var hidden = await client.PostAsJsonAsync("/ops/audit", new { mbr_id = id });
            Assert.Empty((await hidden.Content.ReadFromJsonAsync<AuditEntry[]>(Rules.Json))!);
            await Login(client, operatorKey);
            using var history = await client.PostAsJsonAsync("/ops/audit", new { mbr_id = id });
            var entries = (await history.Content.ReadFromJsonAsync<AuditEntry[]>(Rules.Json))!;
            var written = Assert.Single(entries, e => e.Source == "api");
            Assert.Equal("contact_written", written.Decision);
            Assert.Equal("wrong_number", written.Details.GetProperty("outcome").GetString());
            Assert.Equal(Rules.Utc(at), written.Details.GetProperty("at").GetDateTimeOffset());
            var merge = Assert.Single(entries, e => e.Decision == "merge_changed");
            Assert.Equal("import", merge.Source);
            Assert.InRange(merge.Details.GetProperty("candidates").GetInt32(), 1, 2);
            Assert.DoesNotContain(entries, e => e.Source == "migration");
            client.DefaultRequestHeaders.Authorization = null;
            var metrics = await client.GetStringAsync("/metrics");
            Assert.Contains("northfork_import_success_total 1\n", metrics);
            Assert.Contains("northfork_import_duplicate_rows_total 126\n", metrics);
            Assert.Contains("northfork_import_v2_rows_total 6\n", metrics);
            Assert.Matches(@"northfork_http_requests_total [1-9]\d*", metrics);
            Assert.Matches(@"northfork_http_request_duration_seconds_total [0-9.]+", metrics);
            Assert.All(metrics.Split('\n', StringSplitOptions.RemoveEmptyEntries), line =>
                Assert.Matches(@"^(# TYPE northfork_[a-z0-9_]+ counter|northfork_[a-z0-9_]+ [0-9.E+-]+)$", line));
        });
        Assert.Equal(94, (await db.Counts("northfork"))[2]);
        Assert.Contains("/api/outcomes", logs);
        foreach (var field in new[] { id, name, manager.care_manager, key, token, operatorKey, "wrong_number", "open_gaps" })
            Assert.False(logs.Contains(field, StringComparison.Ordinal));
    }
}
