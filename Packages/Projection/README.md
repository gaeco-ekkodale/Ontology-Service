# Gaeco.Ontology.Projection

Keeps a projection of the gaeco ontologies (package `Gaeco.Ontology.Contracts`, topic
`ekkodale.gaeco.core-ontology.public.ontologies`) in the consuming service's own PostgreSQL database:
ontologies, classes, the class hierarchy, predicates and the relations they allow. It follows the
reading rules of the gaeco event contract
([`docs/developer/06-contract.md`](https://github.com/gaeco-ekkodale/core-event-router/blob/main/docs/developer/06-contract.md)
in the core-event-router repository); nothing in it is needed to read the topic with any other Kafka client.

## Installation

The package is published to GitHub Packages (gaeco-ekkodale,
`https://nuget.pkg.github.com/gaeco-ekkodale/index.json`, source mapping `Gaeco.*`); restoring needs a
GitHub token with `read:packages`. Credentials never go into a committed `nuget.config`. It targets .NET 10, EF Core 10
and PostgreSQL (`Npgsql.EntityFrameworkCore.PostgreSQL`) and brings `Gaeco.Ontology.Contracts` along.

```xml
<PackageReference Include="Gaeco.Ontology.Projection" Version="..." />
```

## Setup

```csharp
builder.Services.AddDbContext<MyDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddOntologyProjection<MyDbContext>(o =>
{
    o.ConsumerGroup = "app-my-service.ontology";             // also the Kafka client id
    o.BootstrapServers = builder.Configuration["KAFKA_ADDRESS"];
    o.ConfigureKafka = config => { /* SASL/OAUTHBEARER login, see the contract */ };
});
builder.Services.AddOntologyProjectionHandler<MyHandler>();  // optional, any number

// MyDbContext.OnModelCreating
modelBuilder.ApplyOntologyProjection(tablePrefix: "ontology_", schema: null);
```

Then add a migration. `ConsumerGroup` and `BootstrapServers` are required. One projection per
service, and **one running reader per database**: a second reader on the same database fails each
batch it tries to save and restarts (see the checkpoint below), so it never applies anything twice.

## Tables

Names are snake_case; the prefix is lowercase letters, digits and `_`, ending with `_`. Constraints
have EF's default names. There are no foreign keys. Ontology ids are `uuid`; IRIs are `text`
with `COLLATE "C"`, so they compare and sort ordinally and their indexes serve `=` and `ORDER BY`.

| Table | Columns |
|---|---|
| `{prefix}ontology` | `ontology_id` (key), `name`, `updated_at` (when the content last changed), `content_hash` and `generation` (no properties) |
| `{prefix}class` | `ontology_id`, `uri` (key), `label`; index on `uri` |
| `{prefix}subclass_of` | `ontology_id`, `class_uri`, `parent_uri` (key): one row per direct superclass; index on `class_uri` |
| `{prefix}predicate` | `ontology_id`, `uri` (key), `label` |
| `{prefix}relation_class` | `ontology_id`, `property_uri`, `role`, `class_uri` (key): one row per subject (`S`) or object (`O`) of a predicate; index on `class_uri, role` |
| `{prefix}checkpoint` | `topic` (`COLLATE "C"`) and `partition` (key), `next_offset`, `topic_id`, `generation`, `rebuilding`, `consumer_group` (information), `updated_at` |
| `{prefix}ontology_rebuild` | `ontology_id` (key), `content_hash`; the state before a running rebuild, empty otherwise |

A migration that rewrites a table should end with `ANALYZE` of it.

## How it reads

- `isolation.level=read_committed`, `auto.offset.reset=error`, `enable.partition.eof=true`,
  `enable.auto.offset.store=false`, `fetch.queue.backoff.ms=0`, `fetch.wait.max.ms=5000`,
  `client.id` = the consumer group.
  These settings are applied after `ConfigureKafka`, so the service cannot change them; it adds the
  login and, if it must, other settings such as the fetch sizes.
  The reader assigns partition 0 itself; there is no group rebalance. librdkafka's log and errors go
  to `ILogger`, as the state of the connection rather than each event: one warning when the reader's
  clients lose every broker (`Local_AllBrokersDown`) and one information when the broker answers
  again (a message, the end of a partition or an admin request). librdkafka reconnects by itself; its
  failed attempts (`Local_Transport`, `Local_Resolve`, `Local_TimedOut`, log facilities `FAIL`,
  `ERROR`, `OIDC`) are logged at `Debug`. Fatal errors are always logged, login and ACL errors at
  `Error` and other errors at `Warning`, each once until its message changes or the broker is reached
  again.
- **Position.** The next offset, the Kafka topic id and the rebuild generation are stored in
  `{prefix}checkpoint`, in the same transaction as the data. Each save is conditional on the
  checkpoint as the reader last saw it (position, generation, rebuild mark); if another reader changed
  it, the transaction rolls back and the reader starts over. After saving, the reader stores the
  offset in the client, which commits it to the consumer group for monitoring only.
- **Batches.** Up to 2000 messages or 16 MB of what is fetched already, one transaction per batch.
  Per ontology the last message of the batch counts: an upsert replaces everything stored for the
  ontology, a tombstone (null value) deletes it with all its rows. Writes are set-based (`unnest`,
  `INSERT … ON CONFLICT … DO UPDATE … WHERE content_hash IS DISTINCT FROM`, `RETURNING`) through the
  DbContext, so its logging, command timeout and interceptors apply. The class, superclass, predicate
  and relation rows of a changed ontology are deleted and inserted anew.
- **Unchanged content.** Every ontology row stores `content_hash`, the SHA-256 of its projected
  content as JSON (name, classes, superclasses, predicates and relations, each in ordinal order). An
  upsert with the stored hash only takes the current generation and is no change, however its body
  is written: the order of its properties and entries and properties the reader does not project
  make no difference. The end of a rebuild compares the same hashes.
- **Decoding.** `OntologyEventJson.Read(key, ce_type, value)` of the contract package. The key is the
  identity: a body without an id takes the key, a body with another id is skipped. A message that
  cannot be decoded (no key, a key that is no GUID, no JSON, a body id that is no GUID) is logged as an
  error and skipped. The type comes before the key: a message of a newer contract version (an unknown
  `ce_type`, or a tombstone whose key is no ontology key) is skipped with a debug log, whatever its
  key. Both log
  `Skipping {TopicPartitionOffset} ({EventType}, key {Key}): {Reason}`.
- **Content rules.** An empty name becomes the ontology id. Entries without IRI are left out. Of a
  class, a predicate, or the relation of a predicate listed more than once, the first entry counts
  (a repeated relation is logged as a warning). A superclass, subject or object listed more than
  once is stored once. The content hash is taken over the stored rows, so the order of the entries in
  the message does not matter.
- **Batch log.** Every applied batch is logged at `Information`: its messages and milliseconds,
  split into decoding, writing, handlers and commit, and per topic the messages, tombstones and
  write time.
- **Rebuild.** A topic without a stored position, with another topic id, with a position outside the
  partition, or with unread messages older than its `delete.retention.ms` (`offsetsForTimes`; compaction
  may have removed tombstones among them) is read again from its start under a new generation. The ontologies stay readable
  meanwhile and no handler runs. At the end of the committed data, the ontologies the rebuild did not
  write are deleted with their rows, 1000 per transaction, and the handlers get the net change of
  every ontology against the state before the rebuild, 1000 per call. An interrupted rebuild resumes
  at its stored position, unless its unread messages are older than `delete.retention.ms`; then it
  starts over. The state before it is kept in `{prefix}ontology_rebuild` and survives a crash.
- **Empty topic.** A rebuild that reaches the end without having read a message (aborted
  transactions read nothing; tombstones, unknown and malformed messages count) never deletes ontologies:
  it keeps them while there are any, with `Rebuilding` true and `CaughtUp` false, and waits for
  messages, e.g. after Kafka lost its data, until core-ontology republishes. A topic that does not
  exist counts the same way; the reader looks for it again after 1, 2, 4 … up to 60 s.
- **Broker requests.** The reader asks the broker only when it assigns a topic: on start, on restart
  and when a missing topic appears. The watermarks and `offsetsForTimes` come from the consumer; the
  topic id (`DescribeTopics`) and `delete.retention.ms` (`DescribeConfigs`) from an admin client on
  the consumer's connection and login (`DependentAdminClientBuilder`), with no settings of its own.
  On that connection a request waits behind a fetch the broker holds, up to `fetch.wait.max.ms`. An
  idle reader keeps one fetch open, which the broker answers as soon as data arrives, or empty after
  `fetch.wait.max.ms`. A topic is at its end once the reader has consumed up to the high watermark of
  the last fetch answer (with an open transaction, at the end event).
- **Topic id.** The reader compares the topic id with the stored one when it assigns the topic, and
  only then; never on a timer. A topic recreated empty or shorter than the read position fails the
  next fetch (offset out of range); a deleted topic reaches the client's error handler after
  `topic.metadata.propagation.max.ms` (30 s, `UnknownTopicOrPart` or `Local_UnknownPartition`). Both
  restart the reader, which compares the topic id again.
- **Restart.** A read position outside the partition, or a topic deleted or recreated, restarts the
  reader, which then decides as on start. Any other failure, i.e. a database error or a handler that
  throws, restarts it after 1, 2, 4 … up to 60 s; `LastError` shows it.

## Hooks

`IOntologyProjectionHandler` (scoped) has `OnBatchAppliedAsync(OntologyChanges, CancellationToken)`:

| List | Holds |
|---|---|
| `UpsertedOntologies` | `OntologyUpsertedChange`: id, name and `IsNew`; not unchanged content. |
| `DeletedOntologies` | `OntologyDeletedChange`: deleted by a tombstone, or not found by a rebuild. |

- One call per applied batch, with each list in message order; a batch that changes nothing raises
  no call. The end of a rebuild reports net changes in id order, up to 1000 per call.
- The changes are kept per kind, so the order between the lists is not kept: a batch that deletes
  one ontology and creates another reports both, but not which came first. Each key appears in one
  list at most, with its last message of the batch.
- The call runs after the batch is saved, in its scope and transaction: queries through the injected
  DbContext (e.g. `IOntologyCatalog`) see the projection as the batch leaves it, and what the handler
  changes through it is saved after the last handler and commits with the batch and its position, or
  not at all.
- A handler that throws rolls the batch back and the reader restarts; side effects outside the
  database must be idempotent.
- `OnCaughtUpAsync(topic, CancellationToken)` (optional) is called each time the reader reaches the end
  of the topic, also after a start and at the end of a rebuild. A publication is one Kafka transaction
  and becomes readable as a whole, but may be applied in several batches; at the end the projection
  holds each of them in full. The call runs before `CaughtUp` turns true, in a transaction of its own;
  what the handler changes through the DbContext is saved after the last handler. It comes more than
  once for the same state, and a handler that throws restarts the reader, which calls again.
- An exception thrown by a hook rolls back the batch; Npgsql classes some exceptions (for example a
  `TimeoutException`) as transient, so it reaches the caller wrapped in an `InvalidOperationException`
  — use `GetBaseException()` to see it. With `EnableRetryOnFailure` the whole batch, hooks included,
  is retried.

```csharp
builder.Services.AddOntologyProjectionHandler<ClassCheckReset>();

public sealed class ClassCheckReset(MyDbContext db) : IOntologyProjectionHandler
{
    public async Task OnBatchAppliedAsync(OntologyChanges changes, CancellationToken cancellationToken)
    {
        var ontologies = changes.UpsertedOntologies.Select(c => c.OntologyId)
            .Concat(changes.DeletedOntologies.Select(c => c.OntologyId)).ToList();
        await db.ClassChecks.Where(c => ontologies.Contains(c.OntologyId)).ExecuteDeleteAsync(cancellationToken);
    }
}
```

## Queries

`IOntologyCatalog` (scoped) reads all ontologies together; IRIs are matched exactly, results are
ordered in SQL (IRIs ordinally, then ontology id).

| Method | Returns |
|---|---|
| `GetOntologiesAsync()` | `OntologyInfo(OntologyId, Name, UpdatedAt)`, by name (ordinal), then id |
| `GetVersionAsync()` | `OntologyProjectionVersion(OntologyCount, UpdatedAt)`: count and latest change in one SQL query, for caches |
| `FindClassAsync(classUri)` | the class merged over its ontologies (first label by ontology id, union of superclasses), or null |
| `GetClassHierarchyAsync()` | all subclass edges, walked in memory (`GetSuperClasses`, `GetSubClasses`) |
| `GetPredicatesAsync()` | the predicates, one record per ontology |
| `GetRelationsOfClassesAsync(classUris)` | relations listing any of the classes as subject or object, one record per ontology and predicate |
| `GetPredicatesBetweenAsync(subject, object)` | predicates relating the two classes |

`IOntologyQueries` (scoped) exposes the tables as untracked `IQueryable`s of the same DbContext, so
they join with the service's own tables in one SQL query. Only the package writes the tables.

```csharp
// The service's class checks with the label of their class; ClassCheck.ClassUri holds an IRI.
var checks = await (
    from check in db.ClassChecks
    join cls in ontologyQueries.Classes on check.ClassUri equals cls.Uri
    orderby cls.Uri
    select new { check.Id, cls.Label, cls.OntologyId }).ToListAsync(cancellationToken);

// The relations a class may have as subject, with the predicate's label in the same ontology.
var relations = await (
    from subject in ontologyQueries.RelationClasses
    where subject.ClassUri == classUri && subject.Role == OntologyRelationRole.Subject
    join predicate in ontologyQueries.Predicates
        on new { subject.OntologyId, Uri = subject.PropertyUri } equals new { predicate.OntologyId, predicate.Uri } into labels
    from predicate in labels.DefaultIfEmpty()
    select new { subject.OntologyId, subject.PropertyUri, Label = predicate == null ? null : predicate.Label }).ToListAsync(cancellationToken);
```

For tests, `Gaeco.Ontology.Projection.Testing.IOntologyProjector` (scoped) applies an event without
Kafka, handlers included: `ApplyAsync(new OntologyUpserted { OntologyId = id, … })`,
`ApplyAsync(new OntologyDeleted { OntologyId = id })`, with `id` a `Guid`; an event without
`OntologyId` throws a `FormatException`. It decodes and hashes exactly as the reader does. The tests
register it with `services.AddOntologyProjector<TDbContext>()` after `AddOntologyProjection`; a
service does not. For tests only; not while the reader runs.

## Progress

`IOntologyProjectionProgress.Current` (singleton): `Topics` (per topic `Position`, `Pending`,
`Rebuilding`, `CaughtUp`) and over all topics `CaughtUp`, `Rebuilding`, `Pending` and `LastError`.

- `Position` is the read position saved with the data; `Pending` the client's cached high watermark
  minus it, 0 when caught up.
- `CaughtUp` is true only while the saved position is the end of the committed data (partition EOF
  under `read_committed`): at the end the reader saves the end offset, past the commit marker. It is
  false from the moment the reader has read past that end until it saved the batch. The
  core-ontology writes one publication per transaction, so every publication seen is then
  complete. Check it before treating a missing class or ontology as nonexistent.
- `LastError` is the error that last restarted the reader, null again once it saves.

`Changed` is raised after `Current` changed, on the reader's thread; a handler returns at once. One
that throws is logged; the other handlers and the reader go on. A service that sends the progress to
its clients wakes its sender there and sends at most every 500 ms, rather than comparing `Current` on
a timer:

```csharp
progress.Changed += (_, _) => signal.Writer.TryWrite(true); // a Channel<bool> of capacity 1, DropWrite
```

## Memory

The reader holds one batch (at most 2000 messages or 16 MB) and the client's fetch queue (16 MB).
An ontology message is at most 1 MiB; its rows are written from arrays built for the batch. The end
of a rebuild works in blocks of 1000 ontologies in the database; nothing grows with the number of
ontologies in memory.

## Limitations

- PostgreSQL only.
- One running reader per database; more readers on one database only take turns.
- Partition 0 only; the topic has one partition by contract.
- No inference: relations and hierarchy as declared; a class matches a relation only if it is listed
  itself.
- A rebuild reads every message the topic still holds, compacted or not, so it takes longer than the
  number of ontologies suggests.
