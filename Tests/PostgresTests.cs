using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Tests;

public sealed class TestDatabase : IAsyncLifetime
{
    readonly string schema = "test_" + Guid.NewGuid().ToString("N");
    readonly string server = Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? throw new InvalidOperationException("Set TEST_POSTGRES to a disposable PostgreSQL database; see README.");
    public string Connection => new NpgsqlConnectionStringBuilder(server) { SearchPath = schema, Pooling = false }.ToString();
    public Store Store => new(Connection, new SourceKeys());

    async Task Execute(string sql)
    {
        await using var db = new NpgsqlConnection(server);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, db);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task InitializeAsync() => Execute($"CREATE SCHEMA {schema}");
    public Task DisposeAsync() => Execute($"DROP SCHEMA {schema} CASCADE");

    public async Task<long[]> Counts(string tenant)
    {
        await using var db = new NpgsqlConnection(Connection);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT ARRAY[(SELECT count(*) FROM members WHERE tenant_id=$1),
                         (SELECT count(*) FROM member_events WHERE tenant_id=$1),
                         (SELECT count(*) FROM contacts WHERE tenant_id=$1),
                         (SELECT count(*) FROM claims WHERE tenant_id=$1),
                         (SELECT count(*) FROM quarantine WHERE tenant_id=$1)]
            """, db);
        cmd.Parameters.Add(new NpgsqlParameter { Value = tenant });
        return (long[])(await cmd.ExecuteScalarAsync())!;
    }
}

[Trait("Category", "Postgres")]
public class PostgresTests(TestDatabase db) : IClassFixture<TestDatabase>
{
    static readonly string Exports = Path.Combine(AppContext.BaseDirectory, "Exports");

    [Fact]
    public async Task MemberReplayCannotChangeIdentityOrRemoveOriginalExclusions()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            void Write(string name, object value) => File.WriteAllText(Path.Combine(dir.FullName, name),
                JsonSerializer.Serialize(value, Rules.Json));
            Write("metadata.json", new { api_version = "v1", pagination = new { page_size = 1 } });
            var bad = new { mbr_id = "repair", enrollment_status = "deceased", outreach_opt_out = "Y", risk_tier = "bad" };
            Write("members_page_1.json", new { page = 1, total_pages = 1, page_size = 1,
                snapshot_date = Rules.Snapshot, data = new[] { bad } });
            Write("recent_claims.json", new { data = Array.Empty<Claim>() });
            var store = db.Store;
            await store.Import("corrections", dir.FullName);
            var ticket = Assert.Single(await store.Pending("corrections"));
            var fixedRow = new { bad.mbr_id, bad.enrollment_status, bad.outreach_opt_out, risk_tier = 3 };
            Task<ReplayResult> Submit(object row) => store.Replay("corrections",
                new(ticket.Ticket, JsonSerializer.SerializeToElement(row, Rules.Json)));
            Assert.Equal(ReplayResult.Invalid, await Submit(fixedRow with { outreach_opt_out = "no" }));
            Assert.Equal(ReplayResult.Invalid, await Submit(fixedRow with { enrollment_status = "active" }));
            Assert.Equal(ReplayResult.Invalid, await Submit(fixedRow with { mbr_id = "different" }));
            Assert.Equal(ReplayResult.Resolved, await Submit(fixedRow));
            var result = Assert.Single(await db.Store.Lookup("corrections", bad.mbr_id));
            Assert.Contains("deceased", result.Reasons);
            Assert.Contains("opted_out", result.Reasons);
            Assert.Single(await db.Store.Audit("corrections", bad.mbr_id));
            Assert.Empty(await db.Store.Pending("corrections"));
        }
        finally
        {
            foreach (var file in dir.GetFiles("*.json")) file.Delete();
            dir.Delete();
        }
    }

    [Fact]
    public async Task AuditFailureRollsBackTheOutcome()
    {
        var store = db.Store;
        await store.Import("atomic", Exports);
        var page = JsonNode.Parse(File.ReadAllText(Path.Combine(Exports, "members_page_1.json")))!;
        var id = page["data"]![0]!["mbr_id"]!.GetValue<string>();
        await using var conn = new NpgsqlConnection(db.Connection);
        await conn.OpenAsync();
        await using var constraint = new NpgsqlCommand("""
            ALTER TABLE history ADD CONSTRAINT simulated_failure CHECK (tenant_id <> 'atomic' OR source <> 'api')
            """, conn);
        await constraint.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            store.Record("atomic", new Contact(id, DateTimeOffset.UtcNow, "voicemail")));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal(90, (await db.Counts("atomic"))[2]);
        Assert.DoesNotContain(await store.Audit("atomic", id), x => x.Source == "api");
    }

    [Fact]
    public async Task EqualTimeContactsConvergeAcrossSourcesAndRepairLegacyHashes()
    {
        var store = db.Store;
        var page = JsonNode.Parse(File.ReadAllText(Path.Combine(Exports, "members_page_1.json")))!;
        var row = page["data"]!.AsArray().First(x => x!["last_contact_at"] != null)!;
        var original = row.Deserialize<Member>(Rules.Json)!;
        var id = original.MbrId;
        var outcome = original.LastContactOutcome!;
        var alternate = outcome == "wrong_number" ? "reached" : "wrong_number";
        var at = original.LastContactAt!.Value;
        var duplicate = new Contact(id, at.ToOffset(TimeSpan.FromHours(2)), $" {outcome.ToUpperInvariant()} ", " UNKNOWN ");
        var other = new Contact(id, at, alternate);
        static string Digest(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("unknown:" + value)));
        var winner = new[] { outcome, alternate }.OrderBy(Digest, StringComparer.Ordinal).First();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var file in Directory.GetFiles(Exports, "*.json"))
                File.Copy(file, Path.Combine(dir.FullName, Path.GetFileName(file)));
            row["last_contact_at"] = null;
            row["last_contact_outcome"] = null;
            File.WriteAllText(Path.Combine(dir.FullName, "members_page_1.json"), page.ToJsonString());
            await store.Import("api_first", dir.FullName);
            await store.Record("api_first", duplicate);
            await store.Record("api_first", other);
            await store.Import("api_first", Exports);
            await store.Import("file_first", Exports);
            await store.Record("file_first", other);
            await store.Record("file_first", duplicate);

            async Task Check(string tenant)
            {
                var result = Assert.Single(await store.Lookup(tenant, id));
                Assert.Equal(winner, result.Profile.LastContactOutcome);
                Assert.Equal(91, (await db.Counts(tenant))[2]);
                await using var dbConn = new NpgsqlConnection(db.Connection);
                await dbConn.OpenAsync();
                await using var cmd = new NpgsqlCommand("""
                    SELECT outcome, fingerprint FROM contacts WHERE tenant_id=$1 AND event_time=$2
                    """, dbConn);
                cmd.Parameters.Add(new NpgsqlParameter { Value = tenant });
                cmd.Parameters.Add(new NpgsqlParameter { Value = at.UtcDateTime });
                await using var reader = await cmd.ExecuteReaderAsync();
                var count = 0;
                while (await reader.ReadAsync())
                {
                    Assert.Equal(Digest(reader.GetString(0)), reader.GetString(1));
                    count++;
                }
                Assert.Equal(2, count);
            }
            await Check("api_first");
            await Check("file_first");
            await using var dbConn = new NpgsqlConnection(db.Connection);
            await dbConn.OpenAsync();
            await using var legacy = new NpgsqlCommand("""
                UPDATE contacts SET fingerprint=CASE WHEN outcome=$1 THEN 'FFFF' ELSE '0000' END
                WHERE tenant_id='file_first' AND event_time=$2
                """, dbConn);
            legacy.Parameters.Add(new NpgsqlParameter { Value = winner });
            legacy.Parameters.Add(new NpgsqlParameter { Value = at.UtcDateTime });
            Assert.Equal(2, await legacy.ExecuteNonQueryAsync());
            await db.Store.Import("file_first", Exports);
            await Check("file_first");
        }
        finally
        {
            foreach (var file in dir.GetFiles("*.json")) file.Delete();
            dir.Delete();
        }
    }

    [Fact]
    public async Task MalformedContactTimeCannotEraseSafetyEvidenceOrReplaceAValidContact()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var file in Directory.GetFiles(Exports, "*.json"))
                File.Copy(file, Path.Combine(dir.FullName, Path.GetFileName(file)));
            var store = db.Store;
            await store.Import("malformed", dir.FullName);
            var path = Path.Combine(dir.FullName, "members_page_1.json");
            var page = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            var row = page["data"]!.AsArray().First(x => x!["last_contact_at"] != null &&
                x["enrollment_status"]!.GetValue<string>() == "active" &&
                x["outreach_opt_out"]!.GetValue<string>() is "N" or "no" or "0")!;
            var id = row["mbr_id"]!.GetValue<string>();
            var before = Assert.Single(await store.Lookup("malformed", id)).Profile;
            row["last_contact_at"] = "not-a-date";
            row["last_contact_outcome"] = "wrong_number";
            row["outreach_opt_out"] = "Y";
            row["enrollment_status"] = "deceased";
            await File.WriteAllTextAsync(path, page.ToJsonString());
            await store.Import("malformed", dir.FullName);
            await store.Import("malformed", dir.FullName);
            var after = Assert.Single(await store.Lookup("malformed", id));
            Assert.Contains("opted_out", after.Reasons);
            Assert.Contains("deceased", after.Reasons);
            Assert.Equal(before.LastContactAt, after.Profile.LastContactAt);
            Assert.Equal(before.LastContactOutcome, after.Profile.LastContactOutcome);
            Assert.Equal(new long[] { 112, 113, 90, 8, 1 }, await db.Counts("malformed"));
            File.Delete(path);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.Import("malformed", dir.FullName));
            var metrics = store.Metrics.Render();
            Assert.Contains("northfork_import_success_total 3\n", metrics);
            Assert.Contains("northfork_import_failure_total 1\n", metrics);
            Assert.Contains("northfork_import_rejected_rows_total 2\n", metrics);
            Assert.Contains("northfork_import_duplicate_rows_total 238\n", metrics);
        }
        finally
        {
            foreach (var file in dir.GetFiles("*.json")) file.Delete();
            dir.Delete();
        }
    }

    [Fact]
    public async Task ReplayAndConcurrentImportsKeepFixtureTotalsAndEligiblePopulation()
    {
        var store = db.Store;
        await Task.WhenAll(store.Import("one", Exports), store.Import("one", Exports, reverse: true));
        long[] expected = [112, 112, 90, 8, 0];
        Assert.Equal(expected, await db.Counts("one"));
        var managers = Directory.GetFiles(Exports, "members_page_*.json")
            .SelectMany(path => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path))
                .GetProperty("data").EnumerateArray().Select(x => x.GetProperty("care_manager").GetString()!))
            .Distinct().ToArray();
        var all = new List<Golden>();
        foreach (var manager in managers) all.AddRange(await store.Search("one", manager));
        Assert.Equal(112, all.Select(x => x.Profile.MbrId).Distinct().Count());
        Assert.Equal(51, Rules.Worklist(all).Count());
        Assert.Equal(4, all.Count(x => x.Reasons.Contains("no_open_gap")));
        var closed = all.First(x => x.Reasons.Contains("no_open_gap")).Profile;
        Assert.Single(await store.Lookup("one", closed.MbrId));
        Assert.Empty(await store.Lookup("empty", closed.MbrId));
        Assert.Empty(await store.Search("empty", managers[0]));
        var existing = all.First(x => x.Profile.LastContactAt != null).Profile;
        var replay = new Contact(existing.MbrId, existing.LastContactAt!.Value, existing.LastContactOutcome!.ToUpperInvariant());
        Assert.True(await store.Record("one", replay));
        Assert.False(await store.Record("empty", replay));
        Assert.Equal(expected, await db.Counts("one"));
    }

    [Fact]
    public async Task ReversedConflictsAndClaimBoundariesAreIndependentOfArrival()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            void Write(string file, object data) =>
                File.WriteAllText(Path.Combine(dir, file), JsonSerializer.Serialize(data, Rules.Json));
            Write("metadata.json", new { api_version = "v1", pagination = new { page_size = 2 } });
            var older = new Member("same", null, null, null, null, null, "2125550100",
                "old", 1, ["BCS-E"], DateTimeOffset.Parse("2026-11-01T00:00:00Z"), "no_answer", "yes", "deceased");
            var newer = older with { CareManager = "new", Phone = null, OpenGaps = ["EED", "BCS-E"],
                LastContactAt = older.LastContactAt!.Value.AddDays(1), LastContactOutcome = "reached",
                OutreachOptOut = "no", EnrollmentStatus = "active" };
            void Page(int page, params object[] data) => Write($"members_page_{page}.json",
                new { page, total_pages = 2, page_size = 2, snapshot_date = Rules.Snapshot, data });
            Page(1, older, new { invalid = true });
            Page(2, newer);
            Write("recent_claims.json", new { data = new[]
            {
                new Claim("same", "EED", Rules.Snapshot, Rules.AsOf),
                new Claim("same", "EED", Rules.AsOf.AddDays(1), Rules.AsOf.AddDays(1)),
                new Claim("same", "BCS-E", Rules.AsOf, Rules.AsOf),
                new Claim("same", "AWV", Rules.Snapshot.AddDays(1), Rules.AsOf)
            }});
            var store = db.Store;
            await store.Import("forward", dir);
            await store.Import("backward", dir, reverse: true);
            await store.Import("backward", dir);
            Assert.Equal(new long[] { 1, 2, 2, 3, 1 }, await db.Counts("backward"));
            var a = Assert.Single(await store.Lookup("forward", "same"));
            var b = Assert.Single(await store.Lookup("backward", "same"));
            Assert.Equal(Rules.Hash(a), Rules.Hash(b));
            Assert.Equal("new", a.Profile.CareManager);
            Assert.Equal(older.Phone, a.Profile.Phone);
            Assert.Equal("reached", a.Profile.LastContactOutcome);
            Assert.Equal(["EED"], a.Profile.OpenGaps!);
            Assert.Contains("conflicting_consent", a.Reasons);
            Assert.Contains("deceased", a.Reasons);
            var audit = await store.Audit("backward", "same");
            var merged = Assert.Single(audit, x => x.Decision == "merge_changed");
            Assert.Equal(2, merged.Details.GetProperty("candidates").GetInt32());
            Assert.Equal(Rules.Hash(newer), merged.Details.GetProperty("winner").GetString());
            Assert.Equal("BCS-E", merged.Details.GetProperty("matched_claims")[0].GetString());
            Assert.Equal(2, audit.Count(x => x.Decision == "contact_written"));
            Assert.Empty(await store.Search("forward", "old"));
            var write = new Contact("same", Rules.AsOf.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), "wrong_number");
            await Task.WhenAll(store.Record("forward", write), store.Record("forward", write));
            await db.Store.Import("forward", dir);
            Assert.Equal(new long[] { 1, 2, 3, 3, 1 }, await db.Counts("forward"));
            Assert.Contains("wrong_number", Assert.Single(await db.Store.Lookup("forward", "same")).Reasons);
            Assert.DoesNotContain("wrong_number", Assert.Single(await db.Store.Lookup("backward", "same")).Reasons);

            Page(1, newer, newer with
            {
                LastContactAt = newer.LastContactAt!.Value.AddDays(1), LastContactOutcome = null,
                CareManager = "reassigned", OutreachOptOut = "Y"
            });
            Page(2, newer);
            await store.Import("partial", dir);
            var partial = Assert.Single(await store.Lookup("partial", "same"));
            Assert.Equal("reassigned", partial.Profile.CareManager);
            Assert.Contains("opted_out", partial.Reasons);
            Assert.Equal(newer.LastContactAt, partial.Profile.LastContactAt);
            Assert.Equal(new long[] { 1, 2, 1, 3, 1 }, await db.Counts("partial"));
        }
        finally
        {
            foreach (var name in new[] { "metadata.json", "members_page_1.json", "members_page_2.json", "recent_claims.json" })
                File.Delete(Path.Combine(dir, name));
            Directory.Delete(dir);
        }
    }
}
