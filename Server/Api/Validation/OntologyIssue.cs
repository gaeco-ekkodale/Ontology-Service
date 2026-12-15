// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Ontology.Api.Validation;

/// <summary>Why an ontology file cannot be stored or published.</summary>
/// <param name="Code">What is wrong, one of <see cref="OntologyIssueCodes"/>.</param>
/// <param name="Message">The reason as a sentence.</param>
public sealed record OntologyIssue(string Code, string Message);

/// <summary>The codes of <see cref="OntologyIssue"/>.</summary>
public static class OntologyIssueCodes
{
    /// <summary>The file is missing or empty.</summary>
    public const string Empty = "Empty";

    /// <summary>The file is neither Turtle (.ttl) nor RDF/XML (.rdf).</summary>
    public const string UnsupportedFormat = "UnsupportedFormat";

    /// <summary>The file does not parse in its format.</summary>
    public const string Unreadable = "Unreadable";

    /// <summary>The file declares no class and no predicate.</summary>
    public const string NoContent = "NoContent";

    /// <summary>The ontology does not fit into one Kafka message.</summary>
    public const string TooLarge = "TooLarge";

    /// <summary>A name, label or IRI holds a NUL character, which PostgreSQL text cannot store.</summary>
    public const string NulCharacter = "NulCharacter";

    /// <summary>An IRI is longer than <see cref="OntologyValidator.MaxIriBytes"/>.</summary>
    public const string IriTooLong = "IriTooLong";

    /// <summary>
    /// The ontology the file replaces, or the one stored under its IRI, belongs to another owner
    /// (<see cref="Domain.Models.OntologyOwner"/>); an upload is answered with 409.
    /// </summary>
    public const string OwnerConflict = "OwnerConflict";

    /// <summary>
    /// Another ontology is stored under the IRI of the file: an IRI names one ontology, whatever its
    /// owner. A replace is answered with 409, and so is an upload that a concurrent one beat to the IRI.
    /// </summary>
    public const string IriTaken = "IriTaken";

    /// <summary>The ontology was valid but could not be stored.</summary>
    public const string NotStored = "NotStored";
}
