<div align="center">
  <img src="https://raw.githubusercontent.com/gaeco-ekkodale/.github/main/assets/gaeco_logo_horizontal_color.png" width="200" alt="gaeco logo">

  # core-ontology

  <em>Manages the gaeco ontology (RDF/OWL/Turtle) that defines which relationships between classifications are allowed.</em>

  [![License](https://img.shields.io/badge/license-fair--code-blue.svg)](LICENSE.md)
  [![Version](https://img.shields.io/github/v/release/gaeco-ekkodale/core-ontology)](../../releases)

  [gaeco-ekkodale Organization](https://github.com/gaeco-ekkodale) · [All Repos](https://github.com/orgs/gaeco-ekkodale/repositories)
</div>

---

gaeco (Graphs for Architecture, Engineering, Construction, Operations) is an event-driven microservice platform for BIM data management. It translates external building-industry standards (IFC, IBPDI, Brick Schema, ASHRAE 223 and others) into a shared, versioned classification and relationship model (Guideline + Ontology) and exposes consistent, graph-based building data (Instance) across use cases and departments — without forcing every consumer onto one rigid schema. Built for organizations managing building/portfolio data across disconnected departmental systems (construction, facilities management, leasing, accounting) that need automatic, reliable data propagation instead of manual, error-prone hand-offs.

> This project is licensed under the [Source Available](LICENSE.md). Source code is viewable and usable; commercial use is restricted.

---

## What it does

core-ontology stores the ontologies of gaeco: `.ttl` or `.rdf` files that say which relations
between classifications are allowed. Where the [Guideline service](https://github.com/gaeco-ekkodale/Guideline-Service)
defines what things are, the ontology defines how they may be connected. The service publishes the
content of every ontology (classes, hierarchy, predicates, allowed relations) on a Kafka topic; the
event router and other services read it with the package `Gaeco.Ontology.Projection`. It has no UI:
admins upload through [PlatformConfig](https://github.com/gaeco-ekkodale/PlatformConfig), apps
through their package.

## Running it

core-ontology is part of the gaeco platform core and runs with it; see the
[quickstart](https://github.com/gaeco-ekkodale/gaeco).

## Develop locally

Needs Docker, the .NET 10 SDK and the local gaeco stack (Keycloak, Kafka, S3).

```bash
cd _docker
cp .env.example .env
docker compose up -d --build     # docker-compose.yml + docker-compose.override.yml
```

The image restores the `Gaeco.*` packages with the build secret `nugetconfig`
(`../../_docker/docker-compose-files/nuget.config`). Ports on `127.0.0.1`: API `5023`
(Swagger at `/swagger`), PostgreSQL `5025`.

```bash
dotnet run --project Server/Api      # appsettings.Development.json, http://localhost:5023
dotnet test Gaeco.Ontology.sln       # Docker needed (Testcontainers)
```

| Folder | What |
|---|---|
| `Server/Api`, `Server/Domain`, `Server/Infrastructure` | The service |
| `Packages/Contracts` | `Gaeco.Ontology.Contracts`: the Kafka contract ([README](Packages/Contracts/README.md)) |
| `Packages/Projection` | `Gaeco.Ontology.Projection`: the topic as tables for consumers ([README](Packages/Projection/README.md)) |
| `_docker` | Compose files, env schemas and the package manifest for the AppOrchestrator |

## Documentation

- [User docs](docs/user/): [ontology files](docs/user/01-ontology-files.md) (what an ontology decides
  and how to write one), [uploading and replacing](docs/user/02-uploading-and-replacing.md),
  [when a relation is refused](docs/user/03-troubleshooting.md)
- [Developer docs](docs/developer/): [architecture](docs/developer/01-architecture.md),
  [interfaces](docs/developer/02-interfaces.md), [data model](docs/developer/03-data-model.md),
  [configuration](docs/developer/04-configuration.md), [development](docs/developer/05-development.md),
  [memory](docs/developer/06-memory.md)

## License

[Source Available](LICENSE.md)
