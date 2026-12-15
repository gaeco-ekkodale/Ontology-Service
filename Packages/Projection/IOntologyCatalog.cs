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

namespace Gaeco.Ontology.Projection;

/// <summary>
/// Reads the ontology projection: classes, class hierarchy, predicates and relations of all
/// ontologies together. Scoped.
/// </summary>
/// <remarks>
/// <para>
/// The ontologies of the platform apply together, so every read is a union over all of them; a
/// hierarchy and the relations using it can come from different ontologies. Classes are merged per
/// IRI (<see cref="OntologyClass"/>); predicates and relations are one record per ontology
/// (<see cref="OntologyPredicate.OntologyId"/>, <see cref="OntologyRelation.OntologyId"/>), as two
/// ontologies may declare the same predicate differently.
/// </para>
/// <para>
/// IRIs are matched exactly (collation "C"); a class matches a relation only if it is listed as a
/// subject or object itself, not through the hierarchy. Combine with
/// <see cref="GetClassHierarchyAsync"/> to include superclasses or subclasses. Results are ordered in
/// SQL, ordinally by IRI, then by ontology id. For joins of your own use <see cref="IOntologyQueries"/>.
/// </para>
/// </remarks>
public interface IOntologyCatalog
{
    /// <summary>All ontologies, ordered by name (ordinal), then id.</summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<OntologyInfo>> GetOntologiesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// A marker that changes whenever the projection changes, cheap to read: a consumer that caches
    /// the hierarchy or labels compares it before using the cache.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<OntologyProjectionVersion> GetVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// A class merged over all ontologies that declare it: the first label by ontology id and the
    /// union of their direct superclasses. Null when no ontology declares the class.
    /// </summary>
    /// <param name="classUri">The IRI of the class.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<OntologyClass?> FindClassAsync(string classUri, CancellationToken cancellationToken = default);

    /// <summary>The hierarchy of all ontologies, loaded in one query, for walking it many times.</summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<OntologyClassHierarchy> GetClassHierarchyAsync(CancellationToken cancellationToken = default);

    /// <summary>The predicates the ontologies declare, one record per ontology, with or without relations.</summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<OntologyPredicate>> GetPredicatesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The relations that list any of the classes as a subject or an object, e.g. a class together
    /// with its superclasses. One record per ontology and predicate, with all its subjects and objects.
    /// </summary>
    /// <param name="classUris">The IRIs of the classes.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<OntologyRelation>> GetRelationsOfClassesAsync(IEnumerable<string> classUris, CancellationToken cancellationToken = default);

    /// <summary>
    /// The predicates that relate the two classes: <paramref name="subjectClassUri"/> among the
    /// subjects and <paramref name="objectClassUri"/> among the objects of one relation. One record
    /// per ontology.
    /// </summary>
    /// <param name="subjectClassUri">The IRI of the subject's class.</param>
    /// <param name="objectClassUri">The IRI of the object's class.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<IReadOnlyList<OntologyPredicate>> GetPredicatesBetweenAsync(
        string subjectClassUri, string objectClassUri, CancellationToken cancellationToken = default);
}

/// <summary>
/// Untracked queries over the projection tables, for services that join them with their own data
/// in SQL. Scoped. Prefer <see cref="IOntologyCatalog"/> where it covers the need.
/// </summary>
/// <remarks>
/// Only the package writes the tables. The entities' setters are internal to the package, and the
/// queries are untracked, so nothing read here can be saved back by accident; do not write the tables
/// through the DbContext either. The IRI columns have collation "C".
/// </remarks>
public interface IOntologyQueries
{
    /// <summary>The ontologies.</summary>
    IQueryable<ProjectedOntology> Ontologies { get; }

    /// <summary>The classes, one row per ontology and class.</summary>
    IQueryable<ProjectedOntologyClass> Classes { get; }

    /// <summary>The direct subclass edges, one row per ontology, class and parent.</summary>
    IQueryable<ProjectedOntologySubClassOf> SubClassOf { get; }

    /// <summary>The declared predicates, one row per ontology and predicate.</summary>
    IQueryable<ProjectedOntologyPredicate> Predicates { get; }

    /// <summary>The subject and object classes of the relations, one row per ontology, predicate, role and class.</summary>
    IQueryable<ProjectedOntologyRelationClass> RelationClasses { get; }
}

/// <summary>An ontology, as <see cref="IOntologyCatalog"/> returns it.</summary>
/// <param name="OntologyId">The OntologyService id of the ontology.</param>
/// <param name="Name">The display name in gaeco.</param>
/// <param name="UpdatedAt">When the projection last changed the ontology.</param>
public sealed record OntologyInfo(Guid OntologyId, string Name, DateTimeOffset UpdatedAt);

/// <summary>
/// The state of the projection as a whole: equal values mean nothing changed in between. Upserts
/// move <see cref="UpdatedAt"/> forward, deletions lower <see cref="OntologyCount"/>.
/// </summary>
/// <param name="OntologyCount">The number of ontologies.</param>
/// <param name="UpdatedAt">The latest change of any ontology; null without ontologies.</param>
public sealed record OntologyProjectionVersion(int OntologyCount, DateTimeOffset? UpdatedAt);

/// <summary>A class, merged over every ontology that declares it.</summary>
/// <param name="Uri">The IRI of the class.</param>
/// <param name="Label">The first label in the order of <paramref name="OntologyIds"/>; null if no ontology labels it.</param>
/// <param name="SubClassOf">The direct superclasses declared in any of the ontologies, distinct, ordered ordinally.</param>
/// <param name="OntologyIds">The ids of the ontologies that declare the class, ordered.</param>
public sealed record OntologyClass(string Uri, string? Label, IReadOnlyList<string> SubClassOf, IReadOnlyList<Guid> OntologyIds);

/// <summary>A predicate of one ontology.</summary>
/// <param name="Uri">The IRI of the predicate.</param>
/// <param name="Label">The label the ontology gives it; null if it gives none or does not declare the predicate.</param>
/// <param name="OntologyId">The OntologyService id of the ontology this record comes from.</param>
public sealed record OntologyPredicate(string Uri, string? Label, Guid OntologyId);

/// <summary>
/// The relation a predicate allows in one ontology: every subject may be related to every object.
/// A predicate with relations in several ontologies is one record per ontology; the consumer
/// decides how to combine them.
/// </summary>
/// <param name="Subjects">The subject classes, ordered ordinally.</param>
/// <param name="PropertyUri">The IRI of the predicate.</param>
/// <param name="Label">The label of the predicate in this ontology; null if it gives none or does not declare the predicate.</param>
/// <param name="Objects">The object classes, ordered ordinally.</param>
/// <param name="OntologyId">The OntologyService id of the ontology this record comes from.</param>
public sealed record OntologyRelation(
    IReadOnlyList<string> Subjects,
    string PropertyUri,
    string? Label,
    IReadOnlyList<string> Objects,
    Guid OntologyId);

/// <summary>
/// The class hierarchy of all ontologies together, in memory: the union of every ontology's direct
/// subclass edges. Returned by <see cref="IOntologyCatalog.GetClassHierarchyAsync"/>.
/// </summary>
/// <remarks>
/// A snapshot: it does not follow later events. Immutable, so it can be shared between threads and
/// cached, e.g. until <see cref="IOntologyCatalog.GetVersionAsync"/> changes. The walks are
/// cycle-safe, never return the class they start from, and order the result by distance (direct
/// parents or children first), ordinally within one distance. Class IRIs are compared ordinally; an
/// unknown IRI has neither superclasses nor subclasses.
/// </remarks>
public sealed class OntologyClassHierarchy
{
    private readonly Dictionary<string, List<string>> _parents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _children = new(StringComparer.Ordinal);

    internal OntologyClassHierarchy(IEnumerable<(string ClassUri, string ParentUri)> edges)
    {
        foreach (var (classUri, parentUri) in edges.Distinct())
        {
            Add(_parents, classUri, parentUri);
            Add(_children, parentUri, classUri);
        }
    }

    /// <summary>The transitive superclasses of a class, nearest first.</summary>
    /// <param name="classUri">The IRI of the class.</param>
    public IReadOnlyList<string> GetSuperClasses(string classUri) => Walk(classUri, _parents);

    /// <summary>The transitive subclasses of a class, nearest first.</summary>
    /// <param name="classUri">The IRI of the class.</param>
    public IReadOnlyList<string> GetSubClasses(string classUri) => Walk(classUri, _children);

    private static void Add(Dictionary<string, List<string>> map, string from, string to)
    {
        if (!map.TryGetValue(from, out var list))
            map[from] = list = [];
        list.Add(to);
    }

    /// <summary>Breadth-first along <paramref name="next"/>, one distance at a time.</summary>
    private static List<string> Walk(string start, Dictionary<string, List<string>> next)
    {
        ArgumentNullException.ThrowIfNull(start);
        var visited = new HashSet<string>(StringComparer.Ordinal) { start };
        var result = new List<string>();
        var level = new List<string> { start };
        while (level.Count > 0)
        {
            var nextLevel = new List<string>();
            foreach (var uri in level)
            {
                if (!next.TryGetValue(uri, out var neighbours))
                    continue;
                foreach (var neighbour in neighbours)
                {
                    if (visited.Add(neighbour))
                        nextLevel.Add(neighbour);
                }
            }
            nextLevel.Sort(StringComparer.Ordinal);
            result.AddRange(nextLevel);
            level = nextLevel;
        }
        return result;
    }
}
