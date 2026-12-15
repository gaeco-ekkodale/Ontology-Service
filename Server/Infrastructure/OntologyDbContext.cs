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

namespace Gaeco.Ontology.Infrastructure;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

/// <summary>
/// Represents the database context for the ontology service, providing access to the underlying database
/// and managing the entity models.
/// </summary>
public class OntologyDbContext : DbContext
{
    /// <summary>The unique index on <see cref="Ontology.Iri"/>; an empty IRI (a file that declares none) is left out.</summary>
    public const string IriIndex = "IX_ontology_iri";

    /// <summary>
    /// Gets or sets the <see cref="DbSet{TEntity}"/> for the <see cref="Ontology"/> metadata entities.
    /// </summary>
    public DbSet<Ontology> Ontologies { get; set; }

    /// <summary>Gets the publication state, one row per ontology on the topic.</summary>
    public DbSet<OntologyPublication> OntologyPublications => Set<OntologyPublication>();

    /// <summary>Gets what the publication knows of the topics it writes.</summary>
    public DbSet<TopicPosition> TopicPositions => Set<TopicPosition>();

    public OntologyDbContext(DbContextOptions<OntologyDbContext> options) : base(options)
    {
    }

    /// <summary>
    /// Configures the model that was discovered by convention from the entity types.
    /// </summary>
    /// <param name="modelBuilder">The builder being used to construct the model for this context.</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Ontology>().HasKey(x => x.Id);
        modelBuilder.Entity<Ontology>().HasIndex(x => x.Iri)
            .IsUnique()
            .HasFilter("iri <> ''")
            .HasDatabaseName(IriIndex);

        base.OnModelCreating(modelBuilder);
    }
}
