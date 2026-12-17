using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using static Rules;

public sealed partial class Store(string connection, ICrosswalk crosswalk)
{
    public Metrics Metrics { get; } = new();
    string Key(string tenant, string id) => crosswalk.Resolve(tenant, "quillon", id);

    static NpgsqlCommand Command(NpgsqlConnection db, string sql, params object[] values)
    {
        var cmd = new NpgsqlCommand(sql, db);
        foreach (var value in values) cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        return cmd;
    }

    static async Task<int> Execute(NpgsqlConnection db, string sql, params object[] values)
    {
        await using var cmd = Command(db, sql, values);
        return await cmd.ExecuteNonQueryAsync();
    }

    public async Task Import(string tenant, string directory, bool reverse = false)
    {
        try
        {
            var (duplicates, rejected) = await ImportBatch(tenant, directory, reverse);
            Metrics.Import(duplicates, rejected);
        }
        catch
        {
            Metrics.Failure();
            throw;
        }
    }

    async Task<(int Duplicates, int Rejected)> ImportBatch(string tenant, string directory, bool reverse)
    {
        int duplicates = 0, rejected = 0;
        var changes = new HashSet<string>();
        async Task Process(NpgsqlConnection db, JsonElement row, string feed)
        {
            var result = await InsertRow(db, tenant, row, feed, changes, "import");
            if (result == RowResult.Duplicate) duplicates++;
            if (result == RowResult.Rejected) rejected++;
        }

        JsonElement Read(string file) => JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllText(Path.Combine(directory, file)));
        var metadata = Read("metadata.json");
        var size = metadata.GetProperty("pagination").GetProperty("page_size").GetInt32();
        if (metadata.GetProperty("api_version").GetString() != "v1" || size <= 0)
            throw new InvalidDataException("Unsupported metadata");
        var pages = Directory.GetFiles(directory, "members_page_*.json").Select(Read).ToArray();
        if (pages.Length == 0) throw new InvalidDataException("Missing pages");
        var seen = new HashSet<int>();
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        await Execute(db, "SELECT pg_advisory_xact_lock(702610)");
        using var schema = new StreamReader(typeof(Store).Assembly.GetManifestResourceStream("Api.Schema.sql")!);
        await Execute(db, await schema.ReadToEndAsync());
        foreach (var page in reverse ? pages.Reverse() : pages)
        {
            var n = page.GetProperty("page").GetInt32();
            var data = page.GetProperty("data");
            if (n < 1 || n > pages.Length || !seen.Add(n) ||
                page.GetProperty("total_pages").GetInt32() != pages.Length ||
                page.GetProperty("page_size").GetInt32() != size ||
                page.GetProperty("snapshot_date").Deserialize<DateOnly>() != Snapshot ||
                data.GetArrayLength() > size || (n < pages.Length && data.GetArrayLength() != size))
                throw new InvalidDataException("Invalid page manifest");
            foreach (var row in data.EnumerateArray())
                await Process(db, row, "members");
        }
        foreach (var row in Read("recent_claims.json").GetProperty("data").EnumerateArray())
            await Process(db, row, "claims");
        await Project(db, tenant, changes, "import");
        await tx.CommitAsync();
        return (duplicates, rejected);
    }

    async Task<RowResult> InsertRow(NpgsqlConnection db, string tenant, JsonElement row, string feed,
        HashSet<string> changes, string source)
    {
        try
        {
            if (feed == "claims")
            {
                var claim = row.Deserialize<Claim>(Json);
                if (claim == null || string.IsNullOrWhiteSpace(claim.MbrId) ||
                    string.IsNullOrWhiteSpace(claim.Code) || claim.ServiceDate == default ||
                    claim.ReceivedDate < claim.ServiceDate) throw new JsonException();
                if (claim.ReceivedDate > AsOf) return RowResult.OutsideWindow;
                var claimKey = Key(tenant, claim.MbrId);
                var count = await Execute(db, "INSERT INTO claims VALUES ($1,$2,$3,$4) ON CONFLICT DO NOTHING",
                    tenant, claimKey, claim.Code, claim.ServiceDate);
                if (count > 0) changes.Add(claimKey);
                return count == 0 ? RowResult.Duplicate : RowResult.Added;
            }
            var invalidTime = row.ValueKind == JsonValueKind.Object &&
                row.TryGetProperty("last_contact_at", out var time) && time.ValueKind != JsonValueKind.Null &&
                (time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out _));
            Member? m;
            if (invalidTime)
            {
                var undated = JsonObject.Create(row)!;
                undated.Remove("last_contact_at");
                undated.Remove("last_contact_outcome");
                m = undated.Deserialize<Member>(Json);
            }
            else m = row.Deserialize<Member>(Json);
            if (m == null || string.IsNullOrWhiteSpace(m.MbrId)) throw new JsonException();
            var key = Key(tenant, m.MbrId);
            var fingerprint = Hash(m);
            var inserted = await Execute(db, "INSERT INTO member_events VALUES ($1,$2,$3,$4::jsonb) ON CONFLICT DO NOTHING",
                tenant, key, fingerprint, JsonSerializer.Serialize(m, Json));
            if (inserted > 0) changes.Add(key);
            // A broken contact pair must not discard a valid opt-out or enrollment update.
            if (invalidTime || (m.LastContactAt == null) != string.IsNullOrWhiteSpace(m.LastContactOutcome))
            {
                await Execute(db, """
                    INSERT INTO quarantine VALUES ($1,'contacts',$2,$3) ON CONFLICT DO NOTHING
                    """, tenant, Hash(row), invalidTime ? "invalid_timestamp" : "incomplete_pair");
                return RowResult.Rejected;
            }
            else if (m.LastContactAt is { } at)
                await InsertContact(db, tenant, key, new(m.MbrId, at, m.LastContactOutcome!), source);
            return inserted == 0 ? RowResult.Duplicate : RowResult.Added;
        }
        catch (JsonException)
        {
            await Execute(db, "INSERT INTO quarantine VALUES ($1,$2,$3,'invalid_row') ON CONFLICT DO NOTHING",
                tenant, feed, Hash(row));
            return RowResult.Rejected;
        }
    }

    static Task<int> InsertContact(NpgsqlConnection db, string tenant, string key, Contact contact, string source)
        => Execute(db, """
            WITH added AS (
                INSERT INTO contacts VALUES ($1,$2,$3,$4,$5,contact_fingerprint($4,$5))
                ON CONFLICT DO NOTHING RETURNING *
            )
            INSERT INTO history (tenant_id,member_key,source,decision,details)
            SELECT tenant_id,member_key,$6,'contact_written',
                jsonb_build_object('at',event_time,'channel',channel,'outcome',outcome)
            FROM added
            """, tenant, key, Utc(contact.At), Normalize(contact.Channel) is { Length: > 0 } c ? c : "unknown",
            Normalize(contact.Outcome), source);

    static async Task Project(NpgsqlConnection db, string tenant, HashSet<string> changes, string source)
    {
        var events = new List<(string Key, Member Row)>();
        await using (var cmd = Command(db, "SELECT member_key,payload FROM member_events WHERE tenant_id=$1", tenant))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                events.Add((reader.GetString(0), JsonSerializer.Deserialize<Member>(reader.GetString(1), Json)!));
        var closed = new List<(string Key, string Code)>();
        await using (var cmd = Command(db, """
            SELECT member_key,code FROM claims WHERE tenant_id=$1 AND service_date > $2 AND service_date <= $3
            """, tenant, Snapshot, AsOf))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync()) closed.Add((reader.GetString(0), reader.GetString(1)));
        var closures = closed.ToLookup(x => x.Key, x => x.Code);
        foreach (var group in events.GroupBy(x => x.Key, x => x.Row))
        {
            var ranked = Ranked(group);
            var golden = MergeRanked(ranked, closures[group.Key]);
            var changed = await Execute(db, """
                INSERT INTO members VALUES ($1,$2,$3,$4::jsonb,$5)
                ON CONFLICT (tenant_id,member_key) DO UPDATE SET
                    manager=excluded.manager, profile=excluded.profile, reasons=excluded.reasons
                WHERE (members.manager,members.profile,members.reasons)
                    IS DISTINCT FROM (excluded.manager,excluded.profile,excluded.reasons)
                """, tenant, group.Key, Normalize(golden.Profile.CareManager),
                JsonSerializer.Serialize(golden.Profile, Json), golden.Reasons);
            if (changed > 0 || changes.Contains(group.Key))
            {
                var details = new
                {
                    winner = Hash(ranked[0]), ranked[0].LastContactAt, candidates = ranked.Length,
                    golden.Reasons, golden.Profile.OpenGaps,
                    matchedClaims = (ranked.Select(x => x.OpenGaps).FirstOrDefault(x => x != null) ?? [])
                        .Intersect(closures[group.Key]).Where(x => x is "EED" or "BCS-E").Order(StringComparer.Ordinal)
                };
                await Execute(db, """
                    INSERT INTO history (tenant_id,member_key,source,decision,details)
                    VALUES ($1,$2,$3,$4,$5::jsonb)
                    """, tenant, group.Key, source, changed > 0 ? "merge_changed" : "merge_unchanged",
                    JsonSerializer.Serialize(details, Json));
            }
        }
    }
}
