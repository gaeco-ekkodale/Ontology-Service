# Interfaces

## API

Swagger UI at `/swagger`, health at `/health`.

| Endpoint | Who | What |
|---|---|---|
| `GET /ontologies` | authenticated | All ontologies with owner, archive state, counts and IRI |
| `GET /Ontology/{id}` | authenticated | One ontology |
| `GET /Ontology/{id}/file` | authenticated | The stored file |
| `GET /Ontology/{id}/classes` | authenticated | The class URIs the file names (classes and ends of relations), sorted |
| `POST /Ontology` | admin | Upload (`multipart/form-data`: `file`, optional `owner`); 201 new, 200 replaced |
| `PUT /Ontology/{id}` | admin | Replace the file of an ontology (`file`, `owner`) |
| `POST /Ontology/check` | admin | Check a file as an upload would (`?replaces={id}` as `PUT` would); stores nothing |
| `POST /Ontology/{id}/archive` | admin | Hand a package's ontology to the admin |
| `GET /Ontology/{id}/removal` | admin | What deleting it takes out of the data model (counts) |
| `DELETE /Ontology/{id}` | admin | Delete metadata and file; 204 |

**Admin** is the policy `Admin`: the token lists the role `Keycloak:AdminRole` (`admin`) in
`resource_access.<Keycloak:AdminClientId>` (`core-platform-config`), the rule the PlatformConfig
client applies as well. Every other caller gets 403. Tokens must name the service's own client
(`KEYCLOAK_CLIENT_ID`, `core-ontology`) in `aud`.

**Replace by IRI.** An upload replaces the ontology stored under the IRI the file declares (the
subject typed `owl:Ontology`, the first by value). A file without IRI replaces the one of the same
owner with the same file name and no IRI. An IRI names one ontology (unique index); a clash answers
409 with the code `IriTaken`.

**Owner and archive.** Every ontology has an `owner`: the package id that brought it, or `admin`
(no or blank `owner` field; at most 200 characters). Only the owner replaces an ontology; otherwise
409 with the code `OwnerConflict` and the current owner. `archive` sets the owner to `admin` and
fills `archivedFrom` and `archivedAt`; the ontology stays stored and published. The PlatformConfig
Server archives the ontologies of a package when it is uninstalled. Uploading an archived ontology
again (by its package or the admin) makes the uploader the owner and clears the archive fields.

**Check.** `POST /Ontology/check` answers `OntologyCheckDto`: `canPublish`, `issues` (codes
`Empty`, `UnsupportedFormat`, `Unreadable`, `NoContent`, `TooLarge`, `NulCharacter`, `IriTooLong`,
`OwnerConflict`, `IriTaken`), `updates` (the ontology it would replace), `classCount`,
`predicateCount`, `relationCount`, `classUris` and `iri`. A refused upload answers 400 with the
same codes in `issues`. What a file must hold: [Architecture](01-architecture.md#reading-a-file).

## Kafka

Topic `ekkodale.gaeco.core-ontology.public.ontologies`, keyed by the ontology id. Topic, events,
headers and JSON form are fixed in `Gaeco.Ontology.Contracts`
([README](../../Packages/Contracts/README.md)):

- `OntologyUpserted`: the full state of one ontology: classes with label and direct superclasses,
  predicates (`owl:ObjectProperty`, and `rdf:Property` unless also a datatype or annotation
  property) with label, and the relations they allow (at most one per predicate, written only with
  at least one IRI domain and one non-datatype IRI range; domains as `Subjects`, ranges as
  `Objects`, never multiplied out).
- `OntologyDeleted`: a tombstone.

Every message carries CloudEvents headers (`ce_specversion`, `ce_type`, `ce_id`, `ce_source` =
client id, `ce_time`). The topic has one partition, `cleanup.policy=compact`,
`delete.retention.ms` 7 days, `segment.ms` and `max.compaction.lag.ms` 1 hour. The broker lets the
client write only `ekkodale.gaeco.core-ontology.*` and use only consumer groups and transactional
ids starting with `core-ontology.`. How the topic is written:
[Architecture](01-architecture.md#publication-cycle).

## Progress hub

SignalR hub `/hubs/progress` (anonymous; counts and ontology ids only), message `ProgressChanged`
with one entry for the source `ontologies`, at most every 500 ms and only on change, plus the
current state on connect. `pending` counts the ontologies of the running cycle not yet done,
`applied` the events sent since nothing was last pending, `subjectId` the ontology of the last event,
`retrying` is set while an ontology of the last cycle failed, `rereading` while the topic is read
back.

## Packages

| Package | What |
|---|---|
| `Gaeco.Ontology.Contracts` | Topic, events, headers, JSON ([README](../../Packages/Contracts/README.md)) |
| `Gaeco.Ontology.Projection` | The topic as tables in a consumer's database ([README](../../Packages/Projection/README.md)) |
