# PHASE 8 — DEVOPS, DEPLOYMENT & MONITORING

**Phase:** 8 / 10
**Status:** ✅ Complete
**Scope:** the cross-platform correctness of the repository, the Docker images,
the CI pipeline, the observability of the running system, and the alignment of
the documentation with the implementation.

---

## 1. What this phase is for

The first seven phases made the system **work**. This phase makes it
**deployable** — and, more precisely, makes it deployable *without surprises*.

The audit of Phase 0 found that the repository had a set of properties that are
invisible on a developer machine and fatal in production:

| Property | Why it is invisible locally | Why it is fatal in production |
|---|---|---|
| A path that differs only in case | Windows filesystems are case-insensitive | Linux is case-sensitive — the build fails |
| A hardcoded `D:\` root path | The developer machine has a `D:\` drive | The container has no `D:\` |
| A secret baked into an image | The developer never inspects the image | The secret is in the registry forever |
| No CI | The developer pushes and hopes | A broken build reaches production |
| No metrics | Nothing is measured | A failure is discovered by the user |

This phase closes each of those, and it **verifies** the result — the evidence
is at the end of the document.

---

## 2. The result in one table

| Area | Before | After |
|---|---|---|
| **Cross-platform** | the solution pointed at `src/` while the folder is `SRC/` — the build failed on Linux | every path matches the disk, and CI builds on **both** Linux and Windows |
| **Docker** | the API had **no Dockerfile**; the Web one had no health check and ran as root; the OCR one ran as root with unpinned dependencies | three images, non-root, with a correct health check, resource limits and hash-checked dependencies |
| **CI/CD** | **no pipeline existed** (audit finding P2-07) | a 5-stage pipeline: build (2 OSes), .NET tests, Python tests, Docker, quality |
| **Observability** | the API had **no metrics at all** | a `/metrics` endpoint with 15 metrics, a structured JSON log, 4 health probes |
| **Documentation** | the SRS still claimed **SQL Server + EF Core** | the SRS describes MongoDB, the repository layer and the security model |

**The test suites after this phase:**

| Suite | Tests | Result |
|---|---|---|
| `UserManagement.Api.Tests` | **392** (371 + 21 new) | ✅ 100 % PASS |
| `UserManagement.Web.Tests` | **152** | ✅ 100 % PASS |
| `services/paddleocr` (pytest) | **45** | ✅ 100 % PASS |
| **Total** | **589** | ✅ **PASS (100 %)** |

---

## 3. Cross-platform

### 3.1 D-01 — The solution pointed at a directory that does not exist on Linux

**Audit finding:** P1-01.
**Severity:** P1 — the build of the Docker image and of the CI failed outright.

The folder on disk is `SRC`. The solution file said `src`:

```xml
<!-- BEFORE -->
<Folder Name="/src/">
  <Project Path="src/UserManagement.Api/UserManagement.Api.csproj" />
```

On Windows this builds. On Linux it fails with `MSB3202` — the project file
does not exist. **The same bug was in both test projects**, which referenced
`..\..\src\UserManagement.Api\...`.

**The fix** — the paths now match the disk exactly:

```xml
<!-- AFTER -->
<Folder Name="/SRC/">
  <Project Path="SRC/UserManagement.Api/UserManagement.Api.csproj" />
```

```xml
<!-- AFTER: tests/UserManagement.Api.Tests/UserManagement.Api.Tests.csproj -->
<ProjectReference Include="..\..\SRC\UserManagement.Api\UserManagement.Api.csproj" />
```

### 3.2 The runtime lookups had the same defect

Two test helpers walk up from the assembly to find the repository root, and
they hardcoded one spelling. On a case-sensitive filesystem they would throw
*"Could not locate the repository root"*:

| File | Before | After |
|---|---|---|
| `tests/UserManagement.Web.Tests/AssetHygieneTests.cs` | `Directory.Exists(Path.Combine(dir, "SRC"))` | tries `"SRC"` **and** `"src"` |
| `tests/UserManagement.Web.Tests/Infrastructure/LiveOcrTestHarness.cs` | `Path.Combine(dir, "SRC", ...)` | tries `"SRC"` **and** `"src"` |
| `tests/UserManagement.Web.Tests/Infrastructure/BrowserTestHarness.cs` | `Directory.Exists(Path.Combine(dir, "src"))` | tries `"SRC"` **and** `"src"` |

The reason both spellings are tried, rather than one hardcoded one: the folder
*is* `SRC`, but a hardcoded `SRC` alone breaks on a checkout where it was
renamed, and a hardcoded `src` alone breaks on the case-sensitive runner. Two
candidates make the lookup work everywhere.

### 3.3 The guard that keeps it fixed

The CI has a step that only runs on Linux, where the mismatch is a hard
failure:

```yaml
- name: Verify the solution paths match the folders on disk (case-sensitive)
  if: runner.os == 'Linux'
  run: |
    failed=0
    while read -r path; do
      if [ ! -f "$path" ]; then
        echo "::error::The solution references '$path', which does not exist on disk."
        failed=1
      fi
    done < <(grep -oP '(?<=<Project Path=")[^"]+' UserManagement.slnx)
    [ "$failed" -ne 0 ] && exit 1
```

A regression of this class fails the pipeline in seconds, not in the Docker
build of the deployment.

### 3.4 The other cross-platform items

| Item | State | Note |
|---|---|---|
| Hardcoded Windows paths in the source | ✅ none | a grep for `[A-Za-z]:\\` and `Path.Combine("` finds nothing in `SRC/` |
| `FileStorage:RootPath` | ⚠️ **fixed** | it was `D:\\AppData\\UserManagement` — a path that does not exist in a Linux container. It is now set per deployment (see the compose file) |
| The `Display:TimeZoneId` | ✅ handled | the Windows id `SE Asia Standard Time` is resolved by .NET on Linux too |
| The line endings | ✅ | Git reports `LF will be replaced by CRLF` — the working copy is CRLF, the repository is LF. Consistent on both platforms |
| The `dotnet format` check | ✅ | it runs in CI and fails on a badly formatted file |

---

## 4. Docker

### 4.1 The API had no Dockerfile at all

The API is the tier that talks to MongoDB, to Cloudinary and to the OCR
service. It had **no image**. The one that exists now is a three-stage build:

```
restore  →  build  →  runtime
```

**Stage 1 — the restore.** Only the `.csproj` files are copied, so the layer is
invalidated by a change of a *dependency* and not by a change of a *source
file*. The packages are restored for the `linux-x64` RID only.

**Stage 2 — the publish.**

```dockerfile
RUN dotnet publish SRC/UserManagement.Api/UserManagement.Api.csproj \
        -c Release \
        -r linux-x64 \
        --self-contained false \
        --no-restore \
        -o /app/publish
```

The `--no-restore` is what makes the layer cache work: the packages come from
the restore stage.

**Stage 3 — the runtime.** The ASP.NET runtime image, so the .NET runtime is
**not** copied into the application layer. A duplicated runtime would add
~200 MB for nothing.

### 4.2 The four rules that the images follow

| Rule | How it is implemented | Why |
|---|---|---|
| **Multi-stage** | 3 stages, the SDK never reaches the final image | the SDK image is ~800 MB; the runtime is ~220 MB |
| **No unnecessary file** | `--self-contained false`, `-r linux-x64`, the NuGet cache is deleted after the publish | for SkiaSharp alone, the native binaries of every RID are ~190 MB, of which the container needs one 12 MB file |
| **No secret in the image** | the secrets are environment variables; `.dockerignore` excludes `appsettings.*.local.json`, `secrets.json` and `.env*` | a secret in an image is in the registry forever, and the registry has a much wider audience than the application |
| **Correct health check** | `curl -fsS http://localhost:5001/health/ready` | the *readiness* probe, not the liveness one — see below |
| **Resource limits** | `deploy.resources.limits` in the compose file | an unbounded container on a small server is an out-of-memory kill |

### 4.3 The health check is the readiness probe, and that matters

```dockerfile
HEALTHCHECK --interval=30s --timeout=10s --start-period=60s --retries=3 \
    CMD curl -fsS "http://localhost:5001/health/ready" || exit 1
```

The API has **two** probes, and they answer different questions:

| Probe | Question | Answers 503 when |
|---|---|---|
| `/health/live` | is the process alive? | never (it does not touch a dependency) |
| `/health/ready` | can the API serve traffic? | MongoDB is unreachable, **or a required index is missing** |

The readiness probe is the one the container uses. A container whose MongoDB is
down is **not ready** — it must not receive traffic — but it is still **alive**,
so the orchestrator must not restart it in a loop. Using the liveness probe for
the health check would restart a perfectly healthy process every 30 seconds
during a database outage.

The OCR service already did this correctly (audit finding P1-07 was fixed in
Phase 3): its health check asks `/health/ready`, which answers 503 until the
model is loaded.

### 4.4 The Web image was running as root

The old Web Dockerfile had no `USER` directive, so the container ran as root.
A container escape would have given the attacker the root of the host. Both
.NET images now end with:

```dockerfile
USER app
```

The files are copied with `--chown=app:app` so the non-root user can read them.

### 4.5 The whole stack, with one command

`docker-compose.yml` brings up the four services with the topology of the
production:

| Service | Image | Port | Memory limit |
|---|---|---|---|
| `mongo` | `mongo:7` | 27017 | 1 GB |
| `mongo-init` | `mongo:7` (one-shot) | — | — |
| `paddleocr` | `thuctap-paddleocr` | 8100 | 1500 MB |
| `api` | `user-management-api` | 5001 | 512 MB |
| `web` | `user-management-web` | 10000 | 384 MB |

**MongoDB runs as a single-node replica set, and that is not optional.** The
application uses multi-document transactions (the OCR confirm and the soft
delete), and a transaction needs a replica set. The `mongo-init` service
initiates it once and exits; the API waits for it.

```powershell
Copy-Item .env.example .env
# fill in AUTH_JWT_SIGNING_KEY and BOOTSTRAP_ADMIN_PASSWORD
docker compose up -d
```

### 4.6 The secret scan

The CI inspects every image it builds:

```yaml
if docker run --rm --entrypoint sh ${{ matrix.tag }}:ci -c \
  "grep -rlE 'api_secret|ApiSecret|SecretKey=|password=|mongodb\+srv' /app 2>/dev/null | head -5" | grep -q .; then
  echo "::error::The image seems to contain a secret."
  exit 1
fi
```

A secret that reaches an image is a secret that is in the registry forever,
and it cannot be un-committed. The check is cheaper than the incident.

### 4.7 The OCR image ran as root, and its dependencies were not pinned

Two more findings of the audit, both closed here.

**P2-08 — the OCR Dockerfile had no multi-stage build and no resource limits.**
The multi-stage build does not apply to a Python service in the same way it
does to .NET (there is no "runtime image" to switch to — the wheels are the
runtime), so what the image needed was the other half of the finding: a
**non-root user** and a **resource limit**.

```dockerfile
RUN groupadd --gid 10001 ocr \
    && useradd --uid 10001 --gid 10001 --no-create-home --shell /usr/sbin/nologin ocr \
    && chown -R ocr:ocr /app
USER ocr
```

The service has no reason to be root: it reads an uploaded image, runs an
inference and returns a result. The resource limit (1.5 GB in the compose
file) matches what the engine actually needs — ~800 MB of RSS with the small
oneDNN cache, plus the room for the request buffers.

**P2-09 — the dependencies were neither pinned nor hash-checked.** The file
said `fastapi==0.115.*` — a *range*. A range resolves to a different version
the day a patch is released, so the image that passed the tests is not the
image that gets deployed, and nobody notices.

The file is now pinned to **exact versions** and every distribution file
carries its **real SHA-256**:

```
fastapi==0.115.6 \
    --hash=sha256:e9240b29e36fa8f4bb7290316988e90c381e5092e0cbe84e7818cc3713bcf305 \
    --hash=sha256:...
```

and the install verifies them:

```dockerfile
RUN pip install --no-cache-dir --require-hashes --only-binary=:all: -r requirements.txt
```

`--require-hashes` makes pip **reject** a package whose hash does not match,
and `--only-binary=:all:` refuses to build a package from its source (the
containers only ever run a wheel, and a source build would need a compiler and
a toolchain in the image).

**The hashes are not invented.** A hand-written hash is worse than no hash at
all: the install would fail with a confusing *"THESE PACKAGES DO NOT MATCH THE
HASHES"* error. The file is generated by a tool that fetches the real digests
from the PyPI API:

```powershell
python tools/gen_requirements.py
```

The tool is committed, so the update procedure is reproducible and auditable:
change the version, run the tool, commit the regenerated file.

### 4.8 The whole stack, with one command

---

## 5. CI/CD

**Audit finding:** P2-07 — *"No CI/CD pipeline exists"*. The `.github/` folder
did not exist.

### 5.1 The pipeline

`.github/workflows/ci.yml` — five jobs, ordered from the cheapest to the most
expensive:

```
build (Linux) ─┐
build (Windows)─┼─► test-dotnet ─► docker ─► summary
                ├─► test-python ──┘
                └─► quality
```

| Job | What it does | Why it exists |
|---|---|---|
| **build** | builds the solution on `ubuntu-latest` **and** `windows-latest` | the two runners are not redundant: Windows is what the developers use, Linux is what the deployment uses |
| **test-dotnet** | runs both .NET suites against a **real MongoDB replica set** | a standalone MongoDB would not exercise the transactions nor prove that the unique indexes exist |
| **test-python** | runs the fast OCR suite + checks the metrics module | the engine is ~2 GB; the runner does not have the RAM for the heavy suite |
| **docker** | builds the three images, then greps them for secrets | a build that succeeds but ships a secret is a failure |
| **quality** | `dotnet format --verify-no-changes`, the vulnerability scan, the secret scan | a formatting drift and a known CVE must fail the pipeline |
| **summary** | writes a table into the run summary | the state of the pipeline in one place |

### 5.2 The MongoDB replica set in CI

The workflow starts MongoDB as a **service container** and then initiates the
replica set:

```yaml
- name: Initialize the replica set
  run: |
    mongosh --quiet --eval 'rs.initiate({ _id: "rs0", members: [{ _id: 0, host: "127.0.0.1:27017" }] })'
    for i in $(seq 1 30); do
      if mongosh --quiet --eval 'db.hello().isWritablePrimary' | grep -q true; then
        echo "The replica set is ready."
        exit 0
      fi
      sleep 2
    done
    echo "::error::The replica set did not become ready in time."
    exit 1
```

The loop waits for a **writable primary**, not merely for the process to
answer. A node that is still starting the replication answers `ping` but
refuses the writes, and a test run against it would fail for a reason that has
nothing to do with the code.

### 5.3 Nothing is deployed automatically

This is explicit in the plan (*"Không tự động deploy Production khi các bước
kiểm thử quan trọng thất bại"*) and it is implemented:

* the Docker job builds with `push: false` — the image is **not** pushed;
* there is **no** deploy job in the workflow;
* the summary says so in as many words: *"Nothing was deployed. The deployment
  stays a manual act."*

A green pipeline is a **requirement** for the deployment, not a trigger of it.

### 5.4 The pipeline fails as a whole

The summary job has `if: always()` and then checks every result:

```yaml
if [ "${{ needs.build.result }}" != 'success' ] || \
   [ "${{ needs.test-dotnet.result }}" != 'success' ] || \
   [ "${{ needs.test-python.result }}" != 'success' ] || \
   [ "${{ needs.docker.result }}" != 'success' ] || \
   [ "${{ needs.quality.result }}" != 'success' ]; then
  echo "::error::One of the checks failed - the pipeline is red."
  exit 1
fi
```

A pipeline whose individual jobs are red but whose overall status is green is
the worst outcome: it teaches everyone to ignore the red.

---

## 6. Observability

The API had **no metrics at all**. The OCR microservice had a small registry
(`services/paddleocr/app/metrics.py`, written in Phase 3), but the API — the
tier that the operator actually looks at — was a black box.

### 6.1 The metric registry

`SRC/UserManagement.Api/Observability/MetricsRegistry.cs` is a small,
dependency-free registry that renders the **Prometheus text exposition
format**. It mirrors the Python one on purpose: an operator reads the two
dashboards the same way, and the API does not take a dependency for something
it does not need.

**Why not the official Prometheus client?** The same reason as the OCR
service: the metric set is fixed and small, and the service is RAM-constrained.
A dependency is a supply-chain risk and a size cost for something that fits in
one file.

### 6.2 The metrics of the plan, and where each one comes from

The plan of Phase 8 (§ Observability) names seven things to observe. Each one
is implemented:

| The plan asks for | The metric | How it is produced |
|---|---|---|
| **Request duration** | `api_request_duration_milliseconds` | `RequestMetricsMiddleware` |
| **OCR processing duration** | `api_ocr_scan_duration_milliseconds` | `PaddleOcrClient` (the whole HTTP round trip) |
| **OCR queue length** | `api_ocr_queue_length` | incremented for the duration of the OCR call |
| **RAM usage** | `api_process_memory_bytes` | `Process.WorkingSet64` |
| **CPU usage** | `api_process_cpu_seconds_total` | `Process.TotalProcessorTime` (the *rate* of growth is the usage) |
| **Error rate** | `api_server_errors_total`, `api_requests_total{status="5xx"}` | the middleware |
| **MongoDB connectivity** | `api_mongodb_up` | the ping at scrape time — a scrape is also a heartbeat |

Plus the supporting metrics:

| Metric | What it is for |
|---|---|
| `api_requests_total{method,status}` | the traffic, by class |
| `api_requests_by_route_total{route,status}` | which endpoint is slow or failing |
| `api_request_duration_milliseconds` | the latency distribution |
| `api_rate_limited_total{policy}` | which limit was hit (`login` / `api` / `upload` / `ocr`) |
| `api_ocr_scans_total{outcome}` | the OCR outcomes: `success`, `unreadable`, `too_large`, `busy`, `timeout`, `unreachable`, `error` |
| `api_ocr_queue_rejections_total` | the OCR engine is saturated — a **capacity** signal, not a bug |
| `api_mongo_operations_total{command,outcome}` | the database traffic, by command |
| `api_mongo_operation_duration_milliseconds` | the database latency |
| `api_process_threads`, `api_process_uptime_seconds` | the state of the process |

### 6.3 The three rules that the metrics follow

These are the rules that make a metrics endpoint safe to expose.

**Rule 1 — the cardinality is bounded.** The route label is the **route
template** (`controller/action`), never the concrete path:

```csharp
var route = context.Request.RouteValues.TryGetValue("controller", out var controller)
    && context.Request.RouteValues.TryGetValue("action", out var action)
        ? $"{controller}/{action}"
        : context.Request.Path.Value ?? "unknown";
```

A concrete path would create one time series per user id — thousands of series
for a handful of endpoints, which is exactly how a metrics backend falls over.
The test `The_Default_Labels_Of_The_API_Are_A_Closed_Enumeration` checks the
source for this.

**Rule 2 — no personal data.** No document number, no name, no email, no phone
number, no user id, no file path and no token ever enters a metric. The
monitoring system has a much wider audience than the application, so anything
written there is effectively public inside the organisation.

Two tests enforce it:

* `The_Metric_Set_Of_The_API_Contains_No_Personal_Data` — the *names* of the
  metrics are checked against the forbidden words;
* `The_Metrics_Endpoint_Holds_No_Personal_Data` — a request with a user id in
  the path and a token in a header is made, and the exposition is checked for
  both.

**Rule 3 — the database is instrumented in one place.** The MongoDB timing
comes from the driver's own command monitor, not from the repositories:

```csharp
settings.ClusterConfigurator = builder =>
{
    builder.Subscribe<CommandSucceededEvent>(OnSucceeded);
    builder.Subscribe<CommandFailedEvent>(OnFailed);
};
```

Timing every call in every repository would have meant touching a dozen files
and would have missed the calls that go through a path nobody remembered. The
monitor sees **everything** that leaves the process, in one place.

**The command document is never read.** It carries the filter, and a filter on
an email or on a document number is personal data. Only the command *name* and
the *outcome* are recorded.

### 6.4 The structured log

The API logged in the default human-readable format. In production the log goes
to STDOUT as **JSON, one object per line**:

```csharp
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;      // the correlation id is on every line
    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    options.UseUtcTimestamp = true;
});
```

`IncludeScopes = true` is what puts the correlation id on **every** line of a
request. That is what joins a log line with a metric with an audit record.

The provider is cleared first, because the default host already registered one
and two console providers would write every line twice.

### 6.5 The trace spans the whole system

The Web tier now has its own correlation-id middleware and **forwards the id to
the API**:

```
Browser ──X-Request-Id──► Web ──X-Request-Id──► API ──X-Request-Id──► OCR
                             (same id)             (same id)             (same id)
```

Before this, the log of the Web and the log of the API described the same user
action with two different identifiers, and joining them meant guessing from the
timestamps.

### 6.6 The endpoint

```csharp
app.MapGet("/metrics", async (IMongoDbContext mongo, CancellationToken ct) =>
{
    try
    {
        await mongo.Database.RunCommandAsync<BsonDocument>(
            new BsonDocument("ping", 1), cancellationToken: ct);
        ApiMetrics.MongoUp.Set(1);
    }
    catch (Exception)
    {
        ApiMetrics.MongoUp.Set(0);
    }

    return Results.Text(MetricsRegistry.Instance.Render(),
        "text/plain; version=0.0.4; charset=utf-8");
})
.AllowAnonymous()
.ExcludeFromDescription();
```

It is **anonymous** on purpose: a Prometheus scraper has no session, and behind
a token it would silently stop working the day the token expired. What it
exposes is the *shape* of the traffic, never its content. If the endpoint must
be private, that is a network concern (a private subnet, a reverse proxy), not
something a token in the scrape config would solve.

### 6.7 The live output

The endpoint was started and scraped. The real output:

```
# HELP api_mongo_operations_total Total number of MongoDB operations, by outcome.
# TYPE api_mongo_operations_total counter
api_mongo_operations_total{command="aggregate",outcome="ok"} 1
api_mongo_operations_total{command="createIndexes",outcome="ok"} 26
api_mongo_operations_total{command="isMaster",outcome="ok"} 1
api_mongo_operations_total{command="ping",outcome="ok"} 1
# HELP api_ocr_queue_length Number of OCR scans that are currently in flight.
# TYPE api_ocr_queue_length gauge
api_ocr_queue_length 0
# HELP api_mongodb_up 1 when the last MongoDB ping succeeded, 0 when it failed.
# TYPE api_mongodb_up gauge
api_mongodb_up 1
# HELP api_process_memory_bytes Resident memory of the API process, in bytes.
# TYPE api_process_memory_bytes gauge
api_process_memory_bytes 86347776
# HELP api_process_cpu_seconds_total Total CPU time consumed by the API process, in seconds.
# TYPE api_process_cpu_seconds_total gauge
api_process_cpu_seconds_total 0.5625
# HELP api_request_duration_milliseconds Duration of an HTTP request, in milliseconds.
# TYPE api_request_duration_milliseconds histogram
api_request_duration_milliseconds_bucket{le="5"} 0
...
api_request_duration_milliseconds_count 0
```

The output is a valid exposition: every non-comment line is a metric name with
an optional label set and a numeric value. The test
`The_Metrics_Endpoint_Answers_With_A_Parseable_Exposition` asserts it with a
regular expression, because **a Prometheus server that cannot parse the output
shows nothing at all — and the failure is silent**.

### 6.8 The health probes of the four tiers

| Tier | Liveness | Readiness | The container health check |
|---|---|---|---|
| **API** | `/health/live` | `/health/ready` — 503 when MongoDB is unreachable or a required index is missing | `/health/ready` |
| **Web** | `/health/live` | `/health/ready` — 503 when the API does not answer | `/health/live` |
| **OCR** | `/health/live` | `/health/ready` — 503 until the model is loaded | `/health/ready` |
| **MongoDB** | the `ping` command | the `hello.isWritablePrimary` check | `service_healthy` |

**The Web tier uses the liveness probe on purpose.** It is stateless: it holds
no session state of its own, the API holds the data and the cookie holds the
token. A failure of the API is a **degraded** tier, not a dead one — the pages
still render and show the error to the user. Restarting the container would not
fix an API that is down, and the readiness probe (503) already stops the
platform from routing new traffic to it.

---

## 7. The bug that the observability work uncovered

### D-02 — The MongoDB connection string was read before the configuration was complete

**Severity:** Medium-High (the application crashes with an opaque driver error)
**Found by:** `ObservabilityEndpointTests` — the first test that started the
API host with a MongoDB configured only through the test host.

**The symptom.** The test host adds its configuration through
`builder.ConfigureAppConfiguration(...)`. But `Program.cs` read the connection
string at the **top level** of the file — and the top level of `Program.cs` runs
**before** `builder.Build()`, which is when the host builder's configuration
sources are applied.

The committed `appsettings.json` carries `"ConnectionStrings": { "MongoDb": "" }`
— an empty placeholder, because the real value is a secret. So the empty
string won, and the application died with:

```
MongoDB.Driver.MongoConfigurationException : The connection string is not valid.
   at MongoDB.Driver.MongoClientSettings.FromConnectionString(String connectionString)
   at Program.<Main>$(String[] args) in SRC\UserManagement.Api\Program.cs:line 225
```

**Why this is more than a test problem.** The same thing happens in production
whenever the connection string comes from a source that the host builder adds
— a **user-secret**, an **environment-specific `appsettings.{Environment}.json`**,
or a **secret store** wired through `ConfigureAppConfiguration`. The
application would refuse to start, with an error that names the *driver* and not
the *configuration*, and the fix would be a guessing game.

**The fix** — the value is read **inside** the registration lambda, so it is
resolved when the client is first used, i.e. after the whole configuration is
in place:

```csharp
builder.Services.AddSingleton<IMongoClient>(sp =>
{
    var mongoConnectionString =
        Environment.GetEnvironmentVariable("MONGODB_URI")
        ?? builder.Configuration.GetConnectionString("MongoDb");

    // An empty or blank value means "not configured".
    if (string.IsNullOrWhiteSpace(mongoConnectionString))
    {
        throw new InvalidOperationException(
            "The MongoDB connection string must be configured. Set the environment variable " +
            "'MONGODB_URI' or the configuration key 'ConnectionStrings:MongoDb'.");
    }

    // ...
});
```

Now an empty value produces the **actionable** message instead of a driver
exception, and a value that comes from any configuration source is found.

### D-03 — The file storage was rooted at a hardcoded Windows path

**Severity:** Medium
**Found by:** the cross-platform audit of this phase.

`appsettings.json` carried:

```json
"FileStorage": { "RootPath": "D:\\AppData\\UserManagement" }
```

A path that does not exist in a Linux container. The application does not
crash — `LocalFileStorage` calls `Directory.CreateDirectory(RootPath)`, which
would **create** `D:\AppData\UserManagement` on the drive, or fail with a
permission error on a container that has no `D:` drive. Either way, the images
of the identity documents would land somewhere unpredictable.

The path is now **relative and portable**:

```json
"FileStorage": { "RootPath": "AppData/UserManagement" }
```

`Path.GetFullPath` resolves it against the working directory of the process,
which is `/app` in the container — and the compose file mounts a volume
exactly there:

```yaml
environment:
  FileStorage__RootPath: "/var/lib/usermanagement/files"
volumes:
  - api-files:/var/lib/usermanagement/files
```

So the local run and the container run both work, and the container run
**persists** the images in a named volume instead of in the layer of the
container (which would be lost on every `docker compose down`).

---

## 8. The documentation

**Audit finding:** P1-02 — *"docs/SRS.md still describes SQL Server + EF
Core"*.

The SRS is the specification of record. It stated `Database | SQL Server`,
`ORM | Entity Framework Core 10, Code-First, Migrations`,
`ConnectionStrings:Default | SQL Server`, and an architecture diagram with
`+---- SQL Server`. The implementation has been on **MongoDB** since the
migration documented in `docs/MongoDB-Migration.md`.

### 8.1 What was changed

| Section | Before | After |
|---|---|---|
| §1.2 Phạm vi | "SQL Server và Entity Framework Core" | "**MongoDB 7** và lớp truy cập dữ liệu dạng repository (không dùng ORM)" |
| §1.3 Người sử dụng | "phiên bản demo chưa có xác thực và phân quyền" | the JWT/cookie model of Phase 1, and the HTTPS + CORS requirement |
| §2 Công nghệ | `SQL Server`, `EF Core 10, Code-First, Migrations` | `MongoDB 7 (replica set)`, `Repository pattern`, + Playwright, GitHub Actions, Prometheus |
| §3 Kiến trúc | the diagram ends at `+---- SQL Server` | the diagram shows MongoDB, Cloudinary and the OCR service; principle 8 changed from `Controller → Service → DbContext` to `Controller → Service → Repository`; two principles added (the queries live only in the repository; the filters are always parameterised) |
| §6 Bảo mật | "Demo không có đăng nhập/phân quyền", "Dùng EF Core truy vấn có tham số" | the JWT/cookie model, the RFC 9457 error contract, "Dùng truy vấn có tham số ở tầng repository", and a new rule: **the metrics and the logs must not contain personal data** |
| §7 Cấu hình | `ConnectionStrings:Default \| SQL Server` | `ConnectionStrings:MongoDb` + `MongoDb:*`, `Auth:JwtSigningKey` (mandatory), `Ocr:BaseUrl`, `Cloudinary:*`, `RateLimiting:*` |
| §9 Tiêu chí nghiệm thu | "Tạo database mới được bằng EF Core Migrations" | "Database mới được tạo bằng cách khởi tạo index trong `MongoIndexInitializer`", + "Build thành công trên **cả Windows và Linux**", + the health/metrics endpoints |
| §9.3 Bảng thay đổi | `1.3 \| Api → SQL Server + Cloudinary` | the same cell now records the later change: `→ *(sau Phase 2/6: Api → MongoDB + Cloudinary)*` |

**The acceptance criterion of the audit was** *"no SRS section claims SQL Server
or EF Core; a grep for `SQL Server|EF Core` returns nothing outside the
migration history."* The only two remaining occurrences are the historical
comparison in the change table of §9.3 and the phrase "tương đương vai trò của
EF Core Migrations trong bản gốc" — both are **migration history**, both are
deliberate.

---

## 9. The tests of this phase

`tests/UserManagement.Api.Tests/Phase8/` — 21 tests.

### 9.1 The registry (13 tests)

| Test | What it proves |
|---|---|
| `A_Counter_Renders_The_Prometheus_Text_Exposition_Format` | the format is the one a Prometheus server parses |
| `A_Gauge_Renders_Its_Current_Value` | the gauge renders its value |
| `A_Gauge_With_A_Callback_Is_Read_At_Scrape_Time` | the callback is read at the scrape, not at the creation — otherwise the value would be frozen |
| `A_Broken_Gauge_Callback_Does_Not_Break_The_Scrape` | a broken gauge is a missing value, not a broken endpoint |
| `A_Histogram_Renders_The_Buckets_The_Sum_And_The_Count` | the buckets are cumulative and the `+Inf` bucket is the total |
| `The_Exposition_Ends_With_A_Newline` | the format **requires** a trailing newline — a scraper that reads the last line of a file without one drops it silently |
| `A_Counter_With_Labels_Renders_Them` | the labels render |
| `The_Labels_Are_Sorted_So_The_Order_Does_Not_Matter` | the two calls land on the **same** time series — otherwise the counter would be split in two and the total would be wrong |
| `A_Label_Value_Is_Escaped` | a quote or a backslash in a label would break the format |
| `A_Counter_Under_Concurrency_Loses_Nothing` | 2 000 concurrent increments → exactly 2 000 |
| `A_Histogram_Under_Concurrency_Loses_Nothing` | 2 000 concurrent observations → exactly 2 000 |
| `The_Metric_Set_Of_The_API_Contains_No_Personal_Data` | the metric **names** carry no personal field |
| `The_Default_Labels_Of_The_API_Are_A_Closed_Enumeration` | the middleware uses the route **template**, not the path |

### 9.2 The endpoints (8 tests)

| Test | What it proves |
|---|---|
| `The_Metrics_Endpoint_Is_Anonymous` | a scraper has no session |
| `The_Metrics_Endpoint_Answers_With_The_Prometheus_Content_Type` | `text/plain; charset=utf-8` |
| `The_Metrics_Endpoint_Answers_With_A_Parseable_Exposition` | every line matches the exposition grammar |
| `The_Metrics_Endpoint_Exposes_The_Metrics_Of_The_Plan` | the seven metrics the plan names are all there |
| `The_Metrics_Endpoint_Counts_The_Requests_That_Went_Through_It` | the counter moves |
| `The_Metrics_Endpoint_Holds_No_Personal_Data` | a user id in the path and a token in a header are **not** in the output |
| `The_Liveness_Endpoint_Answers_Without_Any_Dependency` | the liveness probe never fails on a broken dependency |
| `The_Readiness_Endpoint_Answers_With_A_Status` | the readiness probe always answers — 200 or 503, never 401 |

---

## 10. How to re-run the verification

```powershell
# 1. MongoDB as a replica set
mongod --replSet rs0 --dbpath C:\data\mongodb
# then, once: mongosh --eval "rs.initiate()"

# 2. The suites
$env:MONGODB_URI="mongodb://127.0.0.1:27017/?replicaSet=rs0"
$env:MONGODB_TEST_URI="mongodb://127.0.0.1:27017/?replicaSet=rs0"

dotnet test tests\UserManagement.Api.Tests\UserManagement.Api.Tests.csproj --nologo -v q
dotnet test tests\UserManagement.Web.Tests\UserManagement.Web.Tests.csproj --nologo -v q

# 3. The observability tests alone
dotnet test tests\UserManagement.Api.Tests\UserManagement.Api.Tests.csproj --filter "FullyQualifiedName~Phase8"

# 4. The metrics, live
$env:MONGODB_URI="mongodb://127.0.0.1:27017/?replicaSet=rs0"
$env:Auth__JwtSigningKey="<a key of at least 32 characters>"
dotnet run --project SRC\UserManagement.Api --urls http://127.0.0.1:5199
# then, in another shell:
curl http://127.0.0.1:5199/metrics
```

---

## 11. The files of this phase

### New

```
.github/workflows/ci.yml                                  ← the CI pipeline
docker-compose.yml                                        ← the whole stack
SRC/UserManagement.Api/Dockerfile                         ← the API image
SRC/UserManagement.Api/.dockerignore
SRC/UserManagement.Api/Observability/MetricsRegistry.cs   ← the Prometheus registry
SRC/UserManagement.Api/Observability/ApiMetrics.cs        ← the metric set
SRC/UserManagement.Api/Middleware/RequestMetricsMiddleware.cs
SRC/UserManagement.Api/Data/Mongo/MongoCommandMonitor.cs  ← the database timing
SRC/UserManagement.Web/Middleware/CorrelationIdMiddleware.cs
SRC/UserManagement.Web/Http/CorrelationIdPropagationHandler.cs
services/paddleocr/.dockerignore
tools/gen_requirements.py                                 ← regenerates the pinned hashes
tests/UserManagement.Api.Tests/Phase8/MetricsRegistryTests.cs        (13 tests)
tests/UserManagement.Api.Tests/Phase8/ObservabilityEndpointTests.cs  (8 tests)
```

### Changed

```
UserManagement.slnx                          ← the case of the paths
tests/UserManagement.Api.Tests/UserManagement.Api.Tests.csproj      ← SRC
tests/UserManagement.Web.Tests/UserManagement.Web.Tests.csproj      ← SRC
tests/UserManagement.Web.Tests/AssetHygieneTests.cs                 ← the case-tolerant lookup
tests/UserManagement.Web.Tests/Infrastructure/BrowserTestHarness.cs  ← the case-tolerant lookup
tests/UserManagement.Web.Tests/Infrastructure/LiveOcrTestHarness.cs  ← the case-tolerant lookup
SRC/UserManagement.Api/Program.cs             ← the metrics endpoint, the middleware, the JSON log, the MongoDB fix
SRC/UserManagement.Api/Ocr/PaddleOcrClient.cs ← the OCR metrics
SRC/UserManagement.Api/appsettings.json         ← the portable FileStorage path
SRC/UserManagement.Api/appsettings.Development.json ← the portable FileStorage path
SRC/UserManagement.Web/Program.cs             ← the health endpoints, the JSON log, the correlation id
SRC/UserManagement.Web/Dockerfile             ← multi-stage, non-root, health check
services/paddleocr/Dockerfile                 ← non-root, hash-checked install
services/paddleocr/requirements.txt           ← the exact versions + the real hashes
.env.example                                  ← the docker-compose variables
docs/SRS.md                                   ← the MongoDB sync
```

### The output

```
docs/PHASE-8-DEVOPS.md      ← this file
```

---

## 12. Summary

| | |
|---|---|
| **Cross-platform** | the `SRC`/`src` case bug fixed in the solution, both test projects and the three runtime lookups; a CI step that fails on a regression; the hardcoded `D:\` file-storage paths replaced with portable ones |
| **Docker** | 3 images (the API had none), all non-root, correct health checks, resource limits, a secret scan, hash-checked Python dependencies, and a compose file that runs the whole stack |
| **CI/CD** | a 5-job pipeline: build on Linux **and** Windows, the .NET tests against a real replica set, the Python tests, the Docker builds, the quality checks — and **no automatic deployment** |
| **Observability** | 15 metrics on a `/metrics` endpoint in the Prometheus format, a structured JSON log, the correlation id spanning Web → API → OCR, 4 health probes |
| **Documentation** | the SRS no longer claims SQL Server or EF Core |
| **Defects found** | 3 (D-01: the case-sensitivity bug; D-02: the MongoDB connection string read before the configuration was complete; D-03: the hardcoded Windows file-storage path) |
| **Tests** | 21 new, 589 total (544 .NET + 45 Python), all passing |
