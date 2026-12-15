// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Api.Validation;

namespace Gaeco.Ontology.Api.DTOs;

/// <summary>
/// What uploading an ontology file would do, worked out without storing or publishing anything.
/// </summary>
public sealed record OntologyCheckDto
{
    /// <summary>Whether the file can be uploaded: it has no <see cref="Issues"/>.</summary>
    public bool CanPublish => Issues.Count == 0;

    /// <summary>Why the file cannot be uploaded; empty when it can.</summary>
    public required IReadOnlyList<OntologyIssue> Issues { get; init; }

    /// <summary>
    /// The name of the ontology the file would replace: the one given in <c>replaces</c>, else the one
    /// an upload replaces (the one with the IRI, or same file name of the same owner for a file without IRI);
    /// <c>null</c> when it adds one.
    /// </summary>
    public string? Updates { get; init; }

    /// <summary>
    /// The IRI the file declares the ontology under (<c>owl:Ontology</c>); <c>null</c> when it declares
    /// none. An IRI names one ontology: an upload replaces the one stored under it.
    /// </summary>
    public string? Iri { get; init; }

    /// <summary>The classes the ontology declares.</summary>
    public int ClassCount { get; init; }

    /// <summary>The predicates the ontology declares.</summary>
    public int PredicateCount { get; init; }

    /// <summary>The relations the ontology allows, one per predicate.</summary>
    public int RelationCount { get; init; }

    /// <summary>
    /// Every class URI the ontology names, as a declared class or as a subject or object of a
    /// relation, sorted; to be held against the classifications of the guidelines.
    /// </summary>
    public IReadOnlyList<string> ClassUris { get; init; } = [];
}
