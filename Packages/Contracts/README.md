# Gaeco.Ontology.Contracts

The Kafka contract of core-ontology: the full state of every ontology (classes, class
hierarchy, predicates and the relations they allow), so a consumer needs neither an RDF parser nor
the ontology file. The platform rules (headers, keys, JSON, reading compacted topics, the catch-up
rule) are in the gaeco event contract,
[`docs/developer/06-contract.md`](https://github.com/gaeco-ekkodale/core-event-router/blob/main/docs/developer/06-contract.md) in
the core-event-router repository; this page lists what is specific to the ontology topic.
`Gaeco.Ontology.Projection` keeps the ontologies in a PostgreSQL database with EF Core.

## Topics

| Topic | Key | `ce_type` upsert / tombstone |
|---|---|---|
| `ekkodale.gaeco.core-ontology.public.ontologies` (`OntologyTopics.Ontologies`) | `<ontologyId>` | `OntologyUpserted` / `OntologyDeleted` |

- **Compacted, one partition** (`OntologyTopics.Partitions`, `OntologyTopics.Configs`):
  `cleanup.policy=compact`, `delete.retention.ms=604800000` (tombstones stay 7 days), `segment.ms`
  and `max.compaction.lag.ms` = 1 hour, so a rebuild reads little history.
- **One writer:** core-ontology, with the transactional id `core-ontology.ontologies`. It
  creates the topic and corrects its settings when it starts. One publication is one Kafka
  transaction; there are no end markers.
- **Republish.** If the topic is recreated or disagrees with the core-ontology database (e.g. after
  a restore), the service publishes its state again, in one transaction: an upsert per ontology that
  differs, a tombstone per key it no longer has. A reader rebuilding from the start thus ends its
  rebuild with the whole state.

## Keys

`OntologyEventKeys.Ontology(ontologyId)`: the ontology id in the `D` format (lower-case, with
hyphens). `OntologyEventKeys.TryParseOntology(key, out ontologyId)` reads it back, decoding it first;
it returns false for any other key and never throws. `EncodePart` and `DecodePart` percent-encode a
key part as the contract says (a GUID has nothing to encode).

## Headers

CloudEvents 1.0, Kafka binary content mode, UTF-8, on every message including tombstones
(`OntologyEventHeaders.Create(eventType, source, time, tombstone)`): `ce_specversion=1.0`, `ce_type`,
`ce_id` (a new GUID per message), `ce_source=core-ontology`, `ce_time` (RFC 3339, UTC) and
`content-type: application/json`, which a tombstone does not have.

## Bodies

JSON as `OntologyEventJson.Options` writes it: PascalCase, null properties left out, `false` and `0`
written, GUIDs as lower-case strings with hyphens. At most 1 MiB (`OntologyEventJson.MaxMessageBytes`;
core-ontology rejects larger uploads).

### `OntologyUpserted`

The full state of one ontology; a reader replaces everything it holds for it.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `OntologyId` | string (GUID) | yes | The core-ontology id of the ontology; the same as in the key. |
| `Name` | string | yes | The display name in gaeco (the file name without extension). A reader uses the ontology id when it is empty. |
| `Classes` | array of class | no | The classes, ordered by `Uri`. |
| `Predicates` | array of predicate | no | The predicates, whether or not they have relations, ordered by `Uri`. |
| `Relations` | array of relation | no | The allowed relations, at most one per predicate, ordered by `PropertyUri`. |

A **class** (`OntologyClassContent`) is an IRI declared as `owl:Class` or `rdfs:Class`, or used as
subject or object of `rdfs:subClassOf`. Class IRIs are the identifiers of guideline classifications.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Uri` | string | yes | The IRI of the class. |
| `Label` | string | no | The `rdfs:label`: an English one (`en`, `en-*`), else one without language tag, else any; among several the first by value (ordinal). Absent if the class has none. |
| `SubClassOf` | array of string | no | The direct superclasses (`rdfs:subClassOf` with an IRI object), ordered. Absent if there are none. |

A **predicate** (`OntologyPredicateContent`) is an IRI declared as `owl:ObjectProperty`, or as
`rdf:Property` unless also declared as `owl:DatatypeProperty` or `owl:AnnotationProperty`.

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Uri` | string | yes | The IRI of the predicate. |
| `Label` | string | no | The `rdfs:label`, chosen like the label of a class. |

A **relation** (`OntologyRelationContent`): every subject may be related to every object by the
predicate. The lists are never multiplied out (one predicate of the IFC relation ontology alone
allows 138 × 1,218 pairs).

| Field | JSON | Required | Meaning |
|---|---|---|---|
| `Subjects` | array of string | yes | The subject classes (`rdfs:domain`, IRIs only), ordered; at least one. |
| `PropertyUri` | string | yes | The IRI of the predicate, listed in `Predicates`. `PredicateUri` in .NET. |
| `Objects` | array of string | yes | The object classes (`rdfs:range`, IRIs only, no datatypes such as XSD types or `rdfs:Literal`), ordered; at least one. |

Class expressions such as `owl:unionOf` are left out of domain and range.

```json
{
  "OntologyId": "8f0c2c55-1b2a-4c3d-9e8f-0a1b2c3d4e5f",
  "Name": "IBPDI",
  "Classes": [
    { "Uri": "https://ibpdi.org/ontology/2.0/Address", "Label": "Address" },
    { "Uri": "https://ibpdi.org/ontology/2.0/Building", "Label": "Building" }
  ],
  "Predicates": [
    { "Uri": "https://ibpdi.org/ontology/2.0/addressHasBuilding", "Label": "has building" }
  ],
  "Relations": [
    { "Subjects": ["https://ibpdi.org/ontology/2.0/Address"],
      "PropertyUri": "https://ibpdi.org/ontology/2.0/addressHasBuilding",
      "Objects": ["https://ibpdi.org/ontology/2.0/Building"] }
  ]
}
```

The ontologies apply together: a hierarchy and the relations that use it can come from different
ontologies. There is no inference: the relations and the hierarchy are as declared.

### `OntologyDeleted`

A tombstone: no body; the ontology id is the key.

## Reader rules

- Read with `isolation.level=read_committed`. Once you have caught up (partition EOF), you hold every
  publication you have seen in full; act on the absence of an ontology or class only then.
- The type comes first: skip quietly a message whose value is not null and whose `ce_type` is not
  `OntologyUpserted`, and a tombstone whose key is no ontology key. Both belong to a newer contract
  version.
- A null value is a tombstone, whatever its `ce_type`: delete the ontology of the key.
- The key is the identity, compared as a GUID: a body without `OntologyId` takes the key; a body that
  names another ontology is skipped and logged as an error.
- Every message stands on its own: after compaction there is no order between keys.
- Ignore unknown headers and unknown body properties. Skip a message that cannot be decoded, and only
  that message.
- **Content rules.** core-ontology writes clean content; a reader applies these rules so that a
  message that breaks them does not block the topic, and every reader stores the same:
  - An empty `Name` is replaced by the ontology id.
  - Entries without IRI (`Uri`, `PropertyUri`, a superclass, subject or object that is empty) are
    left out.
  - Of a class or a predicate listed more than once, the first entry counts.
  - Of the relation of a predicate listed more than once, the first entry counts.
  - A superclass, subject or object listed more than once counts once.
  - The order of the entries carries no meaning.

## In .NET

| Type | Holds |
|---|---|
| `OntologyTopics` | `Ontologies`, `Partitions`, `Configs` (read-only) |
| `OntologyEventTypes` | `OntologyUpserted`, `OntologyDeleted`, `IsKnown(type)` |
| `OntologyEventKeys` | `Ontology(id)`, `TryParseOntology(key, out id)`, `EncodePart`, `DecodePart` |
| `OntologyEventHeaders` | the header names and values, `Create(type, source, time, tombstone = false)` |
| `OntologyEventJson` | `Options`, `MaxMessageBytes`, `Serialize`, `SerializeToUtf8Bytes`, `Deserialize<T>`, `Read(key, type, value)` |
| `OntologyEvent` | `OntologyUpserted`, `OntologyDeleted`; each has `Topic` and `ToKey()` |

`OntologyEventJson.Read` applies the reader rules up to the content rules: it returns null for a
message to skip quietly, and throws `FormatException` (no key; a key that is no ontology key; a body
that names another ontology) or `JsonException` (no JSON of the type) for a malformed one.

```csharp
// message: a Confluent.Kafka Message<string, byte[]?>.
var type = message.Headers?.TryGetLastBytes(OntologyEventHeaders.Type, out var t) == true ? Encoding.UTF8.GetString(t) : null;
switch (OntologyEventJson.Read(message.Key, type, message.Value))   // throws for a malformed message
{
    case OntologyUpserted upserted: /* replace everything held for upserted.OntologyId */ break;
    case OntologyDeleted deleted: /* delete deleted.OntologyId */ break;
    case null: /* a newer contract version: skip */ break;
}

// Writing, as core-ontology does.
var upserted = new OntologyUpserted { OntologyId = id, Name = "IBPDI", Classes = classes, Predicates = predicates, Relations = relations };
var headers = new Headers();
foreach (var (name, value) in OntologyEventHeaders.Create(OntologyEventTypes.OntologyUpserted, "core-ontology", DateTimeOffset.UtcNow))
    headers.Add(name, Encoding.UTF8.GetBytes(value));
producer.Produce(upserted.Topic, new Message<string, byte[]?> { Key = upserted.ToKey(), Value = OntologyEventJson.SerializeToUtf8Bytes(upserted), Headers = headers });
```
