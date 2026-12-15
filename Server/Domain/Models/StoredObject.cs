// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Ontology.Domain.Models;

/// <summary>
/// Describes an object that was written to the object storage.
/// </summary>
/// <param name="ObjectKey">The object key (path) within the bucket.</param>
/// <param name="Etag">The entity tag the object storage assigned to the stored content.</param>
public record StoredObject(string ObjectKey, string Etag);
