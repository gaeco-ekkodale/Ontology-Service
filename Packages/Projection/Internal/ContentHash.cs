// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Security.Cryptography;
using Gaeco.Ontology.Contracts;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>
/// The content hash of a projected key: the SHA-256 (lower-case hex) of its projected content as JSON
/// (<see cref="OntologyEventJson.Options"/>), stored in the key's row. An upsert with the stored hash is
/// no change, however its body is written: property order and properties the reader does not project
/// make no difference.
/// </summary>
internal static class ContentHash
{
    /// <summary>The hash of <paramref name="content"/>, a type that holds exactly what is projected.</summary>
    public static string Of<T>(T content) => Convert.ToHexStringLower(SHA256.HashData(OntologyEventJson.SerializeToUtf8Bytes(content)));
}
