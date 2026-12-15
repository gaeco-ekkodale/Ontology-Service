// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Ontology.Domain.Repositories;

/// <summary>
/// Saving failed because another ontology is stored under the same IRI, e.g. one a concurrent upload
/// stored first. Nothing was saved.
/// </summary>
public sealed class OntologyIriTakenException(Exception inner)
    : Exception("Another ontology is stored under the same IRI.", inner);
