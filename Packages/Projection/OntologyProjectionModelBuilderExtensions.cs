// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Projection.Entities;
using Microsoft.EntityFrameworkCore;

namespace Gaeco.Ontology.Projection;

/// <summary>Maps the projection tables into the service's DbContext.</summary>
public static class OntologyProjectionModelBuilderExtensions
{
    /// <summary>The column of the rebuild generation, a shadow property of <see cref="ProjectedOntology"/>.</summary>
    internal const string Generation = "Generation";

    /// <summary>The column of the content hash, a shadow property of <see cref="ProjectedOntology"/>.</summary>
    internal const string ContentHash = "ContentHash";

    /// <summary>
    /// Maps the tables <c>{tablePrefix}ontology</c>, <c>{tablePrefix}class</c>,
    /// <c>{tablePrefix}subclass_of</c>, <c>{tablePrefix}predicate</c>, <c>{tablePrefix}relation_class</c>,
    /// <c>{tablePrefix}ontology_rebuild</c> and <c>{tablePrefix}checkpoint</c>, e.g.
    /// <c>ontology_class</c> for <c>"ontology_"</c>. Call it from <c>OnModelCreating</c>, then add a
    /// migration. PostgreSQL only.
    /// </summary>
    /// <param name="modelBuilder">The model builder of the DbContext.</param>
    /// <param name="tablePrefix">Lowercase letters, digits and <c>_</c>, ending with <c>_</c>, e.g. <c>"ontology_"</c>.</param>
    /// <param name="schema">The database schema of the tables, or null for the default schema.</param>
    /// <returns>The model builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="tablePrefix"/> is not such a prefix.</exception>
    public static ModelBuilder ApplyOntologyProjection(this ModelBuilder modelBuilder, string tablePrefix, string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ValidateTablePrefix(tablePrefix);

        modelBuilder.Entity<ProjectedOntology>(e =>
        {
            e.ToTable(tablePrefix + "ontology", schema);
            e.HasKey(o => o.OntologyId);
            e.Property(o => o.OntologyId).HasColumnName("ontology_id");
            e.Property(o => o.Name).HasColumnName("name");
            e.Property(o => o.UpdatedAt).HasColumnName("updated_at");
            e.Property<long>(Generation).HasColumnName("generation");
            e.Property<string>(ContentHash).HasColumnName("content_hash").IsRequired();
        });

        // FindClassAsync: the declarations of a class.
        modelBuilder.Entity<ProjectedOntologyClass>(e =>
        {
            e.ToTable(tablePrefix + "class", schema);
            e.HasKey(c => new { c.OntologyId, c.Uri });
            e.HasIndex(c => c.Uri);
            e.Property(c => c.OntologyId).HasColumnName("ontology_id");
            e.Property(c => c.Uri).HasColumnName("uri").UseCollation("C");
            e.Property(c => c.Label).HasColumnName("label");
        });

        // FindClassAsync: the superclasses of a class.
        modelBuilder.Entity<ProjectedOntologySubClassOf>(e =>
        {
            e.ToTable(tablePrefix + "subclass_of", schema);
            e.HasKey(s => new { s.OntologyId, s.ClassUri, s.ParentUri });
            e.HasIndex(s => s.ClassUri);
            e.Property(s => s.OntologyId).HasColumnName("ontology_id");
            e.Property(s => s.ClassUri).HasColumnName("class_uri").UseCollation("C");
            e.Property(s => s.ParentUri).HasColumnName("parent_uri").UseCollation("C");
        });

        modelBuilder.Entity<ProjectedOntologyPredicate>(e =>
        {
            e.ToTable(tablePrefix + "predicate", schema);
            e.HasKey(p => new { p.OntologyId, p.Uri });
            e.Property(p => p.OntologyId).HasColumnName("ontology_id");
            e.Property(p => p.Uri).HasColumnName("uri").UseCollation("C");
            e.Property(p => p.Label).HasColumnName("label");
        });

        // The key serves the classes of a relation, the (class_uri, role) index the relations of a class.
        modelBuilder.Entity<ProjectedOntologyRelationClass>(e =>
        {
            e.ToTable(tablePrefix + "relation_class", schema);
            e.HasKey(r => new { r.OntologyId, r.PropertyUri, r.Role, r.ClassUri });
            e.HasIndex(r => new { r.ClassUri, r.Role });
            e.Property(r => r.OntologyId).HasColumnName("ontology_id");
            e.Property(r => r.PropertyUri).HasColumnName("property_uri").UseCollation("C");
            e.Property(r => r.Role).HasColumnName("role")
                .HasConversion(role => role == OntologyRelationRole.Subject ? "S" : "O", value => value == "S" ? OntologyRelationRole.Subject : OntologyRelationRole.Object)
                .HasMaxLength(1);
            e.Property(r => r.ClassUri).HasColumnName("class_uri").UseCollation("C");
        });

        modelBuilder.Entity<OntologyRebuildEntry>(e =>
        {
            e.ToTable(tablePrefix + "ontology_rebuild", schema);
            e.HasKey(r => r.OntologyId);
            e.Property(r => r.OntologyId).HasColumnName("ontology_id");
            e.Property(r => r.ContentHash).HasColumnName("content_hash");
        });

        modelBuilder.Entity<OntologyCheckpoint>(e =>
        {
            e.ToTable(tablePrefix + "checkpoint", schema);
            e.HasKey(c => new { c.Topic, c.Partition });
            e.Property(c => c.Topic).HasColumnName("topic").UseCollation("C");
            e.Property(c => c.Partition).HasColumnName("partition");
            e.Property(c => c.NextOffset).HasColumnName("next_offset");
            e.Property(c => c.TopicId).HasColumnName("topic_id");
            e.Property(c => c.Generation).HasColumnName("generation");
            e.Property(c => c.Rebuilding).HasColumnName("rebuilding");
            e.Property(c => c.ConsumerGroup).HasColumnName("consumer_group");
            e.Property(c => c.UpdatedAt).HasColumnName("updated_at");
        });

        return modelBuilder;
    }

    internal static void ValidateTablePrefix(string tablePrefix)
    {
        ArgumentNullException.ThrowIfNull(tablePrefix);
        if (tablePrefix.Length < 2 || tablePrefix[^1] != '_'
            || !tablePrefix.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
        {
            throw new ArgumentException(
                $"The table prefix \"{tablePrefix}\" is invalid: use lowercase letters, digits and '_', ending with '_' after at least one other character, e.g. \"ontology_\".",
                nameof(tablePrefix));
        }
    }
}
