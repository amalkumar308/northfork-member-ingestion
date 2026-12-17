using System.Globalization;

public enum RowResult { Added, Duplicate, Rejected, OutsideWindow }

public sealed class Metrics
{
    long succeeded, failed, duplicates, rejected, v2, requests, errors, elapsedTicks;

    public void Import(long duplicateRows, long rejectedRows, long v2Rows)
    {
        Interlocked.Add(ref duplicates, duplicateRows);
        Interlocked.Add(ref rejected, rejectedRows);
        Interlocked.Add(ref v2, v2Rows);
        Interlocked.Increment(ref succeeded);
    }

    public void Failure() => Interlocked.Increment(ref failed);

    public void Request(int status, TimeSpan elapsed)
    {
        Interlocked.Increment(ref requests);
        if (status >= 500) Interlocked.Increment(ref errors);
        Interlocked.Add(ref elapsedTicks, elapsed.Ticks);
    }

    public string Render() => string.Create(CultureInfo.InvariantCulture, $"""
        # TYPE northfork_import_success_total counter
        northfork_import_success_total {Interlocked.Read(ref succeeded)}
        # TYPE northfork_import_failure_total counter
        northfork_import_failure_total {Interlocked.Read(ref failed)}
        # TYPE northfork_import_duplicate_rows_total counter
        northfork_import_duplicate_rows_total {Interlocked.Read(ref duplicates)}
        # TYPE northfork_import_rejected_rows_total counter
        northfork_import_rejected_rows_total {Interlocked.Read(ref rejected)}
        # TYPE northfork_import_v2_rows_total counter
        northfork_import_v2_rows_total {Interlocked.Read(ref v2)}
        # TYPE northfork_http_requests_total counter
        northfork_http_requests_total {Interlocked.Read(ref requests)}
        # TYPE northfork_http_server_errors_total counter
        northfork_http_server_errors_total {Interlocked.Read(ref errors)}
        # TYPE northfork_http_request_duration_seconds_total counter
        northfork_http_request_duration_seconds_total {TimeSpan.FromTicks(Interlocked.Read(ref elapsedTicks)).TotalSeconds}

        """).ReplaceLineEndings("\n");
}
