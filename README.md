# Northfork member service

[Live status](https://northfork-member-ingestion-production.up.railway.app/) | [Swagger](https://northfork-member-ingestion-production.up.railway.app/swagger) | [Health](https://northfork-member-ingestion-production.up.railway.app/health) | [Readiness](https://northfork-member-ingestion-production.up.railway.app/ready)

## Assessment stages

The same live URL now runs **Stage 3**. The Stage 2 links point to the original submission commit.

| Stage | Scope | Tests | Review |
| --- | --- | ---: | --- |
| Stage 2 | Original ingestion, golden records and outreach APIs | 24 | [Code](https://github.com/amalkumar308/northfork-member-ingestion/tree/3d5496b8ca35cac9b8a119afbebaf3d531391f63) · [Original README](https://github.com/amalkumar308/northfork-member-ingestion/blob/3d5496b8ca35cac9b8a119afbebaf3d531391f63/README.md) |
| Stage 3 | Quillon v2 overlap, atomic activation and rollback | 38 | [Code](https://github.com/amalkumar308/northfork-member-ingestion/tree/bd9f29314da7fdb0d25e656c6ded78d8d9f1dc3e) · [Stage 3 notes](#stage-3-overlapping-exports) |

[Compare Stage 2 with Stage 3](https://github.com/amalkumar308/northfork-member-ingestion/compare/3d5496b8ca35cac9b8a119afbebaf3d531391f63...bd9f29314da7fdb0d25e656c6ded78d8d9f1dc3e)

ASP.NET Core 10 + PostgreSQL 17. The app imports the seven original **synthetic** exports and the partial Quillon v2 page on startup. No upstream account, network fetch or manual seed command is needed. A fresh mixed database yields **114 members, 93 contacts, 8 claims and 51 eligible members** across six managers. The status page is public; member data is not.

## Stage 3: overlapping exports

`Ingestion__EnableV1` and `Ingestion__EnableV2` both default to `true`. No new secret or database reset is required. `GET /metrics` reports `northfork_import_v2_rows_total 6` after the supplied page commits, including replays. Existing HTTP request and response shapes stay v1-compatible. For example, send the v2 `member_id` as `mbr_id` in the lookup body.

**After v1 retirement:** set `Ingestion__EnableV1=false` and keep `Ingestion__EnableV2=true`. Only `Exports/V2/members_v2_page_*.json` is required. The separate claims file is processed if present; stored claim evidence and prior v1 events remain in force. A new empty database cannot reconstruct absent members from the six-row delta. Both feeds disabled is invalid and fails readiness. Rollback below assumes v1 is still enabled during overlap.

| Local fixture check | Visible | Contacts | Claims | Eligible |
| --- | ---: | ---: | ---: | ---: |
| Original v1 | 112 | 90 | 8 | 51 |
| Dual feed, then unchanged replay | 114 | 93 | 8 | 51 |
| Rollback after overlap | 114 | 93 | 8 | 49 |
| Reactivation, then v2-only on retained data | 114 | 93 | 8 | 51 |

The published-process rehearsal also included one extra API outcome, retained across every switch. The mixed projection has 16 opt-outs (one conflict), 23 unknown consents, three deceased, two pending, six invalid phones and four without open gaps. These overlap: 64 pass profile checks, then 13 of the 23 latest wrong-number outcomes remove otherwise eligible members. No supplied row was quarantined.

- [Vendor mapping](Api/Exports/V2/v2_field_mapping.md): `member_id` and `mbr_id` share one tenant-scoped Quillon identity. The adapter validates schema `2.0`, consecutive local page numbers, a consistent snapshot and a nonrepeating cursor chain ending in explicit null. A terminal cursor ends this export, **not** the population. Absence never deletes. Six distinct rows overlap four existing identities and add two. Three rows have contact events. Of the four overlaps, one changes manager; two have no v2 outreach and one has older outreach.
- **Profile:** v2 wins field by field, including the Dec 10 same-day update. No fake v1 update time. Multiple v2 rows sort by `record_updated_at`, then lowest stable hash. Missing/null fields fall back to the next known value, including v1. An explicit empty gap array means none open; an empty phone is unusable, not permission to reuse an older number. Keep the existing claims cutoff, ranking and exclusions. Search and worklists use the newly projected manager and risk immediately after activation.
- **Safety:** order consent evidence by `consent.outreach.updated_at`, separately from profile updates. An opt-out or deceased status in either feed is sticky regardless of age. Missing/null v2 consent falls back to prior evidence; no evidence or an unrecognized status blocks outreach. `active` does not erase an opt-out. Contact history uses `last_outreach.at`, v1 `last_contact_at` and logged outcome times, never the profile clock. The audit distinguishes the winning profile from the latest consent evidence.
- **Publication:** retain v1 events, v2 envelopes, claims and contact history. Copy the pre-upgrade golden data once. Under the import lock, build the complete per-tenant shadow in `golden_versions`, keyed by a deterministic content hash. Check its size and atomically switch `active_versions` in the same transaction as audit entries and a compatibility mirror for running Stage 2 processes. Each lookup/list joins the active generation and latest contacts in one SQL snapshot. Readers see the previous or new result, not a half-written list. A failed batch leaves the previous generation committed. Keep the old instance serving until `/ready` succeeds on the replacement; avoid the 06:00 Central read window. Sessions remain process-local: reauthenticate after replacement.

**Rollback during overlap:** set `Ingestion__EnableV2=false` and redeploy this build against the same database. With Compose, set `$env:Ingestion__EnableV2='false'` and run `docker compose up -d --force-recreate api`. Check `/ready` and zero v2 rows processed by that process. This stops new v2 file reads and builds a separate safe generation from retained v1 evidence. It does not blindly restore stale consent. Previously ingested v2 exclusions, deceased status, all claims and contact outcomes survive. V2-only members remain in lookup and assigned search but get `v2_only_rollback` and cannot appear on a worklist. A fresh database with v2 disabled gives the original 112-member baseline. Set the switch back to `true` and redeploy to reactivate. Do not downgrade the binary, truncate tables or restore an old database. Old generations are retained without automatic pruning. Rollback depends on retained v1 evidence; this is a local-export cutover, not a live connector.

## Verify locally in one command

From the repo root with the .NET 10 SDK (or newer SDK with the .NET 10 ASP.NET Core runtime) and a local Docker engine running Linux containers:

```powershell
dotnet run --file verify.cs
```

Allow package restore and the `postgres:17-alpine` image download on first use. No Compose stack, hosted credentials or configured database is required. The script builds Release, starts a password-protected PostgreSQL container on an ephemeral loopback port with memory-backed storage, runs the entire test suite and removes only that container in `finally`. It exits nonzero on failure. The tests start local API processes to check tenant isolation, replay, merge order, suppression, priority, outcome persistence across restart, audit and dead-letter correction. No hosted requests are made by the tests.

## Run locally

From the repository root with Docker Compose v2 and PowerShell:

```powershell
# Generate once. Keep these values private and reuse the database password with the same volume.
$env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
$env:NORTHFORK_KEY = [guid]::NewGuid().ToString('N')
# Optional: enable operator-only audit and dead-letter access.
$env:OperatorKeys__northfork = [guid]::NewGuid().ToString('N')
docker compose up --build -d
$base = 'http://127.0.0.1:8080'
Invoke-RestMethod "$base/health"
Invoke-RestMethod "$base/ready"
```

Wait for `/ready` to return 200 before sending requests. `docker compose restart api` replays the files. `docker compose down` keeps the database volume. Do not regenerate the password for an existing volume. The Compose ports bind to loopback only. If `/health` is 200 but `/ready` stays 503, check the PostgreSQL connection, import logs and `AccessKeys__northfork`. Keys must be unique across tenants and contain at least 32 printable ASCII characters without whitespace. Use a randomly generated value. After changing environment variables, recreate the API container (`docker compose up -d --force-recreate api`) or redeploy the hosted service.

Alternatively, with the .NET 10 SDK, start only PostgreSQL and run the app directly:

```powershell
# Set the same two environment variables as above.
docker compose up -d --wait db
$env:ConnectionStrings__Postgres = "Host=127.0.0.1;Port=55432;Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
$env:AccessKeys__northfork = $env:NORTHFORK_KEY
dotnet run --project Api
```

**Hosted deployment:** build the root `Dockerfile`, provision persistent PostgreSQL and set `ConnectionStrings__Postgres` to an Npgsql connection string (not a URL). On Railway, with a service named `Postgres`, use `Host=${{Postgres.PGHOST}};Port=${{Postgres.PGPORT}};Database=${{Postgres.PGDATABASE}};Username=${{Postgres.PGUSER}};Password=${{Postgres.PGPASSWORD}}`. Set `AccessKeys__northfork` to a unique random secret of at least 32 characters. Use HTTPS. The app listens on all interfaces at `PORT` (default 8080). Use `/ready` as the deployment probe.

## Interactive API documentation

Open [local Swagger UI](http://127.0.0.1:8080/swagger) or follow **Swagger API docs** from the status page. The UI and `/swagger/v1/swagger.json` are public. The examples are invented, so a lookup can return 404 and a search can return `[]`. For matching results, use values from a synthetic export in the request body.

1. Select **Authorize** and enter a private member or operator key under **AccessKey**, without `Bearer`. Authorize and close the dialog.
2. Expand `POST /session`, select **Try it out**, then **Execute**. Copy only `token` from the response. In **Authorize**, log out of **AccessKey**.
3. Paste the token under **MemberToken** for `/api` or **OperatorToken** for `/ops`, again without `Bearer`. Execute a read request. Writes are real: use a disposable local instance for outcomes and corrections.

The UI uses bundled assets, disables external validation and does not persist authorization. Refresh to clear the page; server sessions still expire after 15 idle minutes or a restart. Keep responses, screenshots and generated curl commands private because they can contain data or credentials.

## Reviewer walkthrough

Run from the repo root after local setup, or set `$base` to the hosted HTTPS origin and supply the privately shared key in `$env:NORTHFORK_KEY`. The script reads synthetic inputs locally and prints only counts. No member identifier goes in a URL.

```powershell
$login = Invoke-RestMethod -Method Post -Uri "$base/session" -Headers @{Authorization="Bearer $env:NORTHFORK_KEY"}
function Query-Northfork($route, $body) {
    Invoke-RestMethod -Method Post -Uri "$base/api/$route" -ContentType 'application/json' `
        -Headers @{Authorization="Bearer $($login.token)"} -Body ($body | ConvertTo-Json)
}
$sample = (Get-Content -Raw Api\Exports\members_page_1.json | ConvertFrom-Json).data[0]
$record = Query-Northfork lookup @{mbr_id=$sample.mbr_id}
$team = @{care_manager=$sample.care_manager}
$matches = Query-Northfork search $team
$queue = Query-Northfork worklist $team
"Assigned: $($matches.Count); eligible: $($queue.Count)"
```

Optional write on a **local** instance. Both calls return 204; reusing the same timestamp records one event. Restart the API, log in again and repeat lookup to see the persisted latest outcome.

```powershell
$event = @{mbr_id=$queue[0].profile.mbr_id; at=[DateTimeOffset]::UtcNow.ToString('o'); outcome='reached'; channel='phone'}
Query-Northfork outcomes $event
Query-Northfork outcomes $event
$updated = Query-Northfork lookup @{mbr_id=$event.mbr_id}
```

| Route | Contract |
| --- | --- |
| `GET /`, `/health`, `/ready` | Status links, liveness, and readiness (committed import, usable unique Northfork key and `SELECT 1`, otherwise generic 503). |
| `GET /metrics` | Public Prometheus text. `Invoke-RestMethod "$base/metrics"` returns process-wide counters without labels, identities or payloads. |
| `POST /session` | Bearer access key, no body. Returns `token` and `idle_minutes`. Use **the token**, not the key, as Bearer on `/api` calls. |
| `POST /api/lookup` | JSON `mbr_id` (exact). Returns `profile` and exclusion `reasons`, including closed or suppressed members; 404 if absent. |
| `POST /api/search` | JSON `care_manager` (trimmed, case-insensitive exact match). All assigned records, including exclusions. |
| `POST /api/worklist` | Same input. Eligible records only, in priority order. Both list routes return arrays; no matches gives `[]`. |
| `POST /api/outcomes` | `mbr_id`, `at` (ISO 8601 UTC or offset, not future), `outcome` (`reached`, `no_answer`, `voicemail`, `wrong_number`), optional `channel` (`phone` or `unknown`). Logs history, never initiates contact. 204 even on replay, 404 if absent. |

Invalid JSON or unsupported fields return 400. Missing or expired credentials return 401. A server-side session maps one unique key to one tenant, expires after **15 idle minutes**, and is lost on restart. Configure another `AccessKeys__<tenant>` for an empty tenant; only `northfork` is seeded. Caller-supplied tenant headers have no effect. All queries, joins and unique keys include the tenant. Isolation is enforced by the application, not PostgreSQL row-level security. The API emits JSON logs with route templates, status and error types only; never log request bodies, authorization headers or responses at the proxy.

Metrics reset on process restart. Import success/failure counts startup batch attempts; duplicate and rejected row counters count observations only in committed batches. A full unchanged replay counts 126 duplicates (112 v1 events + 6 v2 events + 8 claims), not another 93 embedded contacts. An invalid contact counts as a rejection even when the profile is retained. HTTP counters include completed requests, 5xx errors and cumulative duration in seconds. Divide the change in duration by the change in request count for mean latency. Scrapes include prior requests, not themselves.

## Restricted operations

Set `OperatorKeys__northfork` to a **different** random key (same format as `AccessKeys__northfork`). It is optional; without it, operator access is disabled. A key reused across roles or tenants cannot authenticate. Operator and member tokens are not interchangeable. Both use `POST /session`, 15 idle minutes and server-side tenant binding. Use HTTPS for hosted requests. Keep outputs private; audit details can contain sensitive information.

```powershell
# Local .NET: set $env:OperatorKeys__northfork before starting the server.
$operator = Invoke-RestMethod -Method Post -Uri "$base/session" -Headers @{Authorization="Bearer $env:OperatorKeys__northfork"}
$headers = @{Authorization="Bearer $($operator.token)"}
$history = Invoke-RestMethod -Method Post -Uri "$base/ops/audit" -Headers $headers -ContentType 'application/json' -Body (@{mbr_id=$sample.mbr_id} | ConvertTo-Json)
$pending = Invoke-RestMethod -Uri "$base/ops/dead-letters" -Headers $headers
```

`POST /ops/audit` returns up to 100 newest entries for one member, or `[]`. Each new contact logs source, write time, event time, channel and outcome in the same SQL statement. Each changed profile or new input affecting a known member logs a merge decision in the import transaction: winning event hash/time, candidate count, matched claims, remaining gaps and profile exclusions. `merge_unchanged` means a new input did not change the projection. Exact replay adds no entries. On upgrade, existing profiles and contacts get `migration` baselines with observation time, not invented historical authors or write times. Provenance identifies the path, not an individual.

### Correct a rejected row

`GET /ops/dead-letters` returns unresolved tickets for the operator's tenant only: UUID, feed, reason, zero-based source position, first observation, attempt count, last correction attempt and `can_replay`. It never returns the rejected payload. The supplied files produce **zero pending tickets**. Review the indicated row in the original export privately; do not paste it into logs or a URL. The following is a **local example** for a contact ticket, using a verified correction in place of the example values:

```powershell
$ticket = $pending | Where-Object { $_.feed -eq 'contacts' -and $_.can_replay } | Select-Object -First 1
if ($ticket) {
    $body = @{ticket=$ticket.ticket; corrected=@{last_contact_at='2026-12-11T12:00:00Z'; last_contact_outcome='no_answer'}}
    Invoke-RestMethod -Method Post -Uri "$base/ops/dead-letters/replay" -Headers $headers -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 6)
}
```

For `contacts`, send only the two contact fields; the server takes the rest from the original. For `members` or `claims`, `corrected` is the full corrected source row. Do not supply `tenant_id`, redirect a known ID or change original consent/enrollment. Replays use the same validation, event deduplication and merge rules, not an overwrite. PostgreSQL commits resolution, new data and any audit entries together. A failed validation returns 422, retains only the attempt and leaves the ticket open. A successful replay returns 204; resolved, unknown and other-tenant tickets return 404. Attempts start at one; identical startup rejects neither increment attempts nor reopen resolved tickets. Legacy fingerprint-only tickets have migration-time first observation and return 409 until the original row is seen again. Unrepairable protected fields require upstream review.

Schema changes run at startup under the import lock. Use the existing volume and schema owner; do not reset the database. The original rejected JSON is retained in the restricted database table even after resolution. No automatic purge, external dead-letter broker, individual operator identity, or database-level tenant policy is provided. Treat the database and backups as sensitive. The API never exposes the original row. The operator routes require the distinct operator key, not a normal reviewer key.

For `members_v2` tickets, submit the corrected full v2 source row. The server protects a known `member_id` and the original nested consent and enrollment blocks. Repairing a ticket reprojects under the active database mode, not the mode of a possibly older client.

## Merge and outreach decisions

- `metadata.json` supplies the supported version and page size. Validate a complete numbered page set and snapshot before commit. PostgreSQL serializes imports with a transaction advisory lock. An invalid file or manifest rolls back the batch; readiness stays false while startup retries every 10 seconds. Rows that fail deserialization or required-key checks go to the tenant's dead-letter table. An incomplete contact pair or malformed `last_contact_at` quarantines only the contact. An invalid timestamp makes the profile undated: sticky safety flags still apply, without inventing an event or replacing a valid dated contact.
- `ICrosswalk` is a stub: tenant + source + exact `mbr_id`, with claims sharing the Quillon namespace. No Medicare or practice MRN mapping is inferred. Distinct source events use SHA-256 over typed JSON. Within v1 only, take each non-null field from the newest `last_contact_at` first, undated last, lowest ordinal hash on ties. An empty gap array clears gaps. Absence from a later file does not delete members.
- Contact history is separate from demographics. Deduplicate by tenant, member, UTC instant at PostgreSQL microsecond precision, normalized channel (missing = `unknown`) and normalized outcome. Latest time wins. At that instant only channel and outcome vary, so both ingestion and API writes use the lowest SHA-256 of normalized `channel:outcome` as the tie-breaker. Startup corrects legacy fingerprints in-place without deleting events. Different channels are distinct. Suppression reasons come from the persisted profile and latest contact; original events retain the evidence.
- Require active enrollment, explicit permission, usable phone, no latest `wrong_number` and at least one remaining BCS-E or EED gap. Deceased and opt-out are sticky across history; conflicting or unknown consent blocks outreach. A newer non-`wrong_number` outcome clears only the wrong-number exclusion. No messaging is sent.
- Snapshot **Dec 10, 2026**; claims cutoff **Dec 16, 2026**. Only claims received by cutoff with service dates Dec 11-16 inclusive close the matching member's matching measure. Use service date, never arrival, to evaluate closure. Exact `BCS-E` and `EED` stand in for adjudicated evidence; the feed has neither adjudication status nor HEDIS value sets. This is not clinical validation.
- Metadata gives no ordering or risk direction. Assume tier 4 is highest, then prefer more remaining gaps, never contacted then oldest contact, then ordinal member ID. This puts risk first and favors neglected outreach within a tier and gap count.

## What the exports showed

These are the original v1-only findings. Exclusions overlap. Mixed-mode totals are above; the same eligible count does not mean the same membership.

| Detection | Finding and agent impact |
| --- | --- |
| Count rows, distinct keys and paired contact fields | 112 distinct IDs; 22 missing both time and outcome. No invented contacts. Tests inject duplicates and conflicting updates. |
| Group trimmed consent and enrollment values | 15 opt-outs (`Y`, `yes`, `TRUE`, `1`), 23 blanks, 3 deceased and 2 pending. Only `N`, `no`, `0`, `false` (case-insensitive) clear the consent check. Blank does not mean permission. |
| Strip phone punctuation, validate ten digits, area/exchange leading digits and repeated placeholders, then group valid numbers | Five unusable numbers. **24 valid numbers recur across 60 distinct IDs**; matching on phone would merge different members. 23 latest outcomes are `wrong_number`; 13 otherwise eligible records are removed, reducing 64 to 51. |
| Compare gap sets with linked claim codes and both dates | 61 EED-only, 34 BCS-E-only, 17 both. Three EED claims and one BCS-E claim close four members' last gaps. Four unrelated claims do not close them. Agents can still look up all four closed members. |

## Tests

With .NET 10 SDK and the Compose database running, use a disposable test database with schema creation privileges. Each integration fixture creates and drops its own random schema.

```powershell
$env:TEST_POSTGRES = "Host=127.0.0.1;Port=55432;Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
dotnet test Tests
# Without PostgreSQL:
dotnet test Tests --filter 'Category!=Postgres'
```

The suite covers concurrent and reversed imports, file/API ties and legacy fingerprint repair, malformed timestamps, nulls, suppression, priority, claim boundaries, tenant isolation, idle expiry, missing/short/duplicate keys, log privacy and a real API process restart. It also exercises metric counts, operator isolation, failed and concurrent corrections, sticky exclusions, no-op audit replay and rollback on audit failure. Run `dotnet test Tests --filter FullyQualifiedName~OperatorReplay` to exercise the HTTP repair flow with temporary malformed fixtures.

## Architecture note: 5M records per tenant

Replace the startup scan with a connector that stores encrypted immutable batches and enqueues references, not patient details. Respect the upstream 10 requests/second limit and `Retry-After`. Partition a durable queue by tenant and member hash. Bound prefetch, worker concurrency and pool size; pause fetching when queue age or database latency rises. Per-tenant quotas keep a large backfill from starving other tenants.

Use at-least-once delivery. Bulk-load staging tables with `COPY`, deduplicate by source event and contact keys, and update only affected profiles in the same transaction. Acknowledge after commit. Retry transient errors with capped exponential backoff and jitter. Send poison records to restricted dead letters for audited replay. Recheck sticky suppression on the primary before outreach.

Partition PostgreSQL by tenant and member hash. Index tenant/member lookup and maintain an eligible projection indexed by tenant, manager and priority tuple for cursor pagination. Replace process-local sessions with shared expiring sessions. PostgreSQL gives atomic updates and enforceable uniqueness but pays for indexes, WAL, vacuum and write contention. Replicas can lag; horizontal writes require explicit sharding and operational complexity. Load-test skew, replay throughput and lookup p95 before claiming a latency target.

## Cut list

No live connector, full identity resolution, clinical code sets, consent reversal workflow, outbound messaging, scheduling, worklist UI, metrics dashboard, tamper-proof audit archive, distributed sessions, external identity provider, database role separation or scale benchmark. This is a synthetic-data prototype, not a production PHI environment.
