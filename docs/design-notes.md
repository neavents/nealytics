# Design notes

The engine's source carries no comments. This is where the reasoning behind its less obvious
choices lives instead, grouped by the part of the engine it explains. The [README](../README.md)
covers what each feature does; this file covers why it is built the way it is.

## Startup and configuration

**The schema file is one more configuration provider, not a second system.** A deployment with a
dozen dimensions and a dozen measures would need seventy-odd indexed environment variables, which
nobody can review. `TelemetryEngine:SchemaFile` adds a JSON file to the same `IConfiguration`, and
the environment provider is added again after it, so the precedence stays the expected one: the
file beats `appsettings.json` and an environment variable still beats the file.

**The registries are built eagerly, before anything takes traffic.** An invalid declaration throws
while they are built, and a refused boot is the only safe answer. Resolving them lazily would let
the service report healthy and then fail one request at a time.

**The engine ships with no dimensions.** `Dimensions` is empty in `appsettings.json` on purpose.
Everything a deployment collects comes from its own configuration, which is what keeps the engine
free of any one product's vocabulary.

**An unset `CorsAllowedOrigins` is logged at boot.** The default accepts any origin, which suits
getting started and does not suit a deployment, and an unset value looks identical to a deliberate
one from outside.

**Globalisation is invariant.** The engine holds no culture sensitive text handling and parses
with the invariant culture explicitly; casing rules for a particular language belong to the
producer. Turning invariant globalisation off would add about 30 MB of ICU data for behaviour
nothing in the engine asks for.

**Reflection based JSON is switched off.** Every serialised type goes through the source generated
`TelemetryAotContext`, and `JsonSerializerIsReflectionEnabledByDefault=false` keeps it that way and
keeps the trimmed size down.

## Ingestion

**One bad element never fails a beacon batch.** `navigator.sendBeacon` cannot retry and its caller
cannot react, so refusing the other events in the batch costs far more than it protects. Every
refused element is counted in `nealytics_events_rejected_total`, because a silent skip lets a client
lose every event of one shape while seeing only `204`s.

**Undeclared keys are dropped per field, never per event.** Losing a whole session because one key
was misspelled is far worse than losing one field. The drop is counted and logged by name, with at
most eight names per log line so a hostile payload cannot flood the log. `/track` callers are
server side code that can act on it, so they also get the dropped names in a response header, and
the event is still accepted without the field.

**Sanitising happens before the WAL append,** so a replay cannot reintroduce a key the registry
rejected: the log on disk and the declared schema stay one story.

**The names reported as dropped come from the removal itself.** `/validate` and the response
headers report what the sanitizer actually removed rather than recomputing it. Two implementations
of "is this declared" would be two things to keep in step, and the one a caller reads would not be
the one that decided what was stored.

**`/validate` runs every check `/track` runs,** including the project pin, or a dry run could
report "accepted" for a payload the real endpoint refuses. A refusal names the field that stopped
it and the whole required set, so wiring a producer up takes one round trip rather than one per
missing field.

**Rejection reasons travel in a header.** `X-Nealytics-Rejected` keeps a `400` a plain `400` to
anything parsing status codes while a person running curl still learns which check refused it. The
reason is a closed set, so as a metric tag it cannot become an unbounded cardinality dimension.

**The body limit is enforced per request, not only by Kestrel.** A chunked request sends no
`Content-Length`, so the up front check has nothing to read; before the limit was counted while
reading, a chunked request well over the limit was answered `202`. Kestrel's
`MaxRequestBodySize` is server configuration that another host ignores and a test without Kestrel
never sees, so `LengthLimitedStream` makes the bound a property of the endpoint. It throws rather
than returning a short read, because a truncated body would surface as malformed JSON and be
reported as the wrong bug. The resulting exception maps to `413`, never to a `5xx`.

**Only the far future is rejected as a timestamp.** A backfill is legitimate and a device hours
behind is ordinary, but a year 3000 row is a broken clock. It is rejected rather than clamped
because `timestamp` is the partition key: one such row creates a partition dated centuries out
that retention never expires. The comparison uses the same reading the insert uses (the raw value
taken as UTC, without conversion), so a row cannot pass the check and land in a partition the
check would have refused.

**The project pin is checked after the shape checks,** because "which project" is only a
meaningful question once there is a `projectId`. A pin binds a key to a project and never to a
tenant: one key legitimately writes many tenants when a single edge worker serves all of them.
Keys without a pin keep the permissive behaviour, so a deployment can adopt pins one key at a time
instead of all at once, and a pin for a key that is not accepted at all refuses the boot, since
dead security configuration reads as a control that is in force.

**Device, OS, browser and country are derived at the edge,** from the User-Agent and the edge's
request metadata, never sent by the client, so a caller cannot forge them and they cost the page
nothing.

**`seq` orders events within a session, never `timestamp`.** Client clocks are unreliable, badly so
on cheap devices; `seq` is monotonic per session from 0.

**Traffic is flagged, never dropped.** `traffic_class` is `normal`, `bot` or `internal`, and reads
count `normal` unless asked otherwise. Anything the edge did not classify is stored as `normal`: an
empty value would become its own group and fall outside the default filter. When someone disputes
a figure, `traffic=all` on the raw rows is the only way to answer.

## Batch writing

**The column list is written down once.** `TelemetryColumnLayout` holds core columns followed by
active dimensions and measures in registry order, which is configuration order and therefore
stable across restarts. The INSERT's column names and the value dictionary handed to the driver
are both derived from it. Built separately they could disagree, and a misaligned column does not
throw: it writes tenant ids into the browser column and reports success.

**Each dimension owns a typed, pooled buffer.** The engine cannot have a field per dimension
because it does not know their names, so each buffer knows its ClickHouse type and how to parse
the wire string. Reference typed arrays are cleared when returned to the pool, because a pooled
`string[]` handed to a later batch without clearing leaks one tenant's ids into another tenant's
rows. `TelemetryColumnBuffers` owns every array for one batch, so rent and return cannot drift
apart.

**Absent and empty become `NULL` for a nullable dimension,** since an empty string would become its
own group meaning "we did not receive this". `LowCardinality` columns store an empty string
instead, which keeps a `GROUP BY` total, the same choice the core device, OS, browser and country
columns make.

**A value that fails to parse is counted and written as `NULL`; the batch still commits.** One
unparseable cell must not cost the other events in the batch, and beacons cannot retry.

**The registry drives the buffers, never the payload's keys.** A WAL record written before a
dimension was retired simply is not read for that column, rather than widening the insert to a
column that may not exist.

**`ingested_at` is the server's clock,** stamped at insert rather than accepted from the caller, so
client clock skew is measurable against it.

## Connection pool

**A connection that failed a command is discarded, not returned.** When ClickHouse restarts or
goes read only, connections opened before keep reporting `Open` and only fail on the next command.
Returning them by state hands a dead connection to the next retry, so a blip that resolved itself
in seconds kept failing every retry until the process restarted. Throwing away a healthy
connection costs one reconnect; keeping a dead one costs every batch after it.
`PooledClickHouseConnection` is a struct holding its discard flag by reference, so a discarded copy
is the same discard the disposal sees.

**Idle connections are recycled by age.** ClickHouse closes a connection idle past
`idle_connection_timeout` (3600 seconds by default) without logging anything, and the client keeps
reporting `Open`. Discarding on failure alone costs one failed insert per dead connection: with a
pool of 16, five retries per batch and backoff between batches, that was fifteen consecutive
failures over four minutes, indistinguishable from an outage while `/health` and `/ready` stayed
green, because a `SELECT` takes a different path from the columnar writer. Age is checked first and
state second, since state cannot answer the question. The age is measured with
`Stopwatch.GetElapsedTime`: a `Stopwatch` tick is not a `TimeSpan` tick, and comparing the two
made every connection look a hundred times older, recycling the pool on every acquire.

## Schema reconciliation

**The reconciler exists because `clickhouse-init.sql` runs once.** It is mounted into
`docker-entrypoint-initdb.d`, so it runs against an empty data volume and never again. A deployment
that already has data never sees it, and it cannot know a deployment's dimensions anyway. The
reconciler adds core columns idempotently and creates declared columns at startup, before the batch
writer takes traffic, because a missing column rejects entire batches. The core column list in the
reconciler and in `clickhouse-init.sql` describe the same table and are kept in step;
`CoreColumnAgreementTests` checks that they agree.

**There is no lock.** `ADD COLUMN IF NOT EXISTS` is idempotent, so replicas racing converge, and
replicas of one deployment read the same configuration, so they cannot disagree about a type. Two
different configurations deployed at once is a deploy error, which the type check turns into a
refused boot.

**Two kinds of failure get two answers.** A declared type that contradicts the column, or a column
holding data nobody declared, is a disagreement between configuration and storage; restarting
will not change it, so the boot is refused. Failing to reach ClickHouse is transient, and refusing
to start would take analytics reads down because the write path could not be widened, so that is
logged loudly and the service comes up.

**An undeclared column holding data refuses the boot.** Without that rule, deleting one line of
configuration leaves the column and its data in place while new writes for it are dropped and the
query API stops offering it: a hole starts in the data at the moment the chart that would show it
goes blank. Retiring is an explicit act for the same reason. An undeclared column with no data is
left alone; the engine never drops a column.

**Types are compared against what ClickHouse reports.** Each configured type maps to the exact
string `system.columns.type` returns, read from a probe table rather than guessed, and whitespace is
normalised before comparing. A value that merely looks right would turn every boot into a spurious
refusal. The raw strings are what gets logged.

**Reserved names cannot be declared.** A dimension named after a core column would generate DDL
that fails obscurely or shadows the column, and a duplicate name would produce two buffers writing
one column. `metadata_json` is reserved while it exists, because `ADD COLUMN IF NOT EXISTS` on it
would silently do nothing.

**The object id index is added in place.** Adding the bloom filter index is metadata only and
idempotent, including on a nullable column. Existing parts stay unindexed until their next merge, so
it speeds up recent data first, which is what drilldowns mostly ask about. `object_id` is in no
part of the sort key, so without the index a single object report reads every granule in range.

**Event type names in retention rules are checked by shape.** Event types are never declared, so
there is no registry to check a name against, and the name is interpolated into DDL. The pattern
admits no quote, backslash, whitespace or semicolon, and is more permissive than the dimension
pattern because a deployment's event names may be camelCase or dotted.

**Retention is read back the way ClickHouse stores it.** `INTERVAL 30 DAY` comes back as
`toIntervalDay(30)` and the `DELETE` keyword is dropped as the default, so both spellings are
parsed, and only within the TTL clause so a column default elsewhere cannot be read as a rule. The
live rules are compared with the configuration as a set: clause order means nothing to ClickHouse,
and a reconciler that reports drift on every boot trains people to stop reading the log.

**A per event type retention longer than the base is refused.** ClickHouse evaluates every TTL
clause independently and any match deletes, so the shortest applicable rule wins wherever it is
written. A 365 day rule under a 90 day base deletes at 90 days while the configuration, the review
and the log all say a year; this was verified with a 100 day old row the longer rule did not save.

**Column names in the population census are interpolated** because they come from
`system.columns`, the database's own catalogue, never from a caller, and ClickHouse has no
parameter form for an identifier. They are quoted with backticks.

## Reading

**Caller strings never reach SQL as identifiers.** ClickHouse has no parameter form for an
identifier, so a `groupBy` column must be text in the statement. `QueryColumns` uses the caller's
string only as a dictionary key and returns the canonical instance it already held; a request such
as `groupBy=x; DROP TABLE` matches no key and becomes a `400`. Every value is a bound parameter.
Measure columns and aggregate functions are resolved the same way, from the registry and a closed
map. `event_id` and `metadata_json` are not groupable: one is unique per row and the other is what
typed columns exist to avoid. The traffic class parameter resolves to the stored instance for the
same reason, even though it is bound.

**The query allowlist, ingest and the reconciler share one registry,** so they cannot drift.
Retired dimensions are absent from the allowlist by construction.

**One filter grammar for every read.** `/breakdown`, `/timeseries`, `/active` and the others share
`FilterParser`, so a filter means one thing everywhere. Filters are repeatable and read with
`ToArray`, so a second filter narrows the result instead of overwriting the first and silently
widening it. At most sixteen are accepted, since each adds a clause and a parameter.

**Rows, totals and group counts come from one statement.** Issued separately, each would see a
different set of rows while ingestion continues, so `share` would not sum to what the totals imply
and `truncated` could be computed against a group count the rows never had. `share` is against the
total across all groups, so a capped response's shares add up to less than one, which is the
honest reading of a partial list. Limits are clamped rather than rejected, and the response says it
was capped. `/sessions` follows the same rule: its totals cover the whole range, not the page.

**Exact and approximate counting are both offered.** The table is a `ReplacingMergeTree` read
without `FINAL`, so a WAL replay can leave an event present twice until a merge collapses it;
`exact` counts distinct event ids instead of rows. `uniqExact` holds every distinct value in
memory, which is right for one tenant's week and fails a wide range over many tenants outright;
`mode=approx` uses `uniq` (HyperLogLog, about 1.6% error, fixed memory). Both are opt in so no
existing number moves, and `/breakdown` uses the same spelling as `/active`.

**Every response says how it was counted and where it came from.** `grain` is part of the metric's
definition, since two widgets that both say "visits" while counting at different grains disagree
forever. `source` is `raw` or `rollup:<name>`, because both paths return the same numbers by
construction and nothing else would reveal that a chart changed its data source.

**Endpoint arguments are passed by name.** The request factories take many consecutive optional
strings; passed positionally, `to` once landed in the `traffic` slot and every request setting `to`
got a `400`, while the unit tests, calling the factory directly, passed.

**`/schema` reports measured population separately from declared columns.** A declared dimension no
producer sends reads exactly like one whose tenant had no traffic. When `populationAvailable` is
false the counts are absent rather than zero, because a failed census and an empty column are
different facts. Rollups are reported too, since a client building itself from `/schema` has no
other way to learn that a range must land on a bucket boundary to benefit from one. Grain names are
built in one tested place because they are a wire contract.

## Rollups

**A rollup answers only aligned ranges.** A rollup row is one whole bucket, so answering 12:00 to
18:00 from a daily rollup returns the whole day, a number that is wrong and looks healthy. Both ends
must sit on a boundary, and the routed query then covers `[from, to)`. The rollup path keeps the
raw path's statement shape, totals and group counts, so `share` and `truncated` mean the same thing
on both.

**A session rollup is never a breakdown source.** It has no `bucket` column and does not key on
`event_type`, so the breakdown query against it would not be the same question. Percentiles stay on
raw because a rollup stores only sum, avg, min, max and count states.

**The user metric drops zero groups on the rollup path.** Raw counts users with
`user_id IS NOT NULL` in the `WHERE`, so a group with no known user has no rows and never appears; a
rollup keeps that group with a merged count of zero, which raw would never have returned.

**Rollup keys are normalised.** `AggregatingMergeTree` refuses a nullable sorting key, so a rollup
stores `ifNull(toString(x), '')`, which is exactly how a breakdown renders its key, so the two agree
by construction. Core columns such as `object_id` are groupable in a rollup, or a rollup could not
answer per object reports.

**Session rollups replace a scheduled sessionizer.** A job that sweeps sessions idle for thirty
minutes has to be rerun for late arrivals and still leaves a hole when one lands after the rerun.
A materialized view into an `AggregatingMergeTree` is always current: a late event is another
partial state that merges in, and "session ended" is `maxMerge(timestamp)`. A session rollup keys on
a plain `event_date`, because a partition key must be a function of the `ORDER BY` columns and
`min(timestamp)` is an aggregate; a session crossing midnight is stored as two rows and regrouped by
`session_id` at read time, which `minMerge`/`maxMerge` recombine (a 23:50 to 00:05 session reads back
as one 900 second session). It does not key on `event_type`, or a session touching five event types
would become five rows with durations per event type. Bounce is answered at read time from
`uniqExactMerge(event_types)` rather than frozen into a flag, so its definition can change without
rebuilding the table.

**`/sessions` reads a session rollup only when it is exact.** Both ends of the range must sit on
midnight, and the rollup must filter no event types, since one built over a subset holds only those
rows and its per session event count is not the session's. Without a matching rollup, raw is the
answer rather than a fallback.

## Telemetry about the engine

**Every discard is counted.** `nealytics_unknown_dimensions_dropped_total`,
`nealytics_dimension_values_rejected_total` and `nealytics_events_rejected_total` exist because
data that vanishes without a trace is the failure the declared schema exists to end: an edge that
answers `204` while discarding events leaves no evidence except a table that stops growing.

**Logs need their own exporter and the same service name.** Traces and metrics go through the
OpenTelemetry SDK; logs go through Serilog's OTLP sink, which builds its own resource. A service
name set in one pipeline and not the other files the logs under `unknown_service`, delivered and
attributed to nothing. Serilog owns the pipeline outright, so there is no second logger provider to
forward to.

**The OTLP protocol is resolved, not inherited.** The SDK's default is gRPC on `localhost:4317`,
which inside a container posts to nothing, silently, since the exporter retries in the background
and logs at debug. Serilog's sink reads `OTEL_EXPORTER_OTLP_PROTOCOL` only after its configuration
callback runs, so a deployment that sets the endpoint alone falls back to gRPC against an
HTTP/protobuf port. The port is the one fact that cannot disagree with the endpoint, so the log
exporter infers from it when no protocol is set. A `service.name` resource is set on every signal,
because observability backends group by it and a span without one cannot be attributed.

**Framework log levels are applied to Serilog.** `Logging:LogLevel` in `appsettings.json` does
nothing on its own when Serilog owns the pipeline. Before it was read explicitly, ASP.NET Core wrote
four Information lines per request; a benchmark at 20k requests a second produced 80k log lines a
second and a 7.7 GB file in minutes, all of it formatted on the hot path.

## Build and CI

**The binary is self contained, not compiled ahead of time.** The README's "Why it is not compiled
ahead of time" section has the history.

**The smoke test runs the real binary.** It is the only CI job that publishes, runs the result
against a real ClickHouse and asserts that a row carrying every declared column type was committed,
then calls every read endpoint. Releases are verified this way before they are packaged, and the
released tarball is that exact binary rather than a second build from the same inputs: three
releases once shipped a binary that answered `202`, passed `/health` and `/ready`, and stored
nothing. Every job carries a timeout so a hung job fails rather than spending the default six hours.

**ClickHouse is pinned, not `latest`.** CI, the test and benchmark compose files and the example
compose file run the version deployments run, so a ClickHouse release cannot turn the build red, or
break a fresh `docker compose up`, between two commits that changed nothing. That happened with
26.9, which defaults `network_compression_method` to ZSTD while the client library reads only LZ4.
Moving the pin forward is a deliberate change with the suites run against the new version.

**The benchmark's ClickHouse uses ports 9100 and 8223.** The integration suite and the smoke test
use the default ports and finish with `docker compose down -v`, so a benchmark sharing them would
destroy whatever else is running.

**The container image uses `Nealytics.Engine --healthcheck`** for its `HEALTHCHECK`; `HealthCheckCliRunner` probes the local `/health` endpoint over `SocketsHttpHandler` without booting Kestrel or runtime services, keeping `curl`/`libcurl`/`apt` out of `runtime-deps:10.0`.

## Tenant sets, scoped keys and stitching

**A set is a subquery, not a list in the token.** The token names an attribute and a value; the
query filters `tenant_id IN (SELECT tenant_id FROM tenant_attributes FINAL ...)`. ClickHouse builds
that set before reading and uses it against the primary key, so a thousand-tenant set prunes like a
single tenant does, and the token stays the same size whether the set holds two tenants or ten
thousand. Membership is read at query time, so moving a tenant takes effect on the next query.

**Grouping by an attribute uses `transform` over one scalar subquery.** The attribute map is built
once per query as two aligned arrays and applied with `transform`, which hashes the keys. A join
would do the same work per block, and a `Map` lookup is a linear scan per row.

**Group rollups attribute at insert.** Their view joins each inserted block to `tenant_attributes`,
which is what makes them small. The price is that history keeps the attribution it was written
with; the README says so where the option is declared, because the raw path does not behave that way.

**New response fields are omitted when null.** The HTTP serializer does not inherit the source
generated context's `WhenWritingNull`, so each field added for a new feature carries its own
`JsonIgnore` condition. A deployment that uses none of the new features gets byte-identical responses.

**A public key's timestamp is replaced, not refused.** Refusing it loses the event, and a browser
whose clock is wrong is ordinary. Replacing it with the arrival time keeps the event and takes the
power to backdate away from anyone holding a key that was published in a page.

**Stitching reads links from the alias events at query time.** A table maintained by a view would
need rebuilding whenever a late alias arrived; the alias events already sort first by project,
tenant and event type, so reading them per query is a narrow range scan, and the latest link per
session wins without any bookkeeping.

**Sessionless server events store `''`.** Session metrics count it as one session. Filtering it out
would change the definition of every rollup view and so mark every existing rollup as drifted.
## Named metric execution

Named metric declarations compile at startup into a bounded immutable registry. The query slice
resolves only those definitions, uses existing authenticated scope and typed filter contracts,
and reads raw data. Its exclusive end boundary is explicit; legacy callers retain the previous
inclusive boundary. Numeric strings preserve large integer/decimal results, integer sums widen
before aggregation, and empty sums explicitly coalesce to zero after nullable widening.
Timestamp parameters explicitly use the driver's DateTime2 representation to retain fractional
seconds and the full supported calendar range. See [the operator guide](named-metrics.md),
[C1 scope](packages/c1-named-metrics.md) and [the boundary review](packages/c1-time-boundary-review.md).

## C2 event selection declarations

Event segments compile existing typed filters once at startup, with a bounded immutable catalog.
They select rows for C1 metrics through one optional query parameter; they neither change
ingestion nor persist a materialization. AND composition retains every authorization and metric
scope, and unit safety runs after composition. Tenant-attribute membership declarations are
excluded because they depend on mutable tenant state rather than event fields. Existing numeric
filter comparisons remain Float64; exact integer/decimal predicates require a separate contract.
Schema discovery exposes the original declarations, and the generated response records the
selected segment name. Live editing, OR trees and cross-event cohorts are separate capabilities.

Mutation qualification separates pure managed logic from storage execution. Schema-changing
fixtures run with one worker and early abort disabled: parallel add/drop and cleanup operations
on the shared test table can invalidate fixture cleanup. The two scopes retain the complete
original executable-mutant set and 100% thresholds; ordinary suites and artifact smoke remain
independent checks. Failed/partial reports retain their original source identity.

## C3 saved scalar reports

Reports resolve metric/segment references into an immutable bounded catalog at startup. A
request validates common scope once and checks every field's unit requirements before leasing
a connection. Report field aliases are response metadata; SQL reads values by ordinal and never
uses aliases as physical identifiers. Fixed shared segments combine with caller filters using
the existing AND contract. Tenant and project restrictions stay in the common WHERE clause.

Metrics can declare different event types. Applying the first metric's type to the common scope
would silently remove rows needed by later fields. Reports therefore clear that one-field scope
and bind per-field event-type conditions inside conditional aggregates. The shared expression
builder preserves C1's unconditioned expressions exactly. Count-of-measure uses an explicit
nonnull condition; nullable extrema/averages use OrNullIf and integer sums widen before SumIf.
ClickHouse documents the combinator semantics in its
[aggregate function reference](https://clickhouse.com/docs/reference/functions/aggregate-functions/combinators).

The 16-field ceiling bounds plan and response shape, not scan work. All fields share a raw event
source, one query and one read lease; separate segments, formulas and rollup planning would need
their own contracts. No speed claim follows from query shape. See the
[operator guide](saved-reports.md) for the supported configuration and numeric semantics.

## E1 Kafka durable source ownership

One optional sequential consumer reuses project-local validation and the existing dispatcher.
Automatic offset storage/commits are both disabled; the next partition offset is committed only
after WAL persistence and live handoff. Blocking commits deliberately establish a clear first
adapter contract. There is no performance or capacity claim. A later batching/parallelism change
must preserve contiguous per-partition durable prefixes, rebalance ownership and bounded buffers.

Kafka offsets and ClickHouse/WAL transactions are not atomic. A failed/uncertain commit can
re-read a durably accepted record into a new WAL identity. This is at-least-once ingestion and
cannot qualify C8's append-only/unique-source assertion, so that optimization combination fails
at startup. A supplied eventId cannot stand in for durable source deduplication.

The consumer observes both application shutdown and its worker token. Custom handoff can be
cancelled by application shutdown before BackgroundService.StopAsync cancels the worker token;
that ordering is a normal shutdown path. Close/dispose still own native cleanup. A completed
handoff can have an explicit commit race with shutdown; checking cancellation immediately before
a network commit cannot make the two atomic. Incomplete handoffs are never committed.

Poison records and dependency failures stop the host instead of inventing an implicit discard,
retry or quarantine policy. Failure diagnostics expose a fixed stage and source position; raw
upstream exceptions are not attached. Topic/group security, broker retention and manual source
repair remain explicit operator choices. Native redist and managed licenses are embedded in the
single-file artifact and retained verbatim in the repository's licenses directory.

## E2 bounded NDJSON framing and receipts

Complete lines parse directly from buffered input. Incomplete lines transfer to one bounded,
lazily rented byte buffer while their pipe fragments are consumed. Retaining incomplete segments
until a delimiter arrives can deadlock if a producer's pause threshold is below the permitted line
length. Pooled ownership is returned with clearing even if reading/completion fails or the
consumer exits early. Oversized input releases its pipe buffer before yielding the rejection.

The importer applies the pinned project's gate/sanitizers, then shares WAL normalization,
persistence and handoff. A caller token governs pre-admission and further reads; application
shutdown governs admitted persistence/handoff on both execution paths. Accepted-prefix offsets
count decoded UTF-8 bytes and line endings only after completed durable handoff. They are request
receipts, not durable job/checkpoint identities. Missing receipts require reconciliation rather
than automatic chunk retries or an exactly-once assumption.

One explicit import concurrency policy composes with global write/byte admission without changing
track/beacon endpoints. It has no queue. Import settings and route existence are frozen at startup;
no physical schema, persistent job state or optional service framework is added. Native backend
defaults and the owner's measurement stop remain unchanged.

## Compiled external source mapping

E3 shares a pure mapping feature between Kafka and NDJSON rather than adding a general plugin
runtime. Startup copies bounded field declarations into literal object paths and permitted targets.
Mapping directly constructs the existing envelope; no intermediate rewritten JSON document,
runtime code generation or new serialization dependency is needed. Materialized value UTF-8 bytes
share the adapter's existing line/message cap, including repeated values and defaults.

Identity/time remain explicit source data. Fixed envelope fields accept strings; custom dimensions
and measures additionally accept JSON scalar text before normal schema/policy validation. Missing
mapped project/tenant/event text stays empty for ordinary ingestion rejection. Unmapped source
fields cannot set internal delivery identity or select a different project mapping. Invalid Unicode
decoding produces a safe mapping error rather than an unstructured HTTP storage failure.

NDJSON chooses its declaration using the already authenticated server key's pinned project and
retains original source offsets. Kafka keeps its existing handoff/commit ownership. WAL records
hold the mapped envelope, so replay never applies a later mapping to acknowledged records; an
uncommitted Kafka replay can observe a new declaration after restart and requires operator review.
Durable source identities, retry/deduplication, import jobs and live mapping changes need separate
contracts. This package does not change persistent formats or backend defaults.

## D1 import checkpoint ownership

The caller supplies stable source/job/chunk identities and submits complete bounded decoded
chunks. Buffering one chunk before admission permits hashing its exact original bytes before
looking up a confirmed retry. It is opt-in and separately serialized; E2 streaming and ordinary
track/beacon stay independent. Existing WAL I/O selection remains internal and unchanged.

The manifest and WAL do not share a transaction. A synchronized processing marker precedes the
import callback; a synchronized atomic replacement records its confirmed receipt afterwards.
Unconfirmed markers recover as needs_reconciliation. This avoids treating a crash after a WAL
append as permission to append the same source again. It does not provide automatic resume of
an ambiguous prefix or general source deduplication. A metadata fault latches only the job service
until restart, because a failed directory synchronization can have published a newer manifest
than the in-memory snapshot. Recovery trusts only validated on-disk state.

Manifests contain no source bodies/credentials. Size, history count, versions, checksums, identities
and progress relations are validated before recovery; temporary replacements cannot manufacture
a receipt. File/directory synchronization and exclusive ownership reuse the existing WAL platform
boundary. A frozen ingestion fingerprint fences new chunks across mapping/schema/limit changes,
while confirmed receipts remain accessible. No eviction/deletion policy is implied: terminal
history consumes the configured job cap until a separately designed retention workflow exists.

D1 published qualification also restores a checksummed processing-marker fixture while the engine
is stopped, then verifies that actual Linux startup fences it from replay. This is a recovery
fixture, not evidence of an abrupt-crash timing window. File-level fault tests separately inject
prepare/final write, flush, rename and directory-sync failures around real manifest storage.

Mutation review strengthened checks for exact chunk/source boundaries, callback-reader completion,
native lease ownership independent of managed file sharing, lease flush and parent-directory
synchronization, read-only manifest recovery, maximum padded manifests and stable mapped contract
vectors. Endpoint metadata checks create their own host so startup mutation coverage belongs to
the assertion that inspects it. A negative source length is already rejected by the nonnegative
confirmed cursor and its upper source bound; the redundant explicit disjunct was removed without
changing accepted states. Manifest serialization now uses a named 8,127-byte payload bound with
ordinary bounded writer reservations, rather than unused expanded encoding scratch space. The
65-byte checksum header brings the complete file bound to 8,192 bytes.

## E4 bounded S3 source ownership

S3 is an optional named source adapter around D1's existing checkpoint protocol. Operator-owned
endpoint, bucket, key prefix and project declarations prevent a request from selecting a different
resource or credential. A snapshot identity binds the configured resource, key, version, opaque
ETag and length. It is a reproducible resource identifier, not an authorization token or a content
checksum; structural input validation and project authorization remain independent checks.

Exact S3 keys include literal percent signs, repeated slashes and dot segments. Strict UTF-8 byte
encoding and raw URI construction preserve those bytes through signing and HTTP transport. SigV4
uses sorted signed headers and a cleared pooled workspace. Independent signing vectors include
short secrets and session tokens. Redirects, cookies, automatic decompression and proxy discovery
are disabled so transport behavior cannot silently select a different representation or endpoint.

One queue-free source operation owns a bounded pooled response buffer through conditional range
validation and complete-record framing. D1 may make its existing second bounded copy before WAL
admission. Each layer retains disposal ownership on faults, cancellation and rejection; buffers
return cleared. Metadata failures cannot create a checkpoint. Once admission starts, D1 owns the
intent/receipt ambiguity contract. A confirmed retry refetches the original stored chunk length,
even after framing limits change, and D1 checks its byte hash before returning the old receipt.
An unavailable old object cannot be reconstructed from metadata alone.

Mutation review strengthened independently recomputed snapshot validation, exact EOF/range checks,
response disposal, short-secret signing and control-body I/O diagnostics. UTF-8 encoding uses
exception fallbacks without an unused BOM setting; URI construction delegates equivalent default
port normalization to Uri. These simplifications remove irrelevant decisions without reducing
source validation or excluding maintained code from the test scope.

Published qualification must wait for ClickHouse on its network address. The pinned image first
runs a localhost-only initialization server, which can answer a local table query before shutting
down for the real server. A local readiness query could start the engine during that gap and leave
startup schema reconciliation incomplete. The connector scripts now query the same network alias
used by the engine; a delayed-initialization reproduction checks refusal during the temporary
phase and success after network startup. No engine retry/readiness contract is changed by this
fixture correction.

## E5 CSV record and mapping ownership

CSV framing tracks quotes across pipe segments and records the physical comma positions outside
quoted fields. Decoding uses those validated boundaries directly; it does not run a second quote
scanner or build an intermediate JSON row. One bounded pooled raw-record buffer and at most 255
comma offsets are reused per request. The header's frozen ordinal index and current decoded cells
provide a narrow value reader to the existing compiled mapping. Constrained struct readers share
mapping, text-budget and payload construction rules without boxing or a per-row callback closure.

CSV's logical-record budget includes quote syntax, BOM and ending separators; quoted newlines
remain inside the record. The same import concurrency limiter is shared with NDJSON/job/S3 routes,
while ordinary track/beacon retains its independent admission. CSV can be enabled without NDJSON.
Headers validate every referenced column before telemetry admission, but a valid header consumes
source bytes even when no data row follows. Data receipt positions count records, not lines.

A mapping can name undeclared fields; normal dimension/measure sanitization still runs before WAL
serialization. Explicit event identity/time and project policy remain shared requirements. CSV
adds no persisted retry identity, so missing receipts remain ambiguous. Its multiline grammar
cannot be substituted into S3's NDJSON LF framing or D1 raw chunk contract without a separate
header/checkpoint design. No persisted format, mandatory dependency or backend default changes.

Initial mutation review exposed missing independent assertions for byte-level BOM preservation,
per-record parser state, declared-name boundaries, canceled-read progress, source/body ownership
and serialized sanitization. Tests now compare the UTF-8 bytes of preserved BOM content and use a
finite reader that rejects reads beyond completed input. Redundant preamble reset/fallthrough
work was removed: every successfully framed first record has already resolved its preamble state.
Field-boundary reuse also removes the duplicate scanner's redundant closing-quote bounds and its
mutated nonprogress loops. Preliminary/failed qualification attempts remain distinct from final
source evidence; no mutation threshold or maintained responsibility was reduced.

## E6 HTTP resource identity and shared transport

HTTP exports can place selection or credential material in their URL query and headers. Each
source therefore owns a mandatory 32-byte secret identity key from deployment configuration.
A domain-separated keyed digest binds canonical URL and sorted normalized headers; a second
keyed digest binds that selection to the opaque ETag/length. Descriptors contain only the latter
identifier and representation metadata. Structural validation and project authorization remain
independent. Fixed-time identifier comparison does not turn SourceId into an authorization token.

There is no new key file or hidden generation policy. Identical settings/key preserve identity
across restart; resource/header/key rotation fences old snapshots. That deliberate fence covers
credential and signed-URL rotation too, so transparent refresh remains outside this package.
Normal D1 status remains available and an expired old representation cannot be reconstructed.
Startup copies credentials/headers, clears owned binary keys on failure/disposal and returns
serialized secret-bearing buffers cleared. The process configuration still owns immutable secret
strings; deployments must protect their secret configuration as for existing credentials.

S3 and HTTP reuse the concrete socket policy, exact bounded body reader, pooled chunk owner,
NDJSON chunk boundary, authenticated JSON control reader and confirmed-chunk matching rule.
Signing/version rules and resource selection remain provider-specific. No generic connector
framework or mandatory dependency is introduced. The extra helpers do not affect ordinary
track/beacon requests, and D1 manifest/WAL formats remain unchanged. Source-specific gates and
existing global/import budgets bound concurrency and preserve normal ingestion availability.

The configuration digest budget accounts for JSON escaping of both a maximal URL and aggregate
header text; it is separate from downloaded chunk/control-body budgets. HTTP accepts canonical
strong ETags including an empty quoted tag, while S3 retains its existing stricter validator rule.
Inspection takes no caller body; all selection comes from the pinned named declaration. This
prevents an ingestion caller from replacing the operator's endpoint or request credentials.

The HTTP source identity buffer retains its JSON encoding reservation: a legal 1,024-character
strong ETag containing escaped characters can exceed the writer's unreserved size hint despite
fitting the final 8-KiB payload bound. The boundary test rejects removal of that reservation.
EntityTagHeaderValue.TryParse already rejects the wildcard, so a duplicate wildcard comparison
is unnecessary. Header normalization/order uses an independent two-header HMAC vector; key
failure and truncated-response tests observe owned storage cleanup directly.

HTTP header token validation inspects the declared spelling before using the normalized name.
Invariant Unicode case folding maps the Kelvin sign to ASCII k; validating only normalized text
would silently accept and rename a non-ASCII declaration. Original-token tests cover that case.

## E7 GCS protocol foundation

Google's XML interoperability path supports the existing AWS4 request-signature form with HMAC
credentials and region auto. The concrete AwsV4RequestSigner now lives in Networking, accepts
only request/credential/clock/pool values and has no feature dependency. S3 retains its existing
wrapper and all byte-level signature tests. A separate Python-derived vector covers a Google
object path, generation query and generation/metageneration preconditions. This is a protocol
foundation, not a GCS adapter or live Google qualification. No credential discovery/token exchange
or new executable dependency is added. The following adapter will enforce provider-specific
metadata, stored encoding, generation selection and exact response ranges before D1 admission.

The GCS adapter keeps generation and metageneration as Int64 internally and writes their public
JSON fields as decimal strings. Input accepts both strings and integers; opaque descriptors must
not be rounded by JavaScript clients. Its private identity MAC uses canonical typed numbers and
excludes rotating HMAC access credentials. Root URI compilation probes IDN canonicalization so
malformed Unicode hosts fail with the fixed startup diagnostic before any private key is decoded.
The shared ObjectPathEncoding is the existing S3 encoder moved without algorithm changes; both
S3 and GCS mutation scopes retain that responsibility. The existing ranged scopes all relocate
with identical source fragments rather than silently dropping changed registration blocks.

GCS structural validation is asserted independently of descriptor integrity: tests compute valid
private MACs for invalid prefixes/generations/metadata and still require rejection. Catalogue
shutdown checks every owned key and invalidates every compiled source, rather than only testing
direct source disposal. The bounded 32-KiB static configuration writer does not need extra JSON
encoding reservation; the maximal legal escaped configuration fits directly. The snapshot writer
retains its separate reservation for worst-case escaped object names and ETags. Initial mutation
survivors also drove inclusive secret/bucket alphabet and mixed numeric-domain component tests.

## D2 import-job discovery

The read-only list reuses the project-pinned server key and immutable manifest states rather than
adding a second registry or cursor journal. The existing store lock yields a detached page,
project filtering precedes keyset ordering, and only public status/receipt fields are copied.
At most 4,096 existing states are inspected and at most 100 records returned; no external I/O,
new queue, persistent version, provider call or ingestion admission belongs to discovery.
GUID ordering is stable but random IDs are not creation timestamps, so pages explicitly expose a
live view rather than a snapshot guarantee. Restarting discovery is how callers find later-created
IDs below their prior cursor. Retention and ambiguous-admission resolution remain separate work.

## Native io_uring WAL and concurrent encoding overhaul

**One dedicated owner thread creates, drives and disposes the ring.** Linux kernels 6.1+ support
`IORING_SETUP_SINGLE_ISSUER | IORING_SETUP_COOP_TASKRUN | IORING_SETUP_TASKRUN_FLAG | IORING_SETUP_DEFER_TASKRUN`
only when a single OS thread performs every `io_uring_enter` call (falling back to flags `0` if an
older kernel returns `-EINVAL`). `NativeWalFile` constructs `LiburingWalContext`, executes the
startup preflight barrier, commits flush groups and destroys the ring on that single
`nealytics-wal-io` thread.

**Flush groups stage directly into a page-aligned registered native buffer.** `nea_wal_create`
allocates `wal->buffer` on a 4096-byte boundary via `posix_memalign` and registers it with
`io_uring_register_buffers` (`IORING_OP_WRITE_FIXED`, falling back to `io_uring_prep_write` when
buffer registration is denied). `WriteAheadLogger` passes each flush group through `IBatchWalFile`,
copying all segments contiguously into `nea_wal_staging_buffer` before calling `nea_wal_commit` in
one P/Invoke instead of pinning and entering C per record. `NativeWalFile` drives completions
through `ManualResetValueTaskSourceCore<byte>` and `Monitor` signaling with zero
per-flush heap allocations.

**Data commits rely on delayed allocation and flush with `IORING_FSYNC_DATASYNC`.** Empty flushes
(startup preflight and truncation) use full `fsync` (`flags = 0`), while data commits link
`IORING_FSYNC_DATASYNC` (`fdatasync`) so durable persistence skips redundant inode timestamp
writes. `nea_wal_flush` intentionally avoids `fallocate(FALLOC_FL_KEEP_SIZE)` preallocation so
sequential appends use normal filesystem delayed allocation—preserving `btrfs` inline `zstd`
compression, inline `IOCB_NOWAIT` `WRITE_FIXED` submission without `-EAGAIN` `io-wq` fallback, and
fast `btrfs` tree-log syncs while avoiding unwritten-to-written extent-split metadata commits on
`btrfs`, `ext4`, and `xfs`.

**JSON serialization scales across producers without a global lock.** `WriteAheadLogger` replaces
its single serialization semaphore with bounded concurrent pools of `WalRecordBuffer` instances
(returning buffers larger than 64 KiB directly to the array pool rather than retaining oversized
arrays idle), allowing concurrent producers to encode payloads in parallel before reserving WAL
admission capacity and publishing to the multi-writer bounded channel.

**Ingestion key lookup avoids query parsing on header-authenticated requests.**
`IngestValidation.ResolveProjectKey(HttpRequest)` checks `X-Project-Key` before inspecting
`Request.QueryString` or `Request.Query`, and `TelemetryEngineOptions.IngestionRequestByteBudget`
defaults to 64 MiB so all 64 default `MaxConcurrentIngestionRequests` permits are usable.

## D3 source health and endpoint cleanup

**Sticky severity ordering protects root-cause diagnostics during outage recovery flaps.**
`KafkaSourceHealth` classifies native errors and assignment callbacks into `IssueSeverity` levels so
higher-priority security and `assignment_lost` conditions are never masked by subsequent lower-priority
transport or rebalance callbacks until an assignment or manual commit confirms progress, while steady
`assigned` commits short-circuit via `Volatile.Read` without locking or reading the clock. All v3
endpoints pass explicit `TelemetryAotContext.Default` metadata, `KafkaConnector` reuses a single-slot
`TopicPartitionOffset[]` buffer, `KafkaRecordParser` validates trailing `'Z'` over UTF-8 JSON bytes via
`JsonMarshal.GetRawUtf8Value`, and `SourceRecordMapping` pre-classifies fields into `SourceTargetKind`
at `Compile()` time so per-record reads populate a stack struct without allocating a string dictionary.

## D4 uncertain import-job reconciliation

**Reconcile keeps disk manifests backward compatible while preventing re-entry of discarded chunks.**
An interrupted chunk leaves `Status = "processing"`, `Receipt = null`, and `NextByteOffset ==
ChunkOffset` on disk (`"needs_reconciliation"` in memory). Resolving with `"discard"` writes
`Status = "ready"` with `Receipt = null` and `NextByteOffset == ChunkOffset` rather than deleting the
manifest or synthesizing a dummy receipt, so restart recovery preserves `ready` state cleanly without
raising false uncertainty, while keeping `ChunkId` intact so retrying the discarded `chunkId`
deterministically returns `409 chunk_conflict` (checked before dereferencing `Receipt`) instead of
re-admitting an ambiguous chunk. `"confirm"` advances `[ChunkOffset, ChunkOffset + ChunkBytes)` with
caller-supplied `acceptedRecords` (or `0` when omitted), and `"abort"` seals the job as `"rejected"`
with `"reconciliation_aborted"`. All three paths serialize through `ObjectImportControl.ReadAsync`,
`TelemetryAotContext.Default.ImportJobReconcileRequest`, and the per-job non-blocking semaphore.

## D5 terminal import-job retention

**Explicit terminal deletion reclaims bounded history slots without silent eviction or WAL mutation.**
`DELETE /api/v1/telemetry/import/jobs/{jobId:guid}` acquires the per-job non-blocking semaphore,
verifies project ownership (`404 job_not_found`) and terminal status (`complete` or `rejected`; else
`409 job_not_terminal`), unlinks the JSON manifest and synchronizes the `import-jobs` directory via
`ImportJobJournal.Delete`, and removes the state entry from `ImportJobStore` under `_sync`. Missing
or unlinking failures fault `ImportJobStore` (`503 job_storage_unavailable`) cleanly while healthy
deletions leave WAL/ClickHouse telemetry intact and return `204 No Content`.

## D6 operator-controlled Kafka poison offset fence

**A paired, one-shot `Interlocked.CompareExchange` fence isolates single-offset poison skipping to
parse/validation errors.** `KafkaPoisonFence.Create` validates that `PoisonSkipPartition` and
`PoisonSkipOffset` are either both null (`Disabled`) or both non-negative (`offset < long.MaxValue`)
eagerly inside `AddKafkaConnector` before the consumer opens. Inside `KafkaConnector.TryParseRecord`,
only `InvalidDataException` raised by `KafkaRecordParser.Parse` matching the exact `(partition,
offset)` consumes the single-use atomic flag so subsequent deliveries, other offsets/partitions,
valid records, and WAL/ClickHouse persistence failures cannot be bypassed or swallowed.

## D7 pre-deployment configuration validation CLI

**Validating configuration before `WebApplication.CreateBuilder` keeps dry runs side-effect free.**
`Program.cs` dispatches `--validate-config` directly into `ConfigurationValidationRunner.TryRun`
before configuring Kestrel, DI hosted services, or OpenTelemetry loggers. `ConfigurationManager`
mirrors host precedence (`appsettings.json`, optional `appsettings.{ASPNETCORE_ENVIRONMENT}.json`,
environment variables, CLI args, plus `TelemetryEngine:SchemaFile` with env/CLI re-applied after the
schema file) and instantiates only pure in-memory validators and option parsers, disposing
`PartitionedRateLimiter`, `ClickHouseConnectionFactory`, `HttpSources`, and `GcsSources` cleanly so no
WAL directory, `.lock` file, or network socket is created. `DescribeFailure` walks `InnerException`
to translate `InvalidDataException -> FormatException -> JsonException` chains into a sanitized
diagnostic without exposing secrets.

## E9 durable checkpointed CSV import jobs

**Persisting the parsed header array and scanning CSV quotes zero-allocation preserves durable resume.**
NDJSON chunks resume cleanly at `\n`, whereas CSV chunks may contain `\n` inside quoted fields and a
single header row at byte `0` that subsequent chunks must reuse without re-reading or stripping
leading BOM bytes. `CsvFramer.Scan(ReadOnlySpan<byte>)` and `CsvChunkBoundary` validate non-final
chunk endings with zero heap copies (`400 invalid_chunk_boundary` when ending mid-quote, while
admitting framing errors so `CsvImporter` persists accepted prefixes). `ImportJobState` adds `Format`
(`"ndjson"` default for backward manifest compatibility) and `CsvHeader` (validated via
`TelemetryAotContext.Default.StringArray`), while `ImportJobContracts.FindCsv` hashes
`"import-contract-csv-v1"` independently so `ImportJobCoordinator.AppendCoreAsync` enforces
`409 format_conflict` and `409 contract_changed` without duplicating gate, lease, D4, or D5 logic.

## E10 object-store CSV import framing

S3, HTTP, and GCS sources now declare an optional `Format` (`"ndjson"` default or `"csv"`). Object-source compilation enforces `EnableNdjsonImport` for `"ndjson"` and `EnableCsvImport` plus a matching `CsvSourceMappings[projectId]` for `"csv"` without altering the top-level declaration exception contract. When `Format` is `"ndjson"`, configuration and snapshot identity digests remain byte-identical; non-`"ndjson"` formats fold into the identity digest so CSV and NDJSON checkpoints cannot collide. Range reads frame `"csv"` chunks through `CsvChunkBoundary.Length(..., offset == 0, _input.LineBytes, _input.Records)` so chunk `0` strips an optional UTF-8 BOM and persists the header column array via `ImportJobCoordinator.AppendCsvAsync`, while resumed chunks frame complete quoted records without BOM stripping (`allowBom: false`). Object endpoints resolve `NdjsonImporter` or `CsvImporter` dynamically from request services so CSV-only hosts (`EnableNdjsonImport = false`) require no NDJSON registration.

## A9 per-tenant read quotas, ClickHouse scan budgets & result cache

**Governance protects read isolation without retaining idle state or weakening write durability.**
`TenantQueryGate` tracks active project and `(project, tenant)` leases in reference-counted maps that
delete keys as soon as count reaches zero, preventing high-cardinality tenant traffic from leaking memory
or starving other tenants (`429 query_concurrency_exceeded`, `Retry-After: 1`). Read-pool scan limits
(`QueryMaxExecutionSeconds`, `QueryMaxRowsToRead`, `QueryMaxBytesToRead`, `read_overflow_mode = 'throw'`)
run only inside `ClickHouseConnectionFactory`'s `Read` pool opener so ingestion writes, probes, and
maintenance remain unconstrained; ClickHouse codes `158`, `307`, and `396` map to
`422 query_budget_exceeded`. Opt-in `AnalyticsResultCache` hashes `project_id`, project invalidation epoch,
`tenant_id`, `tenant_set`, narrowed `?tenant=`, read scopes, path, and canonical query parameters into a
fixed 256-bit `CacheKey`, evicts by byte-budget LRU and TTL, and bypasses streaming payloads exceeding
`QueryResultCacheMaxEntryBytes` without buffering unbounded memory.

## D8 durable ingestion quarantine store & scoped replay

**Quarantined poison records sit on a lease-locked, checksummed disk journal so malformed inputs never corrupt offsets or bypass validation on replay.** Both streaming `NdjsonRecordReader` and `CsvRecordReader` retain exact raw row wire bytes only when `?onError=quarantine` is active, reassembling multi-flush `PipeReader` line tails cleanly while always rejecting malformed CSV headers at row `0` fail-closed. `QuarantineJournal` frames entries with SHA-256 digests via atomic temp-write -> `fsync` -> `rename` -> `dirsync` and latches read/write/delete operations fail-closed on I/O errors (`503 quarantine_storage_unavailable`), while `KafkaConnector` honors D6 `PoisonSkipPartition`/`PoisonSkipOffset` before `QuarantineStore` and stops without committing offsets upon quarantine saturation (`QuarantineMaxRecords` / `QuarantineMaxPayloadBytes`). Replay re-runs the active project's compiled mappings, `IngestGate`, and sanitizers before deleting the manifest on `202 Accepted`.

## D9 atomic live configuration reload

**Live configuration updates separate safe runtime flexibility from startup-bound storage invariants via atomic snapshots and fail-closed ClickHouse DDL gates.** Configuring `TelemetryEngine:AdminReloadKey` enables `POST /api/v1/telemetry/admin/reload` and POSIX `SIGHUP` handling with constant-time SHA-256 key verification, strict key separation from `AllowedProjectKeys`/`IngestionKeys`, and `liveProjectScope` request-scoped dependency resolution so even single-project deployments can swap schemas without breaking root-resolved startup contracts when reload is disabled. `ReloadCompatibilityGuard` rejects topological or destructive column/rollup mutations with `409 restart_required`, whereas additive physical changes run `ClickHouseSchemaMigrator.ReconcileAsync` inside `JournaledTelemetryBatchWriter.ExecuteExclusiveAsync` (preventing torn `TelemetryDeliveryJournal` schema fingerprints while `ClickHouseBatchWriter` updates its `WriterSnapshot`). Only after storage succeeds do `ProjectCatalog` (`ConfigRevision++`), `ApiKeyValidator`, source mappings, and `AnalyticsResultCache.ClearAll()` publish atomically via `Volatile.Write`.

## C9 compound segments, approximate sketches, and period comparisons

**Expressive declarative segmentation, ClickHouse sketch states, and period-over-period comparisons avoid custom SQL while preserving hybrid rollup acceleration.** `EventSegmentRegistry` compiles legacy flat `Filters` alongside recursive `All`/`Any`/`None` boolean groups (`FilterNode`, bounded at `16` leaves and depth `4`) while propagating unit-safety pins and rollup compatibility across compound trees. `approx_distinct` (`uniqCombined64`) and `tdigest_p50..p99` (`quantilesTDigest`/`quantileTDigestOrNull`) map cleanly onto `AggregateFunction` columns in hour/day rollups; when merging raw and rollup slices with a metric `EventType`, `AnalyticsPlanSql` wraps nullable raw columns in `uniqCombined64State(if(..., target, NULL))` rather than `StateIf` so ClickHouse `UNION ALL` preserves identical `AggregateFunction(uniqCombined64, Nullable(T))` signatures, while `AnalyticsPlanner` falls back cleanly to raw for conditional `approx_distinct` over non-nullable dimensions. `ComparisonWindow` resolves deterministic UTC prior ranges (`previous_period`, `previous_week`, `previous_year` bounded within `1900..2299`) and computes exact `FormulaNumber` `delta`/`deltaPercent` (omitting percentage on zero baselines) with `compare` isolated in `AnalyticsResultCache` keys.

## C10 declarative behavioral actor cohorts

**Rolling `1..90`-day actor qualification evaluates per-tenant behavioral clauses while preserving 2-hop stitched identity and strict `TenantSet` isolation.** `ActorCohortRegistry` compiles bounded `Include`/`Exclude` clauses (`count`, `distinct_days`, `sum`, `avg`, `min`, `max`) with measure-unit pinning and finite thresholds at startup and live reload. `CohortClauseSql` anchors lookback windows `[to - WindowDays, to)` directly to `QueryScope.To` so `?compare=` automatically performs point-in-time cohort re-evaluation in prior windows, and makes `IdentityStitching.AddParameter` idempotent when endpoints combine stitched funnels/retention with stitched cohorts. Under `TenantSet` scopes, `CohortClauseSql` partitions links and groups by `tenant_id` using collision-free length-prefixed `concat(toString(length(tenant_id)), ':', tenant_id, ':', actor)` keys so identical `user_id` or `session_id` values across distinct tenants never pool or promote across tenant boundaries, while `AnalyticsPlanner`, `RollupPlanner`, and `PivotRollupPlanner` fence cohort queries to raw execution.

## C11 declarative reference lookup tables

**Bounded `ref.<table>.<attribute>` enrichment joins `ReplacingMergeTree(updated_at)` lookup tables at query time while preserving strict per-tenant isolation and rollup fences.** `ReferenceTableRegistry` validates up to `16` attributes per declared table against `DimensionRegistry`, core columns, and reserved prefixes across startup, `--validate-config`, `ProjectSchemaUnion` compatibility checks, and `D9` live reload. `UpsertReferenceTableEndpoint` (`PUT /api/v1/telemetry/references/{table}`) and `?referenceTable=` bindings on `ImportCsvEndpoint`/`ImportNdjsonEndpoint` share `ReferenceTableIngestion` (handling JSON, CSV, and strict UTF-8 NDJSON via `DecoderFallbackException` -> `400`), write to `nealytics_core.reference_attributes` via `ClickHouseReferenceAttributeWriter`, and immediately call `AnalyticsResultCache.InvalidateProject`. `QueryColumns` keeps `ReferenceColumns` outside `Allowed` while returning `ExpressionFor` identity names cleanly so `AnalyticsQueryBudget` and `SavedReportRegistry` work without exception; `ReferenceLookupSql` emits single-scan `transform(...)` grouping maps and length-prefixed `concat(toString(length(tenant_id)), ':', tenant_id, ':', key)` keys whenever `TenantSet` is active, and rollup planners fall back safely to raw execution when `ref.*` filters or groups appear.

## E11 streaming multi-format analytics output

**Shared zero-reflection tabular projections and a self-contained Apache Parquet v1 + Snappy/Gzip/Zstd codec deliver `?format=json|ndjson|csv|parquet` and `Accept` negotiation without external tools.** `AnalyticsOutputNegotiation` resolves explicit `?format=` (validating before ClickHouse execution and rejecting conflicting/unknown formats with `400`) and falls back to `Accept` media-type `q`-weight selection (`406 Not Acceptable` on unsupported non-wildcard types), while `AnalyticsQueryGovernanceMiddleware.BuildCacheKeyCore` folds the canonical format token into every `AnalyticsResultCache` key to prevent cross-format cache poisoning. `ParquetStreamWriter` and `ParquetFileReader` implement Thrift Compact Protocol and raw Snappy codecs alongside `ZstdSharp.Port` `0.7.3` (embedded MIT license) with DataPage v1/v2 and dictionary support verified directly against ClickHouse `25.3` `INSERT INTO ... FORMAT Parquet`.

## E12 streaming Parquet ingestion & checkpointed object-store Parquet

**Checkpointed row-group range imports reuse `D1` durability and conditional `ETag`/`If-Match` snapshot fencing without full-object buffering.** `ParquetSourceMappings` compiles single-column `SourceRecordMapping` declarations, fences unsafe runtime changes via `ReloadCompatibilityGuard`, and exposes `"parquet"` as an explicit `QuarantineEntry`/`QuarantineEndpoint` `SourceKind`. `ParquetObjectRangeReader` reads the trailing 64 KiB suffix (falling back to exact footer range fetch when larger), verifies leading `PAR1` magic on offset `0`, slices each row group starting at `Math.Min(DictionaryPageOffset ?? DataPageOffset, DataPageOffset)`, and hashes exact byte spans into `ImportJobCoordinator.AppendParquetAsync`.

## E13 compressed object-store streaming

**Outer `gzip`/`zstd` streams decompress through bounded 64 KiB backpressure with hard byte, ratio, and RFC 1952 trailer circuit breakers.** When `Compression == "none"`, S3, GCS, and HTTP source/object digests stay byte-identical; enabling `"gzip"` or `"zstd"` folds `:compression=<mode>` into a SHA-256 contract digest (`ImportJobState.Compression`), rejects `Format: "parquet"` at startup, and requires `offset == 0`. Because .NET `GZipStream` returns EOF cleanly on truncated deflate streams prior to reaching the trailer, `CompressedStreamPump` pairs `BoundedDecompressionStream` (enforcing `ImportMaxDecompressedBytes` and `ImportMaxDecompressionRatio` beyond `RatioGraceBytes`) with a streaming CRC32 + trailing `ISIZE` check (`>= 20` bytes minimum valid gzip) so truncated archives and compression bombs both fail closed (`422 invalid_compressed_stream` / `422 decompression_limit_exceeded`).

## E14 bulletproof declarative outbound sinks

**Two-phase export state machines paired with per-provider preconditions prevent silent partial or duplicate exports without external SDKs.** `OutboundExportJournal` acquires an exclusive directory lock, persists SHA-256 checksummed state manifests atomically (`pending` -> `writing` -> `committing` -> `complete` | `needs_reconciliation` | `rejected`), and transitions interrupted active exports to `"needs_reconciliation"` (`"interrupted_while_active"`) on restart rather than re-running ambiguous side effects automatically. Six built-in providers (`s3` SigV4 payload-hashed `If-None-Match: *`, `gcs` XML HMAC `x-goog-if-generation-match: 0`, `azure_blob` `SharedKey` `2023-11-03` `Put Block` + `Put Block List`, idempotent `kafka` producer with `_SUCCESS` headers, non-redirecting HMAC-signed `webhook` with `Content-Digest` & `Idempotency-Key`, and atomic fsynced `filesystem`) write data parts before committing `_SUCCESS.json` under strict `(project_id, tenant_id)` isolation across raw event slices and `SavedReport` queries.

## E15 multi-source Kafka & autonomous S3/GCS prefix poller

**Concurrent Kafka source hosting preserves singleton DI contracts while autonomous object prefix polling reuses D1 chunked durability cleanly.** `KafkaSourceRegistry` compiles up to `16` active consumers (`Kafka` legacy `"default"` plus `KafkaSources`), rejects duplicate `(BootstrapServers, Topic, GroupId)` tuples and append-only rollup contradictions upfront, and scopes `/api/v1/telemetry/sources/kafka/{name}/health` strictly to the server key's `PinnedProject`. On S3 and GCS sources with `AutoSyncIntervalSeconds > 0`, `ListObjectsXmlParser` prohibits DTD/XXE entities under a 4 MiB document bound, `PrefixSyncCoordinator` inspects candidate keys, derives deterministic UUIDv5 `(jobId, chunkId)` identities from `(provider, source, project, key, etag)` so interrupted NDJSON/CSV/Parquet or gzip/zstd uploads resume via `ImportJobStore` without duplicate rows, and `PrefixSyncWatermarkJournal` commits SHA-256 checksummed completion watermarks atomically under an exclusive directory lease.

## E16 built-in PostgreSQL CDC & reference replication

**Zero-SDK PostgreSQL wire streaming keeps `ConfirmedFlushLsn` strictly gated on downstream durability and isolates snapshot pagination from uncommitted WAL writes.** `PostgresWireConnection` implements native `SSLRequest` TLS (`verify-full` custom CA + SAN enforcement without `AllowUnknownCertificateAuthority`), `SCRAM-SHA-256` server-signature verification, `SimpleQuery` snapshot reads, and CopyBoth `pgoutput` streaming. `PostgresCdcWorker` runs deterministic keyset pagination during initial snapshots, buffers transactional `Begin`..`Commit` operations in memory (recovering unchanged TOAST `'u'` values from `OldTuple` for both event and `reference_table` mappings), advances `ConfirmedFlushLsn` and replies with `'r'` `StandbyStatusUpdate` only after WAL/ClickHouse flush completes, and routes `"postgres_cdc"` malformed rows through `QuarantineStore` when configured.

## D10 project-scoped OpenAPI 3.1 and typed SDK generator

**Single-project OpenAPI descriptions and typed SDK templates are derived directly from resolved `ProjectContext` definitions without exposing sibling tenants or engine secrets.** `ProjectOpenApiBuilder` translates active `Dimensions`, active `Measures` (propagating `x-server-only` metadata for `ServerOnly` fields), `ReferenceTables`, `NamedMetrics`, `EventSegments`, `ActorCohorts`, and `SavedReports` (including concrete paths and typed `param.<name>` query schemas) into AOT-serialized OpenAPI `3.1.0` JSON served at `GET /api/v1/openapi.json` with `ReadClaims` + `schema` scope enforcement and `Cache-Control: no-store`. `SdkCodeGenerator` escapes identifiers and string literals safely across `ts`, `csharp` (zero-warning Roslyn-clean `NealyticsSdkClient`), and `browser-js` (explicitly omitting `ServerOnly` measures), invoked offline via `--export-openapi` and `--generate-sdk`.

## D11 declarative config diff and ephemeral fixture runner

**Pre-deployment compatibility checks and isolated synthetic ClickHouse fixtures run against production compilers and query factories without polluting live tenants.** `ConfigDiffAnalyzer` reuses `ReloadCompatibilityGuard.Check` and `RequiresStorageReconciliation` alongside granular registry, mapping, connector, and sink diffs, separating safe live reloads (`0`) from restart-required or destructive changes (`1`) and malformed inputs (`2`). `FixtureSuiteRunner` bounds input size (`4` MiB, `64` cases, `10,000` events), compiles a synthetic `__fx_<guid>_<projectId>` project scope, reconciles ClickHouse schema/rollups, ingests synchronous tenant attributes, reference lookup rows, and sanitized events, runs all seven declarative assertion modes through production request factories, and cleans up synthetic rows and rollup state in `finally`.

## D12 built-in scoped read-only MCP server

**Agentic analytics access reuses existing JWT claims, query governance, and production factories over bounded JSON-RPC 2.0 HTTP without write or raw-SQL capability.** `McpServerEndpoint` (`POST /api/v1/mcp`, opt-in via `EnableMcpServer = true`) rejects ingestion and reload credentials (`X-Project-Key`, `?k=`, `X-Admin-Reload-Key`, `X-Admin-Key`) with `403 write_credential_rejected` even alongside a valid Bearer JWT, enforces `application/json` (`415`) and streaming byte limits (`McpMaxRequestBytes`, `413`), and scopes every call through `ProjectRequestContext` and `ReadClaims.Resolve`. `McpToolDispatcher` rejects batch arrays (`-32600`), acknowledges notifications (`202`), filters `tools/list` and enforces `tools/call` across seven strictly read-only tools (`describe_schema`, `query_saved_report`, `query_named_metric`, `query_breakdown`, `query_timeseries`, `query_funnel`, `explain_plan` requiring `role=admin`), prevents single-tenant spoofing while supporting `tenant_set` narrowing, acquires `TenantQueryGate` (`429 Retry-After: 1`), integrates `AnalyticsResultCache` (`MISS`/`HIT`/`BYPASS` + canonical argument keys), and translates ClickHouse read-budget overruns into structured `isError` tool failures (`query_budget_exceeded`).

## D13 footprint & single-file container optimization

**Uncompressed partially trimmed single-file publishing, DATAS adaptive GC, native asset pruning, and a built-in `--healthcheck` probe cut dirty RAM by `76.8%` while preserving single-binary deployment.** Setting `<EnableCompressionInSingleFile>false</EnableCompressionInSingleFile>` stops CoreCLR's bundle host from decompressing managed assemblies into non-evictable Linux `memfd` shared memory (`RssShmem`), letting the kernel memory-map read-only IL and metadata pages directly as reclaimable `RssFile` pages shared across processes. Pairing `<PublishTrimmed>true</PublishTrimmed>`, `<TrimMode>partial</TrimMode>`, and `<TrimmerRootAssembly Include="Nealytics.Engine" />` strips unused framework libraries (reducing even the uncompressed binary by `14.1 MiB`) while preserving dynamic option binding and third-party connectors (`Confluent.Kafka`, `Octonica.ClickHouseClient`, `Serilog`); `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>` keeps Roslyn `IL2026` checks enforced on engine source (satisfied with `TelemetryAotContext.RelaxedString` to preserve unescaped error strings), while `<SuppressTrimAnalysisWarnings>true</SuppressTrimAnalysisWarnings>` silences external framework `ILLink` `IL2104` noise during `dotnet publish -p:TreatWarningsAsErrors=true`. `<GarbageCollectionAdaptationMode>1</GarbageCollectionAdaptationMode>` enables Server GC DATAS so small VMs scale heap budgets down without forfeiting multi-core scaling, and `ExcludeRedundantLibrdkafkaNativeAssets` removes `alpine-librdkafka.so` and `centos8-librdkafka.so` from glibc `linux-x64`/`linux-arm64` publishes, cutting `DOTNET_BUNDLE_EXTRACT_BASE_DIR` from `34.1 MiB` to `11.43 MiB`. `HealthCheckCliRunner` handles `--healthcheck [--url <http-url>]` (normalizing wildcard `ASPNETCORE_URLS` hosts) before `WebApplication.CreateBuilder`, eliminating `curl` from the `Dockerfile` runtime stage.

## B7 NativeAOT ClickHouse wire client & cluster/cloud compatibility

**An in-house zero-reflection TCP client (`Nealytics.ClickHouse`) replaces `Octonica.ClickHouseClient` across `None`, `Lz4`, and `Zstd`, cuts allocation churn up to 95%, and removes protocol-revision and managed-cloud blockers.** `Octonica.ClickHouseClient` depends on reflection/expression-tree marshaling (`MakeGenericType` / compiled delegates), caps at older client protocol capabilities without ZSTD wire support, and lacks native compatibility with `PublishAot=true`. `Nealytics.ClickHouse` compiles under `<IsAotCompatible>true</IsAotCompatible>`, `<IsTrimmable>true</IsTrimmable>`, and `<EnableAotAnalyzer>true</EnableAotAnalyzer>` with strongly typed `IClickHouseColumnSource<T>` column sources (`ClickHouseColumnSources`) and static binary readers/writers (`ClickHouseColumnReader`, `ClickHouseColumnWriter`). During protocol qualification against ClickHouse `25.3.14`, three subtle server behaviors were resolved: `ServerHello` trailing fields (`WithPasswordComplexityRules`, `WithNonce`) depend on `min(ClientRevision, serverRev)` rather than raw server revision; server `ProfileEvents` and `Log` packets remain uncompressed even when data compression is active; and ClickHouse `TCPHandler` parses native `query_parameters` through `DB::Settings`, which causes any parameter colliding with a built-in setting name (such as `limit` or `offset`) to fail in `DB::Settings::toNameToNameMap()`. `ClickHouseSqlParameters` resolves this across ClickHouse `22.8–26.x+` without exposing query values to SQL injection by skipping quoted strings/identifiers/comments and aliasing `{name:Type}` placeholders out-of-band to `{__np_<name>:Type}` (or casting literals cleanly on pre-`54459` servers). `ClickHouseWireWriter.FlushCompressedAsync` limits compressed frames to `786,432` bytes (`768 KiB`) so encoded frame buffers stay within `ArrayPool<byte>.Shared`'s `1 MiB` pool buckets rather than spilling to per-batch heap allocations. Finally, `ClickHouseBatchWriter.GetSourceIdAsync` accepts `ReplicatedReplacingMergeTree` and `SharedReplacingMergeTree`, while `ClickHouseSchemaMigrator` catches ClickHouse codes `115`, `452`, and `48` on `non_replicated_deduplication_window` settings so managed ClickHouse Cloud and replicated clusters reconcile seamlessly without changing standalone `ReplacingMergeTree` strictness.

## D14 slim web host & cgroup-aware resource brackets

**Switching to `WebApplication.CreateSlimBuilder`, leaner Serilog hosting, Kestrel buffer caps, and embedded YAML resource brackets cuts constrained container steady-state RSS to ~77 MiB with automatic sizing for 1-vCPU / 128 MiB hosts.** Replacing `WebApplication.CreateBuilder` and `Serilog.AspNetCore` with `CreateSlimBuilder`, `UseKestrelHttpsConfiguration()`, explicit `GuidRouteConstraint` registration (so inline `:guid` routes match without pulling full regex constraints), `Serilog.Extensions.Hosting`, and `Serilog.Sinks.Console` shrinks the self-contained single-file ELF binary by `1.17 MiB` while enabling `EnableAotAnalyzer`, `EnableSingleFileAnalyzer`, `EnableRequestDelegateGenerator`, and `EnableConfigurationBindingGenerator` cleanly. `HostResourceDetector` samples Linux cgroup v2 (`memory.max`, `cpu.max`) and cgroup v1 (`memory.limit_in_bytes`, `cpu.cfs_quota_us` / `cpu.cfs_period_us`), clamped by host RAM and CPU count, and `ResourceBracketApplier` selects the conservative minimum of memory-fit and CPU-fit from comment-free embedded `resource-brackets.yaml` (`nano`, `micro`, `small`, `medium`, `large`) using four-layer precedence (`embedded YAML -> ResourceBracketsFile -> ResourceBracket -> explicit TelemetryEngine:* keys`), with `"ResourceBracket": "auto"` in `appsettings.json` so container-constrained hosts automatically adopt tight channel, WAL, pool (`2` read connections), and Kestrel (`32 KiB`) buffer budgets without sacrificing high-capacity defaults on larger hosts.

## B8 native sparse wire decoding & multi-version ClickHouse (`22.8–26.11+`) compatibility

**Supporting `ISerialization::Kind::SPARSE` wire trees alongside runtime server-capability negotiation keeps the native TCP protocol and replay-safe ingestion portable across legacy and modern ClickHouse releases.** In ClickHouse `22.3+`, MergeTree parts can encode predominantly default columns using sparse serialization (`hasCustom = 1`, `Kind = 1`) whenever client revision reaches `54_465` (`WithSparseSerialization`); `ClickHouseProtocolRevision.ClientRevision` now advertises `54_465` (with updated `SkipProgressPacketAsync` handling for `54_460` `elapsed_ns` and `54_463` `total_bytes_to_read`) while negotiating `min(ClientRevision, serverRev)` for older servers. `ClickHouseColumnReader` parses custom-serialization flags as a preorder `ClickHouseSerializationNode` tree (`ReadSerializationNodeAsync`) so nested `Tuple` columns carry per-element sparse flags in lockstep with ClickHouse's `SerializationTuple`, decodes `VarUInt` default-run group sizes terminated by `EndOfGranuleFlag` (`1UL << 62`), and wraps sparse values in `ClickHouseSparseColumn` using an O(1) sequential read cursor with `Array.BinarySearch` fallback. On the storage engine side, `ClickHouseServerCapabilities.DetectAsync` probes `system.settings` (`insert_deduplication_token`, `deduplicate_blocks_in_dependent_materialized_views`, `async_insert`, `wait_for_async_insert`) and `system.merge_tree_settings` (`non_replicated_deduplication_window`) with parsed `ClickHouseServerVersion` fallback: capable servers use native atomic deduplication tokens, whereas legacy releases lacking atomic MV deduplication fall back inside `ClickHouseBatchWriter` to an explicit `nealytics_core.delivery_ledger` (`ReplacingMergeTree`), and `ClickHouseSchemaMigrator.ReadRetentionRules` uses whitespace-tolerant `RetentionClausePattern` matching across ClickHouse AST formatting variations.

## D15 full NativeAOT (`PublishAot=true`) single-binary engine & embedded native assets

**Enabling `PublishAot=true` on RID publishes while embedding `libnealytics_wal.so` and `librdkafka.so` as content-hashed manifest resources cuts warm constrained RSS by a further `33.0%` (`51.68 MiB` warm `VmRSS`) with zero external shared-library files.** `Nealytics.Engine.csproj` activates `PublishAot=true` automatically whenever `RuntimeIdentifier` or `RuntimeIdentifiers` is supplied (so `dotnet test` continues fast JIT execution while `dotnet restore -r` / `dotnet publish -r` restore and compile with `KnownILCompilerPack 10.0.15`), aligns `OpenTelemetry.Extensions.Hosting` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` to `1.17.0` to eliminate `OtlpExporterOptions..ctor` NativeAOT `TypeLoadException`s, and disables `CopyOutputSymbolsToPublishDirectory` alongside `CleanupNativeAotPublishOutputs` so only `Nealytics.Engine` and `appsettings.json` remain after publishing. Because `PublishAot=true` does not provide CoreCLR's `BundleExtractor` runtime hook for arbitrary loose `.so` files inside a stripped single ELF, `EmbeddedNativeAssetExtractor` resolves `libnealytics_wal.so` (via `NativeLibrary.SetDllImportResolver` in `static NativeWalMethods()`) and `librdkafka.so` (via `KafkaConnectorRegistration.EnsureNativeKafkaLoaded()`) from manifest resources into `<DOTNET_BUNDLE_EXTRACT_BASE_DIR ?? <temp>/.net>/Nealytics.Engine/<sha256-16>/<fileName>` with atomic temp-write + `0700` POSIX permissions while `native/Dockerfile` and `Dockerfile` link `liburing.a` statically into `libnealytics_wal.so`.

## B9 `Nealytics.ClickHouse` array-covariance guard & strict wire validation

**Eliminating CLR primitive array covariance ambiguity in `WrapRawValue` alongside strict descriptor, `DateTime64(0..9)`, UTF-8 `FixedString`, and reader bounds checks closes subtle native-wire failure modes uncovered by paranoid testing.** In .NET, primitive arrays of equal bit width (`int[]`/`uint[]`, `long[]`/`ulong[]`, `byte[]`/`sbyte[]`) are runtime-compatible under `is T[]` pattern checks; placing `uint[]` ahead of `int[]` caused `ClickHouseBlockEncoder.WrapRawValue` to wrap `int[]` as `UInt32ColumnSource` (`TypeMismatch`), while `long[]` ahead of `ulong[]` misclassified `ulong[]`. Guarding each array pattern with `when arr.GetType() == typeof(...)` preserves zero-allocation NativeAOT dispatch while rejecting mismatched signed/unsigned types cleanly. Extending `ClickHouseTimeMath` for `DateTime64` precisions `8` (`10ns`) and `9` (`1ns`), checking `Encoding.UTF8.GetByteCount` before encoding `FixedString(N)` (including `Nullable(FixedString(N))` in `NullableStringColumnSource`), validating `Enum8`/`Enum16` key bounds and escaped quotes in `ClickHouseTypeDescriptor`, and checking `LowCardinality` dictionary indices and monotonic `Array` cumulative offsets in `ClickHouseColumnReader` prevent malformed wire blocks from silently corrupting column state.

## B10 public OSS type parity, composite wire writers & Map prefix symmetry

**Adding zero-reflection `IPv4`/`IPv6`/`Int128`/`UInt128`/`Date`/`Date32`/`Enum8`/`Enum16`/`Array`/`Map`/`Tuple` encoders alongside symmetric `Map` child-prefix deserialization makes `Nealytics.ClickHouse` self-sufficient for external OSS extraction under `PublishAot=true`.** Inspecting raw ClickHouse `25.3` `FORMAT Native` responses showed that `Map(K, V)` serializes on the wire as `Array(Tuple(K, V))`, meaning any nested `LowCardinality` prefix (8-byte `Int64LE(1)`) for keys and values precedes the `UInt64LE` map-offset array—even when all rows hold empty maps (`totalPairs == 0`). Adding `case ClickHouseTypeKind.Map:` in `ClickHouseColumnReader.ReadPrefixAsync` alongside symmetric `MapColumnSource.WritePrefix` / `ArrayColumnSource.WritePrefix` / `TupleColumnSource.WritePrefix` traversal keeps reader and writer prefix state aligned across arbitrary composite nesting. Zero-reflection `Array<T>` and `Map<TKey, TValue>` builders flatten rows into pooled/contiguous column sources using explicit typed delegate factories, while `IpAddressColumnSource` handles little-endian host-order `IPv4` `UInt32`, IPv4-mapped `::ffff:x.x.x.x` coercion, and 16-byte big-endian `IPv6` network layout without reflection or heap boxing.

