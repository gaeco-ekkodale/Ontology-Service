# Development

## Running from the IDE

`dotnet run --project Server/Api` uses `appsettings.Development.json`: API on
`http://localhost:5023` (Swagger at `/swagger`), PostgreSQL on `localhost:5025` (start
`ontology-postgres` from the compose files), Kafka, Keycloak and S3 of the local gaeco stack.

## Tests

```bash
dotnet test Gaeco.Ontology.sln
```

`Server/Infrastructure.Tests` and `Packages/Projection.Tests` start PostgreSQL and Kafka with
Testcontainers, so Docker must be running.

## Database migrations

EF Core with PostgreSQL; the API applies pending migrations on start. Run from the repository root
with dotnet-ef 10.0.x:

```bash
dotnet dnx dotnet-ef@10.0.12 --yes -- migrations add AddSomething \
  --project ./Server/Infrastructure/Infrastructure.csproj --startup-project ./Server/Api/Api.csproj

dotnet dnx dotnet-ef@10.0.12 --yes -- migrations has-pending-model-changes \
  --project ./Server/Infrastructure/Infrastructure.csproj --startup-project ./Server/Api/Api.csproj
```

Use a PascalCase name and commit the migration with its `.Designer.cs` and the model snapshot.
