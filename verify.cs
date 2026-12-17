using System.Diagnostics;
using System.Text.RegularExpressions;

static string Run(string program, string args, bool capture = false, string? password = null)
{
    var start = new ProcessStartInfo(program, args) { RedirectStandardOutput = capture };
    if (password != null) start.Environment["POSTGRES_PASSWORD"] = password;
    using var process = Process.Start(start)!;
    var output = capture ? process.StandardOutput.ReadToEnd().Trim() : "";
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"{program} {args} failed ({process.ExitCode}).");
    return output;
}

static bool Local(string endpoint) => endpoint.StartsWith("unix:///", StringComparison.Ordinal) ||
    endpoint.StartsWith("npipe:////./pipe/", StringComparison.Ordinal);

var endpoint = Run("docker", "context inspect --format {{.Endpoints.docker.Host}}", true);
if (!Local(endpoint) || Environment.GetEnvironmentVariable("DOCKER_HOST") is { Length: > 0 } host && !Local(host))
    throw new InvalidOperationException("Select a local Docker socket or Docker Desktop context.");

Run("dotnet", "build Tests -c Release --nologo");
var password = Guid.NewGuid().ToString("N");
var id = Run("docker", "run --detach --rm --publish 127.0.0.1::5432 --env POSTGRES_PASSWORD " +
    "--tmpfs /var/lib/postgresql/data postgres:17-alpine", true, password);
if (!Regex.IsMatch(id, "^[0-9a-f]{64}$")) throw new InvalidOperationException("Unexpected Docker container ID.");
try
{
    var binding = Run("docker", $"port {id} 5432/tcp", true);
    var match = Regex.Match(binding, @"^127\.0\.0\.1:(\d+)$");
    if (!match.Success) throw new InvalidOperationException("Missing loopback database binding.");
    var deadline = DateTime.UtcNow.AddSeconds(60);
    while (true)
    {
        using var probe = Process.Start("docker", $"exec {id} pg_isready -q -h 127.0.0.1 -U postgres")!;
        probe.WaitForExit();
        if (probe.ExitCode == 0) break;
        if (DateTime.UtcNow >= deadline) throw new TimeoutException("Temporary PostgreSQL did not become ready.");
        Thread.Sleep(500);
    }
    Environment.SetEnvironmentVariable("TEST_POSTGRES",
        $"Host=127.0.0.1;Port={match.Groups[1].Value};Username=postgres;Database=postgres;Password={password}");
    Run("dotnet", "test Tests -c Release --no-build --nologo");
}
finally
{
    Run("docker", $"rm --force --volumes {id}", true);
}
