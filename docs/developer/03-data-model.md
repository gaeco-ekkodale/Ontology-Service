# Data model

PostgreSQL, database `OntologyServiceDB`. The API applies pending migrations on start. The files are
in the S3 bucket `ontology`; the format of a file is in
[Ontology files](../user/01-ontology-files.md).

| Table | Columns | What |
|---|---|---|
| `ontology` | `id`, name, file name, format (`ttl`/`rdf`), content type, bucket, object key, etag, size, `class_count`, `predicate_count`, `relation_count`, `iri`, `owner`, `archived_from`, `archived_at`, created/updated | The metadata of an ontology; the file is in the bucket `ontology`. Every upload gets a new object key; the old file is removed once the replacement is committed. |
| `ontology_publication` | `ontology_id`, `hash` (SHA-256 of the last upsert value, empty if unknown), `object_key` (file it was built from) | What the topic holds per ontology. No row: no event or a tombstone. |
| `topic_position` | `topic`, `topic_id`, `next_offset` | The topic id and end after the last commit or read back. |
