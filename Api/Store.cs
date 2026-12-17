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

    public async Task Import(string tenant, string directory, bool reverse = false, bool includeV2 = false,
        bool includeV1 = true)
    {
        try
        {
            var (duplicates, rejected, v2Rows) = await ImportBatch(tenant, directory, reverse, includeV2, includeV1);
            Metrics.Import(duplicates, rejected, v2Rows);
        }
        catch
        {
            Metrics.Failure();
            throw;
        }
    }

    async Task<(int Duplicates, int Rejected, int V2Rows)> ImportBatch(string tenant, string directory,
        bool reverse, bool includeV2, bool includeV1)
    {
        int duplicates = 0, rejected = 0;
        var changes = new HashSet<string>();
        async Task Process(NpgsqlConnection db, JsonElement row, string feed, string position)
        {
            var result = await InsertRow(db, tenant, row, feed, changes, "import", position);
            if (result == RowResult.Duplicate) duplicates++;
            if (result == RowResult.Rejected) rejected++;
        }

        JsonElement Read(string file) => JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllText(Path.Combine(directory, file)));
        if (!includeV1 && !includeV2) throw new InvalidDataException("No member feed enabled");
        var size = 0;
        JsonElement[] pages = [];
        if (includeV1)
        {
            var metadata = Read("metadata.json");
            size = metadata.GetProperty("pagination").GetProperty("page_size").GetInt32();
            if (metadata.GetProperty("api_version").GetString() != "v1" || size <= 0)
                throw new InvalidDataException("Unsupported metadata");
            pages = Directory.GetFiles(directory, "members_page_*.json").Select(Read).ToArray();
            if (pages.Length == 0) throw new InvalidDataException("Missing pages");
        }
        var v2 = includeV2 ? QuillonV2.ReadPages(Path.Combine(directory, "V2")).ToArray() : [];
        var seen = new HashSet<int>();
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        await Execute(db, "SELECT pg_advisory_xact_lock(702610)");
        using var schema = new StreamReader(typeof(Store).Assembly.GetManifestResourceStream("Api.Schema.sql")!);
        await Execute(db, await schema.ReadToEndAsync());
        if (reverse)
            foreach (var item in v2.Reverse()) await Process(db, item.Row, "members_v2", item.Position);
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
            var index = 0;
            foreach (var row in data.EnumerateArray())
                await Process(db, row, "members", $"members_page_{n}.json:data[{index++}]");
        }
        if (includeV1 || File.Exists(Path.Combine(directory, "recent_claims.json")))
        {
            var claimIndex = 0;
            foreach (var row in Read("recent_claims.json").GetProperty("data").EnumerateArray())
                await Process(db, row, "claims", $"recent_claims.json:data[{claimIndex++}]");
        }
        if (!reverse)
            foreach (var item in v2) await Process(db, item.Row, "members_v2", item.Position);
        await Project(db, tenant, changes, "import", includeV2);
        await tx.CommitAsync();
        return (duplicates, rejected, v2.Length);
    }

    async Task<RowResult> InsertRow(NpgsqlConnection db, string tenant, JsonElement row, string feed,
        HashSet<string> changes, string source, string position)
    {
        try
        {
            if (feed == "members_v2")
            {
                var evt = QuillonV2.Adapt(row, out var contactError);
                var profile = evt.Profile;
                var memberKey = Key(tenant, profile.MbrId);
                var added = await Execute(db, """
                    INSERT INTO member_events_v2 VALUES ($1,$2,$3,$4::jsonb) ON CONFLICT DO NOTHING
                    """, tenant, memberKey, Hash(evt), JsonSerializer.Serialize(evt, Json));
                if (added > 0) changes.Add(memberKey);
                if (contactError != null)
                {
                    await Reject(db, tenant, row, feed, contactError, position);
                    return RowResult.Rejected;
                }
                if (profile.LastContactAt is { } outreachAt)
                    await InsertContact(db, tenant, memberKey, new(profile.MbrId, outreachAt, profile.LastContactOutcome!),
                        source == "import" ? "import_v2" : source);
                return added == 0 ? RowResult.Duplicate : RowResult.Added;
            }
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
                await Reject(db, tenant, row, "contacts", invalidTime ? "invalid_timestamp" : "incomplete_pair", position);
                return RowResult.Rejected;
            }
            else if (m.LastContactAt is { } at)
                await InsertContact(db, tenant, key, new(m.MbrId, at, m.LastContactOutcome!), source);
            return inserted == 0 ? RowResult.Duplicate : RowResult.Added;
        }
        catch (JsonException)
        {
            await Reject(db, tenant, row, feed, "invalid_row", position);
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

    static async Task Project(NpgsqlConnection db, string tenant, HashSet<string> changes, string source,
        bool? includeV2 = null)
    {
        if (includeV2 == null)
        {
            await using var current = Command(db, "SELECT mode FROM active_versions WHERE tenant_id=$1", tenant);
            includeV2 = await current.ExecuteScalarAsync() is "overlap";
        }
        var events = new List<(string Key, ProfileEvent Row)>();
        await using (var cmd = Command(db, """
            SELECT member_key,fingerprint,payload,false FROM member_events WHERE tenant_id=$1
            UNION ALL
            SELECT member_key,fingerprint,payload,true FROM member_events_v2 WHERE tenant_id=$1
            """, tenant))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var fingerprint = reader.GetString(1);
                var payload = reader.GetString(2);
                if (reader.GetBoolean(3))
                {
                    var evt = JsonSerializer.Deserialize<V2Event>(payload, Json)!;
                    events.Add((reader.GetString(0), new(evt.Profile, fingerprint, evt.RecordUpdatedAt, evt.ConsentUpdatedAt)));
                }
                else events.Add((reader.GetString(0), new(JsonSerializer.Deserialize<Member>(payload, Json)!, fingerprint)));
            }
        var closed = new List<(string Key, string Code)>();
        await using (var cmd = Command(db, """
            SELECT member_key,code FROM claims WHERE tenant_id=$1 AND service_date > $2 AND service_date <= $3
            """, tenant, Snapshot, AsOf))
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync()) closed.Add((reader.GetString(0), reader.GetString(1)));
        var closures = closed.ToLookup(x => x.Key, x => x.Code);
        var hasV2 = events.Any(x => x.Row.IsV2);
        var rollback = hasV2 && !includeV2.Value;
        var mode = rollback ? "rollback" : hasV2 ? "overlap" : "v1";
        var projections = events.GroupBy(x => x.Key, x => x.Row).OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var ranked = Ranked(group);
                return (group.Key, Ranked: ranked, Golden: MergeRanked(ranked, closures[group.Key], rollback));
            }).ToArray();
        var generation = Hash(projections.Select(x => new { x.Key, x.Golden }));
        foreach (var (key, _, golden) in projections)
        {
            await Execute(db, """
                INSERT INTO golden_versions VALUES ($1,$2,$3,$4,$5::jsonb,$6) ON CONFLICT DO NOTHING
                """, tenant, generation, key, Normalize(golden.Profile.CareManager),
                JsonSerializer.Serialize(golden.Profile, Json), golden.Reasons);
        }
        var changed = await Activate(db, tenant, generation, projections.Length, mode);
        foreach (var (key, ranked, golden) in projections)
        {
            if (changed.Contains(key) || changes.Contains(key))
            {
                var selected = rollback ? ranked.FirstOrDefault(x => !x.IsV2) ?? ranked[0] : ranked[0];
                var latestConsent = ConsentHistory(ranked).FirstOrDefault();
                var details = new
                {
                    winner = selected.Fingerprint, selected.Profile.LastContactAt, candidates = ranked.Length,
                    version = selected.IsV2 ? "v2" : "v1", selected.RecordUpdatedAt, mode,
                    latestConsentAt = latestConsent?.ConsentUpdatedAt,
                    latestConsentEvidence = latestConsent?.Fingerprint,
                    golden.Reasons, golden.Profile.OpenGaps,
                    generation,
                    matchedClaims = (ranked.Where(x => !rollback || selected.IsV2 || !x.IsV2)
                        .Select(x => x.Profile.OpenGaps).FirstOrDefault(x => x != null) ?? [])
                        .Intersect(closures[key]).Where(x => x is "EED" or "BCS-E").Order(StringComparer.Ordinal)
                };
                await Execute(db, """
                    INSERT INTO history (tenant_id,member_key,source,decision,details)
                    VALUES ($1,$2,$3,$4,$5::jsonb)
                    """, tenant, key, source, changed.Contains(key) ? "merge_changed" : "merge_unchanged",
                    JsonSerializer.Serialize(details, Json));
            }
        }

        static async Task<HashSet<string>> Activate(NpgsqlConnection db, string tenant, string generation,
            int expected, string mode)
        {
            await using var size = Command(db, """
                SELECT count(*) FROM golden_versions WHERE tenant_id=$1 AND generation=$2
                """, tenant, generation);
            if ((long)(await size.ExecuteScalarAsync())! != expected)
                throw new InvalidDataException("Incomplete golden generation");
            await Execute(db, """
                INSERT INTO active_versions (tenant_id,generation,mode) VALUES ($1,$2,$3)
                ON CONFLICT (tenant_id) DO UPDATE SET generation=excluded.generation,mode=excluded.mode,
                    previous_generation=CASE WHEN active_versions.generation<>excluded.generation
                        THEN active_versions.generation ELSE active_versions.previous_generation END
                WHERE (active_versions.generation,active_versions.mode) IS DISTINCT FROM (excluded.generation,excluded.mode)
                """, tenant, generation, mode);
            // Existing Stage 2 processes read this compatibility table during a rolling deploy.
            await using var mirror = Command(db, """
                INSERT INTO members (tenant_id,member_key,manager,profile,reasons)
                SELECT tenant_id,member_key,manager,profile,reasons FROM golden_versions
                WHERE tenant_id=$1 AND generation=$2
                ON CONFLICT (tenant_id,member_key) DO UPDATE SET
                    manager=excluded.manager,profile=excluded.profile,reasons=excluded.reasons
                WHERE (members.manager,members.profile,members.reasons)
                    IS DISTINCT FROM (excluded.manager,excluded.profile,excluded.reasons)
                RETURNING member_key
                """, tenant, generation);
            var changed = new HashSet<string>();
            await using var reader = await mirror.ExecuteReaderAsync();
            while (await reader.ReadAsync()) changed.Add(reader.GetString(0));
            return changed;
        }
    }
}
