using System.Security.Cryptography;
using System.Text;

public sealed class Sessions(TimeProvider clock)
{
    readonly Dictionary<string, (string Tenant, bool Operator, DateTimeOffset Expires)> active = new();
    static readonly TimeSpan Idle = TimeSpan.FromMinutes(15);

    static (string Tenant, bool Operator)? Resolve(IConfiguration config, string? supplied)
    {
        if (supplied is not { Length: >= 32 } || supplied.Any(c => c < '!' || c > '~')) return null;
        var tenants = new[] { "AccessKeys", "OperatorKeys" }
            .SelectMany(section => config.GetSection(section).GetChildren()
                .Where(x => x.Value != null && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(x.Value), Encoding.UTF8.GetBytes(supplied)))
                .Select(x => (x.Key.ToLowerInvariant(), section == "OperatorKeys"))).ToArray();
        return tenants.Length == 1 ? tenants[0] : null;
    }

    public static bool NorthforkConfigured(IConfiguration config) =>
        Resolve(config, config["AccessKeys:northfork"]) == ("northfork", false);

    public string? Start(IConfiguration config, string supplied)
    {
        if (Resolve(config, supplied) is not { } identity) return null;
        lock (active)
        {
            var now = clock.GetUtcNow();
            foreach (var old in active.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray())
                active.Remove(old);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            active.Add(token, (identity.Tenant, identity.Operator, now + Idle));
            return token;
        }
    }

    public string? Authenticate(string token, bool requireOperator = false)
    {
        lock (active)
        {
            var now = clock.GetUtcNow();
            if (!active.TryGetValue(token, out var session) || now >= session.Expires ||
                session.Operator != requireOperator)
                return null;
            active[token] = (session.Tenant, session.Operator, now + Idle);
            return session.Tenant;
        }
    }
}
