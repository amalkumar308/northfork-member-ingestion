using System.Text.Json;
using static Rules;

public record V2Event(Member Profile, DateTimeOffset RecordUpdatedAt, DateTimeOffset? ConsentUpdatedAt);

public static class QuillonV2
{
    record ContactInfo(string? PhonePrimary);
    record Risk(int? Tier);
    record Outreach(JsonElement At, string? Outcome);
    record Permission(string? Status, DateTimeOffset? UpdatedAt);
    record Consent(Permission? Outreach);
    record Enrollment(string? Status);
    record ExportRow(string MemberId, string? GivenName, string? FamilyName, string? Gender,
        int? BirthYear, string? LanguagePref, ContactInfo? Contact, string? AssignedCm,
        Risk? Risk, string[]? CareGaps, Outreach? LastOutreach, Consent? Consent,
        Enrollment? Enrollment, DateTimeOffset? RecordUpdatedAt);

    public static V2Event Adapt(JsonElement row) => Adapt(row, out _);

    public static V2Event Adapt(JsonElement row, out string? contactError)
    {
        var input = row.Deserialize<ExportRow>(Json);
        if (input == null || string.IsNullOrWhiteSpace(input.MemberId) || input.RecordUpdatedAt == null)
            throw new JsonException("Missing v2 identity or profile clock");
        var permission = input.Consent?.Outreach;
        var optOut = permission?.Status == null ? null : Normalize(permission.Status) switch
        {
            "active" => "no",
            "opted_out" => "yes",
            _ => "unknown"
        };
        contactError = null;
        DateTimeOffset? at = null;
        var outcome = input.LastOutreach?.Outcome;
        if (input.LastOutreach?.At is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } time)
        {
            if (time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var parsed))
                at = parsed.ToUniversalTime();
            else contactError = "invalid_timestamp";
        }
        if ((at == null) != string.IsNullOrWhiteSpace(outcome)) contactError ??= "incomplete_pair";
        var profile = new Member(input.MemberId, input.GivenName, input.FamilyName, input.Gender,
            input.BirthYear, input.LanguagePref, input.Contact?.PhonePrimary, input.AssignedCm,
            input.Risk?.Tier, input.CareGaps, contactError == null ? at : null,
            contactError == null ? outcome : null, optOut, input.Enrollment?.Status);
        return new(profile, input.RecordUpdatedAt.Value.ToUniversalTime(), permission?.UpdatedAt?.ToUniversalTime());
    }

    public static IEnumerable<(JsonElement Row, string Position)> ReadPages(string directory)
    {
        var count = Directory.GetFiles(directory, "members_v2_page_*.json").Length;
        if (count == 0) throw new InvalidDataException("Missing v2 export");
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        DateOnly? snapshot = null;
        for (var n = 1; n <= count; n++)
        {
            var name = $"members_v2_page_{n}.json";
            var path = Path.Combine(directory, name);
            if (!File.Exists(path)) throw new InvalidDataException("Incomplete v2 page sequence");
            var page = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
            if (page.ValueKind != JsonValueKind.Object ||
                !page.TryGetProperty("schema_version", out var version) ||
                version.ValueKind != JsonValueKind.String || !version.ValueEquals("2.0") ||
                !page.TryGetProperty("snapshot_date", out var date) || date.ValueKind != JsonValueKind.String ||
                !DateOnly.TryParseExact(date.GetString(), "yyyy-MM-dd", out var day) ||
                (snapshot != null && day != snapshot) ||
                !page.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                !page.TryGetProperty("next_cursor", out var next) ||
                (n == count ? next.ValueKind != JsonValueKind.Null :
                    next.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(next.GetString()) ||
                    !cursors.Add(next.GetString()!)))
                throw new InvalidDataException("Invalid v2 cursor manifest");
            snapshot = day;
            var index = 0;
            foreach (var row in data.EnumerateArray())
                yield return (row, $"V2/{name}:data[{index++}]");
        }
    }
}
