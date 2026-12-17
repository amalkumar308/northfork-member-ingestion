using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using static Rules;

public sealed partial class Store(string connection, ICrosswalk crosswalk)
{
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
                await InsertRow(db, tenant, row, "members");
        }
        foreach (var row in Read("recent_claims.json").GetProperty("data").EnumerateArray())
            await InsertRow(db, tenant, row, "claims");
        await Project(db, tenant);
        await tx.CommitAsync();
    }

    async Task InsertRow(NpgsqlConnection db, string tenant, JsonElement row, string feed)
    {
        try
        {
            if (feed == "claims")
            {
                var claim = row.Deserialize<Claim>(Json);
                if (claim == null || string.IsNullOrWhiteSpace(claim.MbrId) ||
                    string.IsNullOrWhiteSpace(claim.Code) || claim.ServiceDate == default ||
                    claim.ReceivedDate < claim.ServiceDate) throw new JsonException();
                if (claim.ReceivedDate <= AsOf)
                    await Execute(db, "INSERT INTO claims VALUES ($1,$2,$3,$4) ON CONFLICT DO NOTHING",
                        tenant, Key(tenant, claim.MbrId), claim.Code, claim.ServiceDate);
                return;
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
            await Execute(db, "INSERT INTO member_events VALUES ($1,$2,$3,$4::jsonb) ON CONFLICT DO NOTHING",
                tenant, key, fingerprint, JsonSerializer.Serialize(m, Json));
            // A broken contact pair must not discard a valid opt-out or enrollment update.
            if (invalidTime || (m.LastContactAt == null) != string.IsNullOrWhiteSpace(m.LastContactOutcome))
                await Execute(db, """
                    INSERT INTO quarantine VALUES ($1,'contacts',$2,$3) ON CONFLICT DO NOTHING
                    """, tenant, Hash(row), invalidTime ? "invalid_timestamp" : "incomplete_pair");
            else if (m.LastContactAt is { } at)
                await InsertContact(db, tenant, key, new(m.MbrId, at, m.LastContactOutcome!), fingerprint);
        }
        catch (JsonException)
        {
            await Execute(db, "INSERT INTO quarantine VALUES ($1,$2,$3,'invalid_row') ON CONFLICT DO NOTHING",
                tenant, feed, Hash(row));
        }
    }

    static Task<int> InsertContact(NpgsqlConnection db, string tenant, string key, Contact contact, string hash)
        => Execute(db, """
            INSERT INTO contacts VALUES ($1,$2,$3,$4,$5,$6)
            ON CONFLICT (tenant_id,member_key,event_time,channel,outcome)
            DO UPDATE SET fingerprint=excluded.fingerprint WHERE excluded.fingerprint < contacts.fingerprint
            """, tenant, key, Utc(contact.At), Normalize(contact.Channel) is { Length: > 0 } c ? c : "unknown",
            Normalize(contact.Outcome), hash);

    static async Task Project(NpgsqlConnection db, string tenant)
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
            var golden = Merge(group, closures[group.Key]);
            await Execute(db, """
                INSERT INTO members VALUES ($1,$2,$3,$4::jsonb,$5)
                ON CONFLICT (tenant_id,member_key) DO UPDATE SET
                    manager=excluded.manager, profile=excluded.profile, reasons=excluded.reasons
                WHERE (members.manager,members.profile,members.reasons)
                    IS DISTINCT FROM (excluded.manager,excluded.profile,excluded.reasons)
                """, tenant, group.Key, Normalize(golden.Profile.CareManager),
                JsonSerializer.Serialize(golden.Profile, Json), golden.Reasons);
        }
    }
}
