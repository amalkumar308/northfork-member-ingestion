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
        start.Environment["ConnectionStrings__Postgres"] = db.Connection;
        start.Environment["AccessKeys__northfork"] = key;
        start.Environment["AccessKeys__other"] = otherKey;
        start.Environment["OperatorKeys__northfork"] = operatorKey;
        start.Environment["OperatorKeys__other"] = otherOperator;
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
            Assert.Equal(1, merge.Details.GetProperty("candidates").GetInt32());
            Assert.DoesNotContain(entries, e => e.Source == "migration");
            client.DefaultRequestHeaders.Authorization = null;
            var metrics = await client.GetStringAsync("/metrics");
            Assert.Contains("northfork_import_success_total 1\n", metrics);
            Assert.Contains("northfork_import_duplicate_rows_total 120\n", metrics);
            Assert.Matches(@"northfork_http_requests_total [1-9]\d*", metrics);
            Assert.Matches(@"northfork_http_request_duration_seconds_total [0-9.]+", metrics);
            Assert.All(metrics.Split('\n', StringSplitOptions.RemoveEmptyEntries), line =>
                Assert.Matches(@"^(# TYPE northfork_[a-z_]+ counter|northfork_[a-z_]+ [0-9.E+-]+)$", line));
        });
        Assert.Equal(91, (await db.Counts("northfork"))[2]);
        Assert.Contains("/api/outcomes", logs);
        foreach (var field in new[] { id, name, manager.care_manager, key, token, operatorKey, "wrong_number", "open_gaps" })
            Assert.False(logs.Contains(field, StringComparison.Ordinal));
    }
}
