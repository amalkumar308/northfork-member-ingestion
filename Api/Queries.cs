using System.Text.Json;
using Npgsql;
using static Rules;

public record AuditEntry(DateTime RecordedAt, string Source, string Decision, JsonElement Details);

public sealed partial class Store
{
    public async Task<List<AuditEntry>> Audit(string tenant, string id)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var cmd = Command(db, """
            SELECT recorded_at,source,decision,details FROM history
            WHERE tenant_id=$1 AND member_key=$2 ORDER BY seq DESC LIMIT 100
            """, tenant, Key(tenant, id));
        await using var reader = await cmd.ExecuteReaderAsync();
        var entries = new List<AuditEntry>();
        while (await reader.ReadAsync())
            entries.Add(new(reader.GetDateTime(0), reader.GetString(1),
                reader.GetString(2), JsonSerializer.Deserialize<JsonElement>(reader.GetString(3))));
        return entries;
    }

    public Task<List<Golden>> Lookup(string tenant, string id) =>
        Read(tenant, "m.member_key=$2", Key(tenant, id));

    public Task<List<Golden>> Search(string tenant, string manager) =>
        Read(tenant, "m.manager=$2", Normalize(manager));

    async Task<List<Golden>> Read(string tenant, string predicate, string value)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var cmd = Command(db, $"""
            SELECT m.profile,m.reasons,c.event_time,c.outcome
            FROM active_versions a JOIN golden_versions m USING (tenant_id,generation)
            LEFT JOIN LATERAL (
                SELECT event_time,outcome FROM contacts
                WHERE tenant_id=m.tenant_id AND member_key=m.member_key
                ORDER BY event_time DESC,fingerprint LIMIT 1
            ) c ON true
            WHERE m.tenant_id=$1 AND {predicate} ORDER BY m.member_key
            """, tenant, value);
        await using var reader = await cmd.ExecuteReaderAsync();
        var results = new List<Golden>();
        while (await reader.ReadAsync())
        {
            var profile = JsonSerializer.Deserialize<Member>(reader.GetString(0), Json)!;
            var reasons = reader.GetFieldValue<string[]>(1);
            if (!reader.IsDBNull(2))
            {
                profile = profile with { LastContactAt = reader.GetDateTime(2), LastContactOutcome = reader.GetString(3) };
                if (profile.LastContactOutcome == "wrong_number") reasons = [.. reasons, "wrong_number"];
            }
            results.Add(new(profile, reasons));
        }
        return results;
    }

    public async Task<bool> Record(string tenant, Contact contact)
    {
        var key = Key(tenant, contact.MbrId);
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var exists = Command(db,
            """
            SELECT 1 FROM active_versions JOIN golden_versions USING (tenant_id,generation)
            WHERE tenant_id=$1 AND member_key=$2
            """, tenant, key);
        if (await exists.ExecuteScalarAsync() is not 1) return false;
        await InsertContact(db, tenant, key, contact, "api");
        return true;
    }
}
