// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Ontology.Api.Services.Publishing;

/// <summary>
/// Whether the next publication cycle compares the topic with its record before it sends: at service
/// start and after a failed cycle. In between, the offsets the broker gives the sent messages show
/// whether the topic still continues where the record says.
/// </summary>
public sealed class OntologyTopicCheck
{
    /// <summary>Gets or sets a value indicating whether the check is due.</summary>
    public bool Due { get; set; } = true;
}
