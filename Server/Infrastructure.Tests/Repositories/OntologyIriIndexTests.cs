// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Microsoft.EntityFrameworkCore;
using Gaeco.Ontology.Domain.Repositories;
using Gaeco.Ontology.Infrastructure.Repositories;

namespace Gaeco.Ontology.Infrastructure.Tests.Repositories;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

/// <summary>The unique index on the IRI, on PostgreSQL with the migrations applied.</summary>
public class OntologyIriIndexTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_iri_names_one_ontology_and_files_without_iri_are_left_out()
    {
        if (fixture.SkipReason is not null)
            Assert.Skip(fixture.SkipReason);
        await using (var reset = fixture.CreateContext())
            await reset.Database.ExecuteSqlRawAsync("TRUNCATE ontology", Ct);

        await using (var context = fixture.CreateContext())
        {
            var repository = new OntologyMetadataRepository(context);
            repository.Add(Declaring("http://example.org/one"));
            repository.Add(Declaring(null));
            repository.Add(Declaring(null));
            await repository.SaveChangesAsync(Ct);
        }

        await using (var context = fixture.CreateContext())
        {
            var repository = new OntologyMetadataRepository(context);
            repository.Add(Declaring("http://example.org/one"));
            await Assert.ThrowsAsync<OntologyIriTakenException>(() => repository.SaveChangesAsync(Ct));
        }
    }

    private static Ontology Declaring(string? iri)
    {
        var id = Guid.NewGuid();
        var ontology = new Ontology(id, "name", "name.ttl", "ttl", "text/turtle", "ontology", $"ttl/{id}.ttl", "etag", 1,
            DateTimeOffset.UtcNow);
        ontology.Declares(1, 0, 0, iri);
        return ontology;
    }
}
