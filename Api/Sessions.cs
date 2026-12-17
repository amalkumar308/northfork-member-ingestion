using System.Security.Cryptography;
using System.Text;

public sealed class Sessions(TimeProvider clock)
{
    readonly Dictionary<string, (string Tenant, DateTimeOffset Expires)> active = new();
    static readonly TimeSpan Idle = TimeSpan.FromMinutes(15);

    static string? Resolve(IConfiguration config, string? supplied)
    {
        if (supplied is not { Length: >= 32 } || supplied.Any(c => c < '!' || c > '~')) return null;
        var tenants = config.GetSection("AccessKeys").GetChildren()
            .Where(x => x.Value != null && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(x.Value), Encoding.UTF8.GetBytes(supplied)))
            .Select(x => x.Key.ToLowerInvariant()).ToArray();
        return tenants.Length == 1 ? tenants[0] : null;
    }

    public static bool NorthforkConfigured(IConfiguration config) =>
        Resolve(config, config["AccessKeys:northfork"]) == "northfork";

    public string? Start(IConfiguration config, string supplied)
    {
        var tenant = Resolve(config, supplied);
        if (tenant == null) return null;
        lock (active)
        {
            var now = clock.GetUtcNow();
            foreach (var old in active.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray())
                active.Remove(old);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            active.Add(token, (tenant, now + Idle));
            return token;
        }
    }

    public string? Authenticate(string token)
    {
        lock (active)
        {
            var now = clock.GetUtcNow();
            if (!active.TryGetValue(token, out var session) || now >= session.Expires)
                return null;
            active[token] = (session.Tenant, now + Idle);
            return session.Tenant;
        }
    }
}
