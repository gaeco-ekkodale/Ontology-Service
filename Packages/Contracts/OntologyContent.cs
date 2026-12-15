// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text.Json.Serialization;

namespace Gaeco.Ontology.Contracts;

/// <summary>
/// A class of the ontology: an IRI declared as <c>owl:Class</c> or <c>rdfs:Class</c>, or used as
/// subject or object of <c>rdfs:subClassOf</c>.
/// </summary>
/// <remarks>
/// Class IRIs are the same strings as the identifiers of guideline classifications.
/// </remarks>
public sealed record OntologyClassContent
{
    /// <summary>The IRI of the class.</summary>
    public string Uri { get; init; } = string.Empty;

    /// <summary>
    /// The <c>rdfs:label</c>: an English one (language tag <c>en</c> or <c>en-*</c>), else one
    /// without language tag, else any; among several the first by value (ordinal). Absent if the
    /// class has none.
    /// </summary>
    public string? Label { get; init; }

    /// <summary>
    /// The direct superclasses (<c>rdfs:subClassOf</c> with an IRI object), ordered. Consumers that
    /// need the transitive hierarchy resolve it themselves, across all ontologies.
    /// </summary>
    public IReadOnlyList<string>? SubClassOf { get; init; }
}

/// <summary>
/// A predicate of the ontology, whether or not it has relations: an IRI declared as
/// <c>owl:ObjectProperty</c>, or as <c>rdf:Property</c> unless also declared as
/// <c>owl:DatatypeProperty</c> or <c>owl:AnnotationProperty</c>.
/// </summary>
public sealed record OntologyPredicateContent
{
    /// <summary>The IRI of the predicate.</summary>
    public string Uri { get; init; } = string.Empty;

    /// <summary>The <c>rdfs:label</c>, chosen like <see cref="OntologyClassContent.Label"/>.</summary>
    public string? Label { get; init; }
}

/// <summary>
/// The relations a predicate allows between classes, as subject, predicate and object like a
/// relation on the graph state topics, with the subjects and objects as lists.
/// </summary>
/// <remarks>
/// <para>
/// Every subject in <see cref="Subjects"/> may be related to every object in <see cref="Objects"/>
/// by <see cref="PredicateUri"/>. The lists are never multiplied out: one predicate of the IFC
/// relation ontology alone allows 138 × 1,218 pairs.
/// </para>
/// <para>
/// The OntologyService writes at most one entry per predicate, and only with at least one subject
/// and one object; a consumer may rely on that. <c>rdfs:domain</c> gives the subjects,
/// <c>rdfs:range</c> the objects, IRIs only (class expressions such as <c>owl:unionOf</c> are left
/// out). Datatype ranges (XSD types, <c>rdfs:Literal</c>, <c>rdf:langString</c> and the like) are
/// no objects.
/// </para>
/// </remarks>
public sealed record OntologyRelationContent
{
    /// <summary>The subject classes, ordered.</summary>
    public IReadOnlyList<string> Subjects { get; init; } = [];

    /// <summary>The IRI of the predicate, listed in <see cref="OntologyUpserted.Predicates"/>.</summary>
    /// <remarks>Named <c>PropertyUri</c> in the JSON.</remarks>
    [JsonPropertyName("PropertyUri")]
    public string PredicateUri { get; init; } = string.Empty;

    /// <summary>The object classes, ordered.</summary>
    public IReadOnlyList<string> Objects { get; init; } = [];
}
