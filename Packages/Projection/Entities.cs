// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Contracts;

namespace Gaeco.Ontology.Projection.Entities;

/// <summary>An ontology, from its last <see cref="OntologyUpserted"/>. Table <c>{tablePrefix}ontology</c>.</summary>
public class ProjectedOntology
{
    /// <summary>The OntologyService id of the ontology; the primary key, <c>uuid</c>.</summary>
    public Guid OntologyId { get; internal set; }

    /// <summary>The display name in gaeco; the ontology id if the event carried none.</summary>
    public string Name { get; internal set; } = string.Empty;

    /// <summary>When the projection last changed the content of the ontology.</summary>
    public DateTimeOffset UpdatedAt { get; internal set; }
}

/// <summary>
/// A class of an ontology (<see cref="OntologyClassContent"/>). Table <c>{tablePrefix}class</c>, key
/// (<see cref="OntologyId"/>, <see cref="Uri"/>).
/// </summary>
public class ProjectedOntologyClass
{
    /// <summary>The OntologyService id of the ontology.</summary>
    public Guid OntologyId { get; internal set; }

    /// <summary>The IRI of the class.</summary>
    public string Uri { get; internal set; } = string.Empty;

    /// <summary>The label, if the ontology gives one.</summary>
    public string? Label { get; internal set; }
}

/// <summary>
/// A direct superclass of a class (<see cref="OntologyClassContent.SubClassOf"/>), one row per edge.
/// Table <c>{tablePrefix}subclass_of</c>, key (<see cref="OntologyId"/>, <see cref="ClassUri"/>,
/// <see cref="ParentUri"/>).
/// </summary>
public class ProjectedOntologySubClassOf
{
    /// <summary>The OntologyService id of the ontology that declares the edge.</summary>
    public Guid OntologyId { get; internal set; }

    /// <summary>The IRI of the subclass.</summary>
    public string ClassUri { get; internal set; } = string.Empty;

    /// <summary>The IRI of the direct superclass.</summary>
    public string ParentUri { get; internal set; } = string.Empty;
}

/// <summary>
/// A predicate the ontology declares (<see cref="OntologyPredicateContent"/>). Table
/// <c>{tablePrefix}predicate</c>, key (<see cref="OntologyId"/>, <see cref="Uri"/>).
/// </summary>
/// <remarks>A relation whose predicate the ontology does not declare is kept, just without a label.</remarks>
public class ProjectedOntologyPredicate
{
    /// <summary>The OntologyService id of the ontology.</summary>
    public Guid OntologyId { get; internal set; }

    /// <summary>The IRI of the predicate.</summary>
    public string Uri { get; internal set; } = string.Empty;

    /// <summary>The label, if the ontology gives one.</summary>
    public string? Label { get; internal set; }
}

/// <summary>The side of a relation a class is on.</summary>
public enum OntologyRelationRole
{
    /// <summary>Among the subjects (<see cref="OntologyRelationContent.Subjects"/>); stored as <c>S</c>.</summary>
    Subject,

    /// <summary>Among the objects (<see cref="OntologyRelationContent.Objects"/>); stored as <c>O</c>.</summary>
    Object,
}

/// <summary>
/// One subject or object class of the relation of a predicate (<see cref="OntologyRelationContent"/>).
/// Table <c>{tablePrefix}relation_class</c>, key (<see cref="OntologyId"/>, <see cref="PropertyUri"/>,
/// <see cref="Role"/>, <see cref="ClassUri"/>).
/// </summary>
/// <remarks>
/// The subjects and objects are stored as lists, never multiplied out: every subject of a predicate
/// may be related to every object of it in the same ontology.
/// </remarks>
public class ProjectedOntologyRelationClass
{
    /// <summary>The OntologyService id of the ontology.</summary>
    public Guid OntologyId { get; internal set; }

    /// <summary>The IRI of the predicate.</summary>
    public string PropertyUri { get; internal set; } = string.Empty;

    /// <summary>Whether the class is a subject or an object of the relation.</summary>
    public OntologyRelationRole Role { get; internal set; }

    /// <summary>The IRI of the class.</summary>
    public string ClassUri { get; internal set; } = string.Empty;
}

/// <summary>
/// The read position in one partition, written in the same transaction as the data. Table
/// <c>{tablePrefix}checkpoint</c>, key (<see cref="Topic"/>, <see cref="Partition"/>).
/// </summary>
internal sealed class OntologyCheckpoint
{
    public string Topic { get; set; } = string.Empty;

    public int Partition { get; set; }

    /// <summary>The offset of the next message to read.</summary>
    public long NextOffset { get; set; }

    /// <summary>The Kafka topic id the offset belongs to, or null for a broker without topic ids.</summary>
    public string? TopicId { get; set; }

    /// <summary>
    /// Written into every ontology the reader writes. A rebuild takes a higher one; at its end the
    /// ontologies with a lower one were not on the topic and are deleted.
    /// </summary>
    public long Generation { get; set; }

    /// <summary>True from the start of a rebuild until its end.</summary>
    public bool Rebuilding { get; set; }

    /// <summary>The consumer group of the reader that wrote the checkpoint; information only.</summary>
    public string ConsumerGroup { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// The content hash of an ontology before the running rebuild first wrote it, so that the rebuild
/// reports only net changes. Table <c>{tablePrefix}ontology_rebuild</c>; empty outside a rebuild.
/// </summary>
internal sealed class OntologyRebuildEntry
{
    public Guid OntologyId { get; set; }

    /// <summary>The content hash before the rebuild, or null if the ontology did not exist.</summary>
    public string? ContentHash { get; set; }
}
