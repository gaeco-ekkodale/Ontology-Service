# Configuration

The server reads its settings from `appsettings*.json` and environment variables (`__` for `:`).
`_docker/docker-compose.yml` sets them from the `.env` variables; `_docker/.env.schema.yaml` is
the schema the AppOrchestrator fills.

| Setting | `.env` variable | What |
|---|---|---|
| `KEYCLOAK_CLIENT_ID` | fixed `core-ontology` | The service's client: audience of its API, Kafka login, `ce_source` |
| `KEYCLOAK_CLIENT_SECRET` | `KEYCLOAK_CLIENT_SECRET` | Its secret; label `app.client.secret`, the platform creates the client with it |
| `Keycloak__ServerUrl`, `Keycloak__Realm` | `KEYCLOAK_SERVER_HOSTNAME`, `KEYCLOAK_REALM` | Token issuer |
| `Keycloak__AdminClientId`, `Keycloak__AdminRole` | (`appsettings.json`) | Who is admin: `core-platform-config` / `admin` |
| `Kafka__Address` | `KAFKA_ADDRESS` | The broker |
| `Kafka__TokenEndpoint` | `KEYCLOAK_URL`, `KEYCLOAK_REALM` | Token endpoint for the Kafka login (inside the Docker network) |
| `Postgres__Host`, `__Port`, `__User`, `__Password`, `__Database` | `ONTOLOGY_POSTGRES_PASSWORD` | The database |
| `S3__Address`, `S3__AccessKey`, `S3__SecretKey` | `S3_ADDRESS`, `S3_ACCESS_KEY`, `S3_SECRET_KEY` | Object storage; bucket `S3__OntologyBucket`, default `ontology` |
| `OpenTelemetry__OtlpEndpoint` | `OTLP_ENDPOINT` | OTLP collector |
| `AllowedCorsOrigins__ServerUrl` | `PLUGINHOST_CLIENT_HOSTNAME` | The PluginHost the browser calls from |

The server does not start without the Keycloak client, Kafka, S3 and OpenTelemetry settings.
To change the data model from a client that logs in with another Keycloak client, set
`Keycloak__AdminClientId` to that client.
