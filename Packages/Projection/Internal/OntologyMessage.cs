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
using Gaeco.Ontology.Contracts;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>A decoded message: the ontology and its new rows, or null rows for a tombstone.</summary>
internal sealed record OntologyMessage(Guid OntologyId, OntologyRows? Rows)
{
    /// <summary>The message of an event.</summary>
    /// <exception cref="FormatException">The event has no ontology id.</exception>
    public static OntologyMessage From(OntologyEvent ontologyEvent)
    {
        var id = ontologyEvent.OntologyId;
        if (id == Guid.Empty)
            throw new FormatException($"An {ontologyEvent.GetType().Name} without an OntologyId.");
        return ontologyEvent switch
        {
            OntologyDeleted => new(id, null),
            OntologyUpserted upserted => new(id, OntologyRows.From(id, upserted)),
            _ => throw new FormatException($"{ontologyEvent.GetType().Name} is no event of the ontology topic."),
        };
    }
}

/// <summary>
/// The rows an upsert stores, after the reading rules, and the hash of their content.
/// </summary>
/// <remarks>
/// The reading rules: an empty name becomes the ontology id; entries without IRI are left out; of a
/// class, a predicate or the relation of a predicate listed more than once the first entry counts;
/// a superclass, subject or object listed more than once is stored once.
/// </remarks>
internal sealed class OntologyRows
{
    public required string Name { get; init; }

    /// <summary>The content hash of the rows (<see cref="Internal.ContentHash"/>), independent of their order in the message.</summary>
    public required string ContentHash { get; init; }

    public required IReadOnlyList<(string Uri, string? Label)> Classes { get; init; }

    public required IReadOnlyList<(string ClassUri, string ParentUri)> SubClassOf { get; init; }

    public required IReadOnlyList<(string Uri, string? Label)> Predicates { get; init; }

    public required IReadOnlyList<(string PropertyUri, OntologyRelationRole Role, string ClassUri)> RelationClasses { get; init; }

    /// <summary>The number of relations, one per predicate.</summary>
    public required int Relations { get; init; }

    /// <summary>The predicates with more than one relation; their first one counts.</summary>
    public required IReadOnlyList<string> RepeatedRelations { get; init; }

    public static OntologyRows From(Guid ontologyId, OntologyUpserted upserted)
    {
        var classes = new List<(string, string?)>();
        var subClassOf = new List<(string, string)>();
        var classUris = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in upserted.Classes ?? [])
        {
            if (c is null || string.IsNullOrEmpty(c.Uri) || !classUris.Add(c.Uri))
                continue;
            classes.Add((c.Uri, c.Label));
            foreach (var parent in Distinct(c.SubClassOf))
                subClassOf.Add((c.Uri, parent));
        }

        var predicates = new List<(string, string?)>();
        var predicateUris = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in upserted.Predicates ?? [])
        {
            if (p is not null && !string.IsNullOrEmpty(p.Uri) && predicateUris.Add(p.Uri))
                predicates.Add((p.Uri, p.Label));
        }

        var relationClasses = new List<(string, OntologyRelationRole, string)>();
        var relationUris = new HashSet<string>(StringComparer.Ordinal);
        var repeated = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var r in upserted.Relations ?? [])
        {
            if (r is null || string.IsNullOrEmpty(r.PredicateUri))
                continue;
            if (!relationUris.Add(r.PredicateUri))
            {
                repeated.Add(r.PredicateUri);
                continue;
            }
            foreach (var subject in Distinct(r.Subjects))
                relationClasses.Add((r.PredicateUri, OntologyRelationRole.Subject, subject));
            foreach (var obj in Distinct(r.Objects))
                relationClasses.Add((r.PredicateUri, OntologyRelationRole.Object, obj));
        }

        var name = string.IsNullOrEmpty(upserted.Name) ? ontologyId.ToString("D") : upserted.Name;
        return new OntologyRows
        {
            Name = name,
            ContentHash = Hash(name, classes, subClassOf, predicates, relationClasses),
            Classes = classes,
            SubClassOf = subClassOf,
            Predicates = predicates,
            RelationClasses = relationClasses,
            Relations = relationUris.Count,
            RepeatedRelations = [.. repeated],
        };
    }

    /// <summary>The hash of the rows in ordinal order: the order of the entries carries no meaning.</summary>
    private static string Hash(
        string name,
        List<(string Uri, string? Label)> classes,
        List<(string ClassUri, string ParentUri)> subClassOf,
        List<(string Uri, string? Label)> predicates,
        List<(string PropertyUri, OntologyRelationRole Role, string ClassUri)> relationClasses) =>
        Internal.ContentHash.Of(new OntologyContent(
            name,
            [.. classes.OrderBy(c => c.Uri, StringComparer.Ordinal).Select(c => new LabeledUri(c.Uri, c.Label))],
            [.. subClassOf.OrderBy(s => s.ClassUri, StringComparer.Ordinal).ThenBy(s => s.ParentUri, StringComparer.Ordinal)
                .Select(s => new SubClass(s.ClassUri, s.ParentUri))],
            [.. predicates.OrderBy(p => p.Uri, StringComparer.Ordinal).Select(p => new LabeledUri(p.Uri, p.Label))],
            [.. relationClasses.OrderBy(r => r.PropertyUri, StringComparer.Ordinal).ThenBy(r => r.Role).ThenBy(r => r.ClassUri, StringComparer.Ordinal)
                .Select(r => new RelationClass(r.PropertyUri, r.Role, r.ClassUri))]));

    /// <summary>The projected content of an ontology, hashed for <see cref="ContentHash"/>.</summary>
    private sealed record OntologyContent(
        string Name, IReadOnlyList<LabeledUri> Classes, IReadOnlyList<SubClass> SubClassOf,
        IReadOnlyList<LabeledUri> Predicates, IReadOnlyList<RelationClass> RelationClasses);

    private sealed record LabeledUri(string Uri, string? Label);

    private sealed record SubClass(string ClassUri, string ParentUri);

    private sealed record RelationClass(string PropertyUri, OntologyRelationRole Role, string ClassUri);

    private static IEnumerable<string> Distinct(IReadOnlyList<string>? uris) =>
        (uris ?? []).Where(u => !string.IsNullOrEmpty(u)).Distinct(StringComparer.Ordinal);
}
