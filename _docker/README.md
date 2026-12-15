# Ontologies

Stores the ontologies, which say how classifications may be connected. Only relations an ontology
allows can be created in gaeco. Every module reads them from the events the service publishes.

- **ontology-server**: the API, reached through Traefik at `ONTOLOGY_SERVER_HOSTNAME`.
- **ontology-postgres**: PostgreSQL for the ontology metadata, the publishing state and the Kafka read positions.

The ontology files are kept in the S3 storage at `S3_ADDRESS`. There is no UI of its own: admins
upload ontologies on the data model page of PlatformConfig, apps through their package.

User guide and developer docs: `docs/` in the repository.
