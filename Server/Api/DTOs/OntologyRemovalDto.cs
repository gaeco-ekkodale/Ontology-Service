// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Ontology.Api.DTOs;

/// <summary>
/// What deleting an ontology takes out of the data model: what its file declares.
/// </summary>
public sealed record OntologyRemovalDto
{
    /// <summary>The classes the ontology declares.</summary>
    public int ClassCount { get; init; }

    /// <summary>The predicates the ontology declares.</summary>
    public int PredicateCount { get; init; }

    /// <summary>The relations between classes the ontology allows.</summary>
    public int RelationCount { get; init; }
}
