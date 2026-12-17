using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

public interface ICrosswalk
{
    string Resolve(string tenant, string source, string id);
}

public sealed class SourceKeys : ICrosswalk
{
    // Tenant is the other half of every database key; no cross-source matches yet.
    public string Resolve(string tenant, string source, string id) => $"{source}:{id}";
}

public record Member(string MbrId, string? FirstName, string? LastName, string? Sex,
    int? BirthYear, string? PreferredLanguage, string? Phone, string? CareManager,
    int? RiskTier, string[]? OpenGaps, DateTimeOffset? LastContactAt, string? LastContactOutcome,
    string? OutreachOptOut, string? EnrollmentStatus);
public record Claim(string MbrId, string Code, DateOnly ServiceDate, DateOnly ReceivedDate);
public record Contact(string MbrId, DateTimeOffset At, string Outcome, string? Channel = null);
public record Golden(Member Profile, string[] Reasons);

public static class Rules
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static readonly DateOnly Snapshot = new(2026, 12, 10);
    public static readonly DateOnly AsOf = new(2026, 12, 16);
    public static string Hash<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    public static string Normalize(string? s) => s?.Trim().ToLowerInvariant() ?? "";
    public static DateTimeOffset Utc(DateTimeOffset time) =>
        new(time.UtcTicks - time.UtcTicks % 10, TimeSpan.Zero); // PostgreSQL stores microseconds.

    public static IEnumerable<Golden> Worklist(IEnumerable<Golden> matches) =>
        matches.Where(x => x.Reasons.Length == 0)
            .OrderByDescending(x => x.Profile.RiskTier)
            .ThenByDescending(x => x.Profile.OpenGaps!.Length)
            .ThenBy(x => x.Profile.LastContactAt)
            .ThenBy(x => x.Profile.MbrId, StringComparer.Ordinal);

    static bool? OptOut(string? raw) => Normalize(raw) switch
    {
        "y" or "yes" or "true" or "1" => true,
        "n" or "no" or "false" or "0" => false,
        _ => null
    };

    public static Member[] Ranked(IEnumerable<Member> events) =>
        events.OrderByDescending(x => x.LastContactAt).ThenBy(x => Hash(x), StringComparer.Ordinal).ToArray();

    public static Golden Merge(IEnumerable<Member> events, IEnumerable<string> closed) =>
        MergeRanked(Ranked(events), closed);

    public static Golden MergeRanked(Member[] rows, IEnumerable<string> closed)
    {
        var consent = rows.Select(x => OptOut(x.OutreachOptOut)).ToHashSet();
        var deceased = rows.Any(x => Normalize(x.EnrollmentStatus) == "deceased");
        var reasons = new List<string>();
        if (deceased) reasons.Add("deceased");
        if (consent.Contains(true)) reasons.Add("opted_out");
        if (consent.Contains(null)) reasons.Add("unknown_consent");
        if (consent.Contains(true) && consent.Contains(false)) reasons.Add("conflicting_consent");

        string? First(Func<Member, string?> field) => rows.Select(field).FirstOrDefault(x => x != null);
        var status = deceased ? "deceased" : Normalize(First(x => x.EnrollmentStatus));
        if (!deceased && status != "active") reasons.Add("not_active");
        var phone = First(x => x.Phone);
        var digits = Regex.Replace(phone ?? "", @"[ ().-]", "");
        if (!Regex.IsMatch(digits, @"\A[2-9][0-9]{2}[2-9][0-9]{6}\z") || digits.Distinct().Count() == 1)
            reasons.Add("invalid_phone");
        var gaps = (rows.Select(x => x.OpenGaps).FirstOrDefault(x => x != null) ?? [])
            .Where(g => g is "BCS-E" or "EED").Except(closed).Order(StringComparer.Ordinal).ToArray();
        if (gaps.Length == 0) reasons.Add("no_open_gap");
        return new(rows[0] with
        {
            FirstName = First(x => x.FirstName), LastName = First(x => x.LastName),
            Sex = First(x => x.Sex), PreferredLanguage = First(x => x.PreferredLanguage),
            BirthYear = rows.Select(x => x.BirthYear).FirstOrDefault(x => x != null),
            RiskTier = rows.Select(x => x.RiskTier).FirstOrDefault(x => x != null),
            Phone = phone, CareManager = First(x => x.CareManager), OpenGaps = gaps,
            OutreachOptOut = consent.Contains(true) ? "yes" : consent.Contains(null) ? null : "no",
            EnrollmentStatus = status, LastContactAt = null, LastContactOutcome = null
        }, reasons.ToArray());
    }
}
