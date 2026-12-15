// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Gaeco.Ontology.Domain.Models;

/// <summary>
/// What the topic holds for one ontology: the hash of the body of its last <c>OntologyUpserted</c>,
/// and the file that body was built from. An ontology without a row has no event on the topic, or its
/// last one is a delete.
/// </summary>
[Table("ontology_publication")]
public class OntologyPublication
{
    /// <summary>Gets the id of the ontology.</summary>
    [Key]
    [Column("ontology_id")]
    public Guid OntologyId { get; private set; }

    /// <summary>Gets the SHA-256 of the published event body, as lower-case hex.</summary>
    [Required]
    [MaxLength(64)]
    [Column("hash")]
    public string Hash { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the object key of the file the published body was read from, or null if the body is only
    /// known from reading the topic back. While it equals <see cref="Ontology.ObjectKey"/>, the
    /// ontology is unchanged (a new file always gets a new key, and the name changes only with the
    /// file), so the file is not read; otherwise the next cycle reads it and compares the hash.
    /// </summary>
    [MaxLength(300)]
    [Column("object_key")]
    public string? ObjectKey { get; private set; }

    /// <summary>Initializes a new instance of the <see cref="OntologyPublication"/> class.</summary>
    /// <param name="ontologyId">The id of the ontology.</param>
    public OntologyPublication(Guid ontologyId)
    {
        OntologyId = ontologyId;
    }

    /// <summary>Records the body the topic holds for the ontology.</summary>
    /// <param name="hash">The hash of the event body.</param>
    /// <param name="objectKey">The object key of the file the body was read from, or null if it was read back from the topic.</param>
    public void Published(string hash, string? objectKey)
    {
        Hash = hash;
        ObjectKey = objectKey;
    }

    /// <remarks>Required by Entity Framework Core for materialization.</remarks>
    private OntologyPublication()
    {
    }
}
