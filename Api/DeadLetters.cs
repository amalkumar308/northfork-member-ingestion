using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using static Rules;

public record DeadLetter(Guid Ticket, string Feed, string Reason, string? SourcePosition, DateTime FirstSeen,
    int Attempts, DateTime? LastAttempt, bool CanReplay);
public record Correction(Guid Ticket, JsonElement Corrected);
public enum ReplayResult { Resolved, Missing, Invalid, Unavailable }

public sealed partial class Store
{
    static Task<int> Reject(NpgsqlConnection db, string tenant, JsonElement row, string feed, string reason, string position) =>
        Execute(db, """
            INSERT INTO quarantine (tenant_id,feed,fingerprint,reason,original,source_position)
            VALUES ($1,$2,$3,$4,$5,$6)
            ON CONFLICT (tenant_id,feed,fingerprint) DO UPDATE
            SET original=excluded.original, source_position=excluded.source_position
            WHERE quarantine.original IS NULL AND quarantine.resolved_at IS NULL
            """, tenant, feed, Hash(row), reason, row.GetRawText(), position);

    public async Task<List<DeadLetter>> Pending(string tenant)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var cmd = Command(db, """
            SELECT ticket,feed,reason,source_position,first_seen,attempts,last_attempt,original IS NOT NULL
            FROM quarantine WHERE tenant_id=$1 AND resolved_at IS NULL ORDER BY first_seen,ticket
            """, tenant);
        await using var reader = await cmd.ExecuteReaderAsync();
        var results = new List<DeadLetter>();
        while (await reader.ReadAsync())
            results.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetDateTime(4), reader.GetInt32(5), reader.IsDBNull(6) ? null : reader.GetDateTime(6),
                reader.GetBoolean(7)));
        return results;
    }

    static JsonElement? Prepare(string feed, JsonElement original, JsonElement corrected)
    {
        if (corrected.ValueKind != JsonValueKind.Object) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in corrected.EnumerateObject())
            if (!names.Add(property.Name) || property.Name.Equals("tenant_id", StringComparison.OrdinalIgnoreCase))
                return null;

        if (feed == "contacts")
        {
            // Only repair the contact pair. The operator cannot redirect the event or edit consent.
            if (corrected.EnumerateObject().Any(p => p.Name is not ("last_contact_at" or "last_contact_outcome")) ||
                !corrected.TryGetProperty("last_contact_at", out var at) || at.ValueKind != JsonValueKind.String ||
                !corrected.TryGetProperty("last_contact_outcome", out var outcome) ||
                outcome.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(outcome.GetString()))
                return null;
            var repaired = JsonObject.Create(original)!;
            repaired["last_contact_at"] = at.GetString();
            repaired["last_contact_outcome"] = outcome.GetString();
            return JsonSerializer.SerializeToElement(repaired);
        }

        if (original.ValueKind == JsonValueKind.Object)
        {
            var fields = feed == "members_v2" ? new[] { "member_id", "consent", "enrollment" } :
                new[] { "mbr_id", "outreach_opt_out", "enrollment_status" };
            foreach (var field in fields)
            {
                var identity = field is "member_id" or "mbr_id";
                if (feed == "claims" && field != "mbr_id") continue;
                if (!original.TryGetProperty(field, out var known) || known.ValueKind == JsonValueKind.Null)
                {
                    if (!identity && corrected.TryGetProperty(field, out var added) &&
                        added.ValueKind != JsonValueKind.Null) return null;
                    continue;
                }
                if (identity && (known.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(known.GetString()))) continue;
                if (!corrected.TryGetProperty(field, out var replacement) || !JsonElement.DeepEquals(known, replacement))
                    return null;
            }
        }
        return corrected;
    }

    public async Task<ReplayResult> Replay(string tenant, Correction request)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        await Execute(db, "SELECT pg_advisory_xact_lock(702610)");
        string feed;
        JsonElement original;
        await using (var cmd = Command(db, """
            SELECT feed,original FROM quarantine
            WHERE tenant_id=$1 AND ticket=$2 AND resolved_at IS NULL FOR UPDATE
            """, tenant, request.Ticket))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync()) return ReplayResult.Missing;
            if (reader.IsDBNull(1)) return ReplayResult.Unavailable;
            feed = reader.GetString(0);
            original = JsonSerializer.Deserialize<JsonElement>(reader.GetString(1));
        }

        await Execute(db, """
            UPDATE quarantine SET attempts=attempts+1, last_attempt=clock_timestamp()
            WHERE tenant_id=$1 AND ticket=$2
            """, tenant, request.Ticket);
        // Keep the attempt, but discard any partial event or secondary ticket on validation failure.
        await tx.SaveAsync("repair");
        var changes = new HashSet<string>();
        var row = Prepare(feed, original, request.Corrected);
        var result = row == null ? RowResult.Rejected :
            await InsertRow(db, tenant, row.Value, feed == "contacts" ? "members" : feed, changes, "replay", "replay");
        if (result is RowResult.Rejected or RowResult.OutsideWindow)
        {
            await tx.RollbackAsync("repair");
            await tx.CommitAsync();
            return ReplayResult.Invalid;
        }
        await Project(db, tenant, changes, "replay");
        await Execute(db, """
            UPDATE quarantine SET resolved_at=clock_timestamp() WHERE tenant_id=$1 AND ticket=$2
            """, tenant, request.Ticket);
        await tx.CommitAsync();
        return ReplayResult.Resolved;
    }
}
