using System.Text.Json;
using Npgsql;
using static Rules;

public sealed partial class Store
{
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
            FROM members m LEFT JOIN LATERAL (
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
            "SELECT 1 FROM members WHERE tenant_id=$1 AND member_key=$2", tenant, key);
        if (await exists.ExecuteScalarAsync() is not 1) return false;
        var normalized = contact with
        {
            At = Utc(contact.At), Outcome = Normalize(contact.Outcome),
            Channel = Normalize(contact.Channel) is { Length: > 0 } c ? c : "unknown"
        };
        await Execute(db, "INSERT INTO contacts VALUES ($1,$2,$3,$4,$5,$6) ON CONFLICT DO NOTHING",
            tenant, key, normalized.At, normalized.Channel, normalized.Outcome, Hash(normalized));
        return true;
    }
}
