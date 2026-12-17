using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace Tests;

public class V2Tests
{
    static readonly string Exports = Path.Combine(AppContext.BaseDirectory, "Exports");
    static readonly string V2 = Path.Combine(Exports, "V2");

    [Fact]
    public void V2ProfilePrecedesV1AndUsesItsOwnClockWithFieldFallback()
    {
        var baseline = new Member("demo", "original", null, null, null, "en", "2125550100", "legacy", 1,
            ["EED"], DateTimeOffset.Parse("2026-12-16T00:00:00Z"), "reached", "N", "active");
        var legacy = new ProfileEvent(baseline, Rules.Hash(baseline));
        var first = new ProfileEvent(baseline with
        {
            CareManager = "updated",
            RiskTier = 2,
            LastContactAt = null,
            Phone = null,
            OutreachOptOut = null
        }, "b",
            DateTimeOffset.Parse("2026-12-10T09:30:00Z"), DateTimeOffset.Parse("2026-12-16T00:00:00Z"));
        var newer = first with
        {
            RecordUpdatedAt = first.RecordUpdatedAt!.Value.AddHours(1),
            ConsentUpdatedAt = first.ConsentUpdatedAt!.Value.AddYears(-1),
            Fingerprint = "c",
            Profile = first.Profile with { CareManager = null, RiskTier = 4, OpenGaps = null }
        };
        var result = Rules.MergeRanked(Rules.Ranked([legacy, newer, first]), []);
        Assert.Equal("updated", result.Profile.CareManager);
        Assert.Equal(4, result.Profile.RiskTier);
        Assert.Equal(baseline.Phone, result.Profile.Phone);
        Assert.Equal(["EED"], result.Profile.OpenGaps!);
        Assert.Equal("no", result.Profile.OutreachOptOut);
        Assert.Empty(result.Reasons);
        var tied = newer with { Fingerprint = "a", Profile = newer.Profile with { RiskTier = 3, OpenGaps = [] } };
        var closed = Rules.MergeRanked(Rules.Ranked([newer, legacy, tied]), []);
        Assert.Equal(3, closed.Profile.RiskTier);
        Assert.Contains("no_open_gap", closed.Reasons);
    }

    [Theory]
    [InlineData("Y", "active", "active", "active", "opted_out")]
    [InlineData("N", "opted_out", "active", "active", "opted_out")]
    [InlineData("N", "active", "deceased", "active", "deceased")]
    [InlineData("N", "active", "active", "deceased", "deceased")]
    [InlineData("N", "invalid", "active", "active", "unknown_consent")]
    public void EitherFeedCanBlockOutreach(string oldConsent, string consent, string oldStatus,
        string status, string reason)
    {
        var row = JsonSerializer.SerializeToElement(new
        {
            member_id = "demo",
            record_updated_at = "2026-12-15T00:00:00Z",
            enrollment = new { status },
            consent = new { outreach = new { status = consent, updated_at = "2024-01-01T00:00:00Z" } },
            last_outreach = new { at = "broken", outcome = "reached" }
        });
        var evt = QuillonV2.Adapt(row, out var error);
        Assert.Equal("invalid_timestamp", error);
        var v2 = new ProfileEvent(evt.Profile, Rules.Hash(evt), evt.RecordUpdatedAt, evt.ConsentUpdatedAt);
        var v1 = new ProfileEvent(evt.Profile with
        {
            OutreachOptOut = oldConsent,
            EnrollmentStatus = oldStatus,
            OpenGaps = ["EED"],
            Phone = "2125550100"
        }, "legacy");
        var later = v2 with
        {
            Profile = evt.Profile with { OutreachOptOut = "no", EnrollmentStatus = "active" },
            RecordUpdatedAt = evt.RecordUpdatedAt.AddDays(1),
            ConsentUpdatedAt = evt.RecordUpdatedAt
        };
        var result = Rules.MergeRanked(Rules.Ranked([later, v1, v2]), []);
        Assert.Contains(reason, result.Reasons);
        Assert.Empty(Rules.Worklist([result]));
        var rollback = Rules.MergeRanked(Rules.Ranked([later, v1, v2]), [], rollback: true);
        Assert.Contains(reason, rollback.Reasons);
        Assert.Empty(Rules.Worklist([rollback]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrNullConsentNeedsPriorEvidence(bool explicitNull)
    {
        var row = new JsonObject { ["member_id"] = "demo", ["record_updated_at"] = "2026-12-15T00:00:00Z" };
        if (explicitNull) row["consent"] = null;
        var evt = QuillonV2.Adapt(JsonSerializer.SerializeToElement(row));
        var v2 = new ProfileEvent(evt.Profile, Rules.Hash(evt), evt.RecordUpdatedAt);
        Assert.Contains("unknown_consent", Rules.MergeRanked([v2], []).Reasons);
        var v1 = new ProfileEvent(evt.Profile with { OutreachOptOut = "N" }, "legacy");
        Assert.DoesNotContain("unknown_consent", Rules.MergeRanked([v2, v1], []).Reasons);
    }

    [Fact]
    public void SuppliedRowsMapToExistingContractWithIndependentClocks()
    {
        var rows = QuillonV2.ReadPages(V2).ToArray();
        Assert.Equal(6, rows.Length);
        var events = rows.Select(x => QuillonV2.Adapt(x.Row)).ToArray();
        Assert.Equal(6, events.Select(x => x.Profile.MbrId).Distinct().Count());
        var existing = Directory.GetFiles(Exports, "members_page_*.json")
            .SelectMany(path => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path))
                .GetProperty("data").EnumerateArray().Select(x => x.GetProperty("mbr_id").GetString()))
            .ToHashSet();
        Assert.Equal(4, events.Count(x => existing.Contains(x.Profile.MbrId)));
        Assert.Equal(3, events.Count(x => x.Profile.LastContactAt != null));
        Assert.Single(events, x => x.Profile.OutreachOptOut == "yes");
        Assert.Single(events, x => x.Profile.EnrollmentStatus == "deceased");
        foreach (var (row, _) in rows)
        {
            var mapped = QuillonV2.Adapt(row);
            var profile = mapped.Profile;
            Assert.True(profile.FirstName == row.GetProperty("given_name").GetString());
            Assert.True(profile.LastName == row.GetProperty("family_name").GetString());
            Assert.True(profile.Phone == row.GetProperty("contact").GetProperty("phone_primary").GetString());
            Assert.True(profile.CareManager == row.GetProperty("assigned_cm").GetString());
            Assert.Equal(row.GetProperty("risk").GetProperty("tier").GetInt32(), profile.RiskTier);
            Assert.Equal(row.GetProperty("record_updated_at").GetDateTimeOffset(), mapped.RecordUpdatedAt);
            Assert.Equal(row.GetProperty("consent").GetProperty("outreach").GetProperty("updated_at").GetDateTimeOffset(),
                mapped.ConsentUpdatedAt);
            Assert.Equal(row.GetProperty("last_outreach").GetProperty("at").Deserialize<DateTimeOffset?>(),
                profile.LastContactAt);
        }

    }
}

[Trait("Category", "Postgres")]
public class CutoverTests(TestDatabase db) : IClassFixture<TestDatabase>
{
    static readonly string Exports = Path.Combine(AppContext.BaseDirectory, "Exports");
    static readonly V2Event[] Incoming = QuillonV2.ReadPages(Path.Combine(Exports, "V2"))
        .Select(x => QuillonV2.Adapt(x.Row)).ToArray();

    [Fact]
    public async Task RetiredV1NeedsNoFilesAndNeverDropsAbsentMembersOrPriorClaims()
    {
        var dir = Directory.CreateTempSubdirectory();
        var page = Path.Combine(dir.CreateSubdirectory("V2").FullName, "members_v2_page_1.json");
        try
        {
            File.Copy(Path.Combine(Exports, "V2", "members_v2_page_1.json"), page);
            await db.Store.Import("retired", Exports);
            await db.Store.Import("retired", dir.FullName, includeV2: true, includeV1: false);
            await db.Store.Import("retired", dir.FullName, includeV2: true, includeV1: false);
            Assert.Equal(new long[] { 114, 112, 93, 8, 0 }, await db.Counts("retired"));
            await db.Store.Import("fresh", dir.FullName, includeV2: true, includeV1: false);
            Assert.Equal(new long[] { 6, 0, 3, 0, 0 }, await db.Counts("fresh"));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                db.Store.Import("retired", dir.FullName, includeV2: false, includeV1: false));
        }
        finally
        {
            File.Delete(page);
            Directory.Delete(Path.Combine(dir.FullName, "V2"));
            dir.Delete();
        }
    }

    [Fact]
    public async Task PartialUpdatesReorderEligiblePeersThenMoveAssignmentAndResistLateReplay()
    {
        var dir = Directory.CreateTempSubdirectory();
        var subdir = dir.CreateSubdirectory("V2");
        try
        {
            void Write(string name, object data) => File.WriteAllText(Path.Combine(dir.FullName, name),
                JsonSerializer.Serialize(data, Rules.Json));
            Write("metadata.json", new { api_version = "v1", pagination = new { page_size = 3 } });
            Member Eligible(string id, string manager, int risk) => new(id, null, null, null, null, "en",
                "2125550100", manager, risk, ["EED"], null, null, "N", "active");
            Write("members_page_1.json", new
            {
                page = 1, total_pages = 1, page_size = 3, snapshot_date = Rules.Snapshot,
                data = new[] { Eligible("moving", "A", 1), Eligible("peer", "A", 3), Eligible("other", "B", 2) }
            });
            Write("recent_claims.json", new { data = Array.Empty<Claim>() });
            var store = db.Store;
            async Task<string[]> List(string manager) =>
                Rules.Worklist(await store.Search("move", manager)).Select(x => x.Profile.MbrId).ToArray();
            await store.Import("move", dir.FullName);
            Assert.Equal(new[] { "peer", "moving" }, await List("A"));
            var earlier = new
            {
                member_id = "moving", assigned_cm = "A", risk = new { tier = 4 },
                record_updated_at = "2026-12-10T09:30:00Z",
                consent = new { outreach = new { status = "active", updated_at = "2026-12-15T00:00:00Z" } },
                last_outreach = new { at = "2026-12-14T00:00:00Z", outcome = "voicemail" }
            };
            var later = earlier with
            {
                assigned_cm = "B", record_updated_at = "2026-12-16T00:00:00Z",
                consent = new { outreach = new { status = "active", updated_at = "2026-01-01T00:00:00Z" } },
                last_outreach = new { at = "2026-12-11T00:00:00Z", outcome = "wrong_number" }
            };
            async Task Apply(object row, string? cursor = null)
            {
                Write(Path.Combine("V2", "members_v2_page_1.json"), new
                {
                    schema_version = "2.0", snapshot_date = Rules.AsOf, next_cursor = cursor, data = new[] { row }
                });
                await store.Import("move", dir.FullName, includeV2: true);
            }
            await Apply(earlier);
            Assert.Equal(new[] { "moving", "peer" }, await List("A"));
            await Apply(later);
            Assert.Equal(new[] { "peer" }, await List("A"));
            Assert.Equal(new[] { "moving", "other" }, await List("B"));
            await Apply(earlier);
            Assert.Equal(new[] { "moving", "other" }, await List("B"));
            var latest = Assert.Single(await store.Lookup("move", "moving"));
            Assert.Equal("voicemail", latest.Profile.LastContactOutcome);
            var audit = (await store.Audit("move", "moving")).First(x => x.Decision == "merge_changed");
            Assert.Equal(DateTimeOffset.Parse(earlier.consent.outreach.updated_at),
                audit.Details.GetProperty("latest_consent_at").GetDateTimeOffset());
            await Assert.ThrowsAsync<InvalidDataException>(() => Apply(earlier, "missing-page"));
            Assert.Equal(new[] { "moving", "other" }, await List("B"));
            await db.Store.Import("move", dir.FullName, includeV2: false);
            Assert.Equal(new[] { "peer", "moving" }, await List("A"));
            Assert.Equal(new[] { "other" }, await List("B"));
            await Apply(earlier);
            Assert.Equal(new[] { "moving", "other" }, await List("B"));
        }
        finally
        {
            foreach (var file in subdir.GetFiles("*.json")) file.Delete();
            subdir.Delete();
            foreach (var file in dir.GetFiles("*.json")) file.Delete();
            dir.Delete();
        }
    }

    [Fact]
    public async Task PopulatedCutoverPreservesWritesClaimsAndHistoryWhileReprojectingAssignments()
    {
        var store = db.Store;
        await store.Import("upgrade", Exports);
        var previous = new Dictionary<string, Golden>();
        foreach (var incoming in Incoming)
        {
            var id = incoming.Profile.MbrId;
            if ((await store.Lookup("upgrade", id)).SingleOrDefault() is { } row) previous.Add(id, row);
        }
        Assert.Equal(4, previous.Count);
        var writeId = Incoming.First(x => previous.ContainsKey(x.Profile.MbrId) && x.Profile.LastContactAt == null).Profile.MbrId;
        var write = new Contact(writeId, DateTimeOffset.Parse("2026-12-17T22:15:00Z"), "voicemail", "phone");
        Assert.True(await store.Record("upgrade", write));
        await store.Import("upgrade", Exports, includeV2: true);
        Assert.Equal(new long[] { 114, 112, 94, 8, 0 }, await db.Counts("upgrade"));
        var before = Rules.Hash(await store.Audit("upgrade", writeId));
        await db.Store.Import("upgrade", Exports, reverse: true, includeV2: true);
        Assert.Equal(before, Rules.Hash(await store.Audit("upgrade", writeId)));
        Assert.Equal(new long[] { 114, 112, 94, 8, 0 }, await db.Counts("upgrade"));
        foreach (var update in Incoming)
        {
            var profile = update.Profile;
            var id = profile.MbrId;
            var actual = Assert.Single(await store.Lookup("upgrade", id));
            Assert.True(profile.CareManager == actual.Profile.CareManager);
            Assert.Equal(profile.RiskTier, actual.Profile.RiskTier);
            Assert.Equal(profile.OpenGaps!.Order(StringComparer.Ordinal), actual.Profile.OpenGaps!);
            var old = previous.GetValueOrDefault(id)?.Profile;
            if (old != null && old.CareManager != profile.CareManager)
                Assert.DoesNotContain(await store.Search("upgrade", old.CareManager!), x => x.Profile.MbrId == id);
            var expectedAt = id == writeId ? write.At : new[] { old?.LastContactAt, profile.LastContactAt }.Max();
            Assert.Equal(expectedAt, actual.Profile.LastContactAt);
            if (profile.OutreachOptOut == "yes") Assert.Contains("opted_out", actual.Reasons);
            if (profile.EnrollmentStatus == "deceased") Assert.Contains("deceased", actual.Reasons);
            Assert.Empty(await store.Lookup("unrelated", id));
        }
        Assert.Equal("voicemail", Assert.Single(await store.Lookup("upgrade", writeId)).Profile.LastContactOutcome);
        Assert.Single(await store.Audit("upgrade", writeId), x => x.Source == "api");

        var mixed = new Dictionary<string, Golden>();
        foreach (var id in Incoming.Select(x => x.Profile.MbrId))
            mixed.Add(id, Assert.Single(await store.Lookup("upgrade", id)));
        await db.Store.Import("upgrade", Exports, includeV2: false);
        await db.Store.Import("upgrade", Exports, includeV2: false);
        foreach (var (id, current) in mixed)
        {
            var restored = Assert.Single(await db.Store.Lookup("upgrade", id));
            Assert.Equal(current.Profile.LastContactAt, restored.Profile.LastContactAt);
            Assert.Equal(current.Profile.LastContactOutcome, restored.Profile.LastContactOutcome);
            Assert.All(current.Reasons, r => Assert.Contains(r, restored.Reasons));
            if (previous.TryGetValue(id, out var prior))
            {
                Assert.True(prior.Profile.CareManager == restored.Profile.CareManager);
                Assert.Equal(prior.Profile.RiskTier, restored.Profile.RiskTier);
                Assert.Equal(prior.Profile.OpenGaps, restored.Profile.OpenGaps);
            }
            else
            {
                Assert.Contains("v2_only_rollback", restored.Reasons);
                var assigned = await db.Store.Search("upgrade", current.Profile.CareManager!);
                Assert.Contains(assigned, x => x.Profile.MbrId == id);
                Assert.DoesNotContain(Rules.Worklist(assigned), x => x.Profile.MbrId == id);
            }
        }
        await db.Store.Import("upgrade", Exports, includeV2: true);
        foreach (var (id, current) in mixed)
            Assert.Equal(Rules.Hash(current), Rules.Hash(Assert.Single(await db.Store.Lookup("upgrade", id))));
        Assert.Equal(new long[] { 114, 112, 94, 8, 0 }, await db.Counts("upgrade"));
        await using var dbConn = new NpgsqlConnection(db.Connection);
        await dbConn.OpenAsync();
        await using var sizes = new NpgsqlCommand("""
            SELECT count(*) FROM golden_versions WHERE tenant_id='upgrade' GROUP BY generation ORDER BY count(*)
            """, dbConn);
        await using var reader = await sizes.ExecuteReaderAsync();
        var counts = new List<long>();
        while (await reader.ReadAsync()) counts.Add(reader.GetInt64(0));
        Assert.Equal(new long[] { 112, 114, 114 }, counts);
    }

    [Fact]
    public async Task OppositeFeedOrdersConvergeAndUncommittedCutoverIsInvisible()
    {
        var store = db.Store;
        await store.Import("normal", Exports);
        await using var reader = new NpgsqlConnection(db.Connection);
        await reader.OpenAsync();
        await using var tx = await reader.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM members WHERE tenant_id='normal'", reader);
        Assert.Equal(112L, await count.ExecuteScalarAsync());
        await store.Import("normal", Exports, includeV2: true).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(112L, await count.ExecuteScalarAsync());
        await tx.CommitAsync();
        Assert.Equal(114L, await count.ExecuteScalarAsync());
        await store.Import("reverse", Exports, reverse: true, includeV2: true);
        var all = new List<Golden>();
        var managers = Directory.GetFiles(Exports, "members_page_*.json")
            .SelectMany(path => JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path))
                .GetProperty("data").EnumerateArray().Select(x => x.GetProperty("care_manager").GetString()!))
            .Concat(Incoming.Select(x => x.Profile.CareManager!)).Distinct();
        foreach (var manager in managers)
        {
            var forward = await store.Search("normal", manager);
            var reverse = await store.Search("reverse", manager);
            Assert.Equal(Rules.Hash(forward), Rules.Hash(reverse));
            Assert.Equal(Rules.Hash(Rules.Worklist(forward)), Rules.Hash(Rules.Worklist(reverse)));
            all.AddRange(forward);
        }
        Assert.Equal(114, all.Select(x => x.Profile.MbrId).Distinct().Count());
        Assert.Equal(4, all.Count(x => x.Reasons.Contains("no_open_gap")));
        Assert.Equal(51, Rules.Worklist(all).Count());
        Assert.Equal(new long[] { 114, 112, 93, 8, 0 }, await db.Counts("reverse"));
    }
}

public class CursorTests
{
    static readonly string V2 = Path.Combine(AppContext.BaseDirectory, "Exports", "V2");
    [Fact]
    public void CursorChainRequiresOneTerminalNullAndNoCycles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var page = JsonNode.Parse(File.ReadAllText(Path.Combine(V2, "members_v2_page_1.json")))!;
            void Write(int number, string? next)
            {
                page["next_cursor"] = next;
                File.WriteAllText(Path.Combine(dir.FullName, $"members_v2_page_{number}.json"), page.ToJsonString());
            }
            Write(1, "a");
            Assert.Throws<InvalidDataException>(() => QuillonV2.ReadPages(dir.FullName).ToList());
            Write(2, "a");
            Write(3, null);
            Assert.Throws<InvalidDataException>(() => QuillonV2.ReadPages(dir.FullName).ToList());
            Write(2, "b");
            Assert.Equal(18, QuillonV2.ReadPages(dir.FullName).Count());
            Write(1, null);
            Assert.Throws<InvalidDataException>(() => QuillonV2.ReadPages(dir.FullName).ToList());
        }
        finally
        {
            foreach (var file in dir.GetFiles("*.json")) file.Delete();
            dir.Delete();
        }
    }
}
