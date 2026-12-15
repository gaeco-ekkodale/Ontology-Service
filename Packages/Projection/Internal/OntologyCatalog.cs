// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations.Schema;
using Gaeco.Ontology.Projection.Entities;
using Microsoft.EntityFrameworkCore;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>The <see cref="IOntologyQueries"/> of <typeparamref name="TDbContext"/>.</summary>
internal sealed class OntologyQueries<TDbContext>(TDbContext db) : IOntologyQueries where TDbContext : DbContext
{
    public IQueryable<ProjectedOntology> Ontologies => db.Set<ProjectedOntology>().AsNoTracking();

    public IQueryable<ProjectedOntologyClass> Classes => db.Set<ProjectedOntologyClass>().AsNoTracking();

    public IQueryable<ProjectedOntologySubClassOf> SubClassOf => db.Set<ProjectedOntologySubClassOf>().AsNoTracking();

    public IQueryable<ProjectedOntologyPredicate> Predicates => db.Set<ProjectedOntologyPredicate>().AsNoTracking();

    public IQueryable<ProjectedOntologyRelationClass> RelationClasses => db.Set<ProjectedOntologyRelationClass>().AsNoTracking();
}

/// <summary>The state of the projection as one row.</summary>
internal sealed class VersionRow
{
    [Column("ontology_count")]
    public int OntologyCount { get; set; }

    [Column("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Reads the projection tables of <typeparamref name="TDbContext"/>, untracked; orders in SQL.</summary>
/// <remarks>The IRI columns have collation "C", so ordering by them is ordinal.</remarks>
internal sealed class OntologyCatalog<TDbContext>(TDbContext db) : IOntologyCatalog where TDbContext : DbContext
{
    private readonly OntologyQueries<TDbContext> _tables = new(db);

    /// <inheritdoc />
    public async Task<IReadOnlyList<OntologyInfo>> GetOntologiesAsync(CancellationToken cancellationToken = default) =>
        await _tables.Ontologies
            .OrderBy(o => EF.Functions.Collate(o.Name, "C")).ThenBy(o => o.OntologyId)
            .Select(o => new OntologyInfo(o.OntologyId, o.Name, o.UpdatedAt))
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<OntologyProjectionVersion> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        var version = await db.Database.SqlQueryRaw<VersionRow>(
                $"SELECT count(*)::int AS ontology_count, max(updated_at) AS updated_at FROM {db.Table<ProjectedOntology>()}")
            .SingleAsync(cancellationToken);
        return new OntologyProjectionVersion(version.OntologyCount, version.UpdatedAt);
    }

    /// <inheritdoc />
    public async Task<OntologyClass?> FindClassAsync(string classUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(classUri);
        var declarations = await _tables.Classes
            .Where(c => c.Uri == classUri)
            .OrderBy(c => c.OntologyId)
            .Select(c => new { c.OntologyId, c.Label })
            .ToListAsync(cancellationToken);
        if (declarations.Count == 0)
            return null;

        var parents = await _tables.SubClassOf
            .Where(p => p.ClassUri == classUri)
            .Select(p => p.ParentUri)
            .Distinct()
            .OrderBy(p => p)
            .ToListAsync(cancellationToken);

        return new OntologyClass(
            classUri,
            declarations.Select(c => c.Label).FirstOrDefault(l => l is not null),
            parents,
            declarations.Select(c => c.OntologyId).ToList());
    }

    /// <inheritdoc />
    public async Task<OntologyClassHierarchy> GetClassHierarchyAsync(CancellationToken cancellationToken = default)
    {
        var edges = await _tables.SubClassOf
            .Select(p => new { p.ClassUri, p.ParentUri })
            .Distinct()
            .ToListAsync(cancellationToken);
        return new OntologyClassHierarchy(edges.Select(e => (e.ClassUri, e.ParentUri)));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OntologyPredicate>> GetPredicatesAsync(CancellationToken cancellationToken = default) =>
        await _tables.Predicates
            .OrderBy(p => p.Uri).ThenBy(p => p.OntologyId)
            .Select(p => new OntologyPredicate(p.Uri, p.Label, p.OntologyId))
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<OntologyRelation>> GetRelationsOfClassesAsync(
        IEnumerable<string> classUris, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(classUris);
        var uris = classUris.Distinct(StringComparer.Ordinal).ToArray();
        if (uris.Length == 0)
            return [];

        var relationClasses = _tables.RelationClasses;
        var predicates = _tables.Predicates;
        var rows = await relationClasses
            .Where(r => relationClasses.Any(m => m.OntologyId == r.OntologyId && m.PropertyUri == r.PropertyUri && uris.Contains(m.ClassUri)))
            .OrderBy(r => r.PropertyUri).ThenBy(r => r.OntologyId).ThenBy(r => r.ClassUri)
            .Select(r => new
            {
                r.OntologyId,
                r.PropertyUri,
                r.Role,
                r.ClassUri,
                Label = predicates.Where(p => p.OntologyId == r.OntologyId && p.Uri == r.PropertyUri).Select(p => p.Label).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        // Grouping keeps the order of the rows.
        return rows
            .GroupBy(r => (r.OntologyId, r.PropertyUri))
            .Select(g => new OntologyRelation(
                g.Where(r => r.Role == OntologyRelationRole.Subject).Select(r => r.ClassUri).ToList(),
                g.Key.PropertyUri,
                g.First().Label,
                g.Where(r => r.Role == OntologyRelationRole.Object).Select(r => r.ClassUri).ToList(),
                g.Key.OntologyId))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OntologyPredicate>> GetPredicatesBetweenAsync(
        string subjectClassUri, string objectClassUri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjectClassUri);
        ArgumentNullException.ThrowIfNull(objectClassUri);
        var relationClasses = _tables.RelationClasses;
        var predicates = _tables.Predicates;
        return await relationClasses
            .Where(s => s.Role == OntologyRelationRole.Subject && s.ClassUri == subjectClassUri
                && relationClasses.Any(o => o.OntologyId == s.OntologyId && o.PropertyUri == s.PropertyUri
                    && o.Role == OntologyRelationRole.Object && o.ClassUri == objectClassUri))
            .OrderBy(s => s.PropertyUri).ThenBy(s => s.OntologyId)
            .Select(s => new OntologyPredicate(
                s.PropertyUri,
                predicates.Where(p => p.OntologyId == s.OntologyId && p.Uri == s.PropertyUri).Select(p => p.Label).FirstOrDefault(),
                s.OntologyId))
            .ToListAsync(cancellationToken);
    }
}
