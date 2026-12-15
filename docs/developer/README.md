# core-ontology for developers

core-ontology stores the ontologies of gaeco (`.ttl` or `.rdf` files) and publishes their content
(classes, hierarchy, predicates, allowed relations) on a compacted Kafka topic; the event router and
other services read it with `Gaeco.Ontology.Projection`. It has no UI; PlatformConfig and the
packages of apps upload through its API.

## Pages

1. [Architecture](01-architecture.md): parts, reading a file, the publication cycle, restoring from a backup
2. [Interfaces](02-interfaces.md): REST API, the Kafka topic, progress hub, packages
3. [Data model](03-data-model.md): files in S3 and the tables
4. [Configuration](04-configuration.md): settings and `.env` variables
5. [Development](05-development.md): running from the IDE, tests, database migrations
6. [Memory](06-memory.md): runtime settings and what the service holds in memory
