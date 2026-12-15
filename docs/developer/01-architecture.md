# Architecture

core-ontology stores the ontologies of gaeco (`.ttl` or `.rdf` files) and publishes their content
on a compacted Kafka topic. The file lives in the S3 object storage, its metadata and the
publication state in PostgreSQL. The service has no UI; PlatformConfig and the packages of apps
upload through its API.

Where the [Guideline service](https://github.com/gaeco-ekkodale/Guideline-Service) defines what
things are, the ontology defines how they may be connected; the event router reads the ontologies
and rejects a relation they do not allow.

## Parts

| Project | What |
|---|---|
| `Server/Api` | ASP.NET Core with FastEndpoints: endpoints (`Endpoints/Ontologies/`), reading and checking files (`Services/OntologyReader.cs`, `Validation/`), the publication (`Services/Publishing/`, `Messaging/`), the progress hub (`Hubs/`) |
| `Server/Domain` | Models (`Ontology`, `OntologyPublication`, `TopicPosition`) and repository interfaces |
| `Server/Infrastructure` | EF Core `OntologyDbContext`, migrations, repositories for PostgreSQL and S3 |
| `Packages/Contracts` | `Gaeco.Ontology.Contracts`: topic, events, headers, JSON ([README](../../Packages/Contracts/README.md)) |
| `Packages/Projection` | `Gaeco.Ontology.Projection`: the topic as tables in a consumer's database ([README](../../Packages/Projection/README.md)) |

## Reading a file

`OntologyReader` streams the triples with dotNetRdf and keeps only `rdf:type`,
`rdfs:label`, `rdfs:subClassOf`, `rdfs:domain` and `rdfs:range`; no RDF graph is built. A file that
does not parse, has no classes or predicates, or whose event would exceed
`OntologyValidator.MaxBodyBytes` (1008 KiB: 1 MiB less 16 KiB for key and headers) is refused.
The service never changes the content of an ontology.

## Publication cycle

The events are published from what is stored, not queued with the change; the topic is in
[Interfaces](02-interfaces.md#kafka).
`OntologyPublicationHostedService` runs a cycle right after a change through the API
(`OntologyPublicationSignal`) and every 10 s otherwise. A cycle (`OntologiesPublisher`) holds a
PostgreSQL advisory lock, so only one instance publishes; the producer is transactional with the
fixed `transactional.id` `core-ontology.ontologies`, so Kafka fences any other instance too.

1. **Producer**: initialized at start (this aborts a transaction a crashed instance left open).
2. **Topic** (`KafkaTopicAdmin`): created if missing with the contract's settings; differing
   settings are set back with a warning; more than one partition fails the cycle.
3. **Read back**: the topic id and end are compared with `topic_position`. On the first
   publication and whenever they disagree (topic recreated, lost messages, restored database,
   aborted transaction), the committed messages are read back (`KafkaTopicReader`,
   `read_committed`, no consumer group) and the publication state becomes what the topic holds
   (`TopicFold`).
4. **Diff and send**: an ontology whose object key equals the recorded one is unchanged and its
   file is not read. For every other one the event is built from the file and sent if its SHA-256
   differs from the recorded hash. A tombstone goes out for every recorded ontology no longer
   stored. One cycle is one Kafka transaction; every message must get the next offset of the
   record, otherwise the transaction is aborted, the topic read back and the cycle sent again.
   After the commit the new end is recorded.

Steps 1 to 3 run after the start, after a failed cycle and while nothing is recorded. A retriable
commit error is retried up to 3 times; a fatal one disposes the producer, and the next cycle
starts over with a new producer and a read back. A file that cannot be read is logged and skipped;
the next cycle tries again.

## Restoring from a backup

- **This service's database** (with the object storage of the same time): the topic is longer than
  the record; the read back and diff send the older state again and a tombstone for every ontology
  uploaded after the backup.
- **Kafka or the topic**: the diff sends what the topic lacks or holds differently and a tombstone
  for what only the topic has. Consumers with `Gaeco.Ontology.Projection` rebuild when the topic id
  changed or their position lies outside the partition.
- **A consumer's database**: its checkpoint goes back with its data; it reads on from there.

A database restored without the object storage of the same time points at files that may be gone;
those ontologies are skipped with an error until uploaded again.
