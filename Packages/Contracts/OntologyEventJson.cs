// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gaeco.Ontology.Contracts;

/// <summary>
/// The JSON form of the message bodies: PascalCase names, null properties left out, <c>false</c> and
/// <c>0</c> written, ids as strings. Reading is case-insensitive.
/// </summary>
public static class OntologyEventJson
{
    /// <summary>The upper bound for one message body; the OntologyService rejects larger uploads.</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    /// <summary>The options the producer writes with; also usable to read. Read-only.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    /// <summary>Serializes a body, or a part of one, to UTF-8.</summary>
    public static byte[] SerializeToUtf8Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>Serializes an event to UTF-8 as its concrete type, also when typed as <see cref="OntologyEvent"/>.</summary>
    public static byte[] SerializeToUtf8Bytes(OntologyEvent ontologyEvent) =>
        JsonSerializer.SerializeToUtf8Bytes(ontologyEvent, ontologyEvent.GetType(), Options);

    /// <summary>Serializes a body, or a part of one.</summary>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Serializes an event as its concrete type, also when typed as <see cref="OntologyEvent"/>.</summary>
    public static string Serialize(OntologyEvent ontologyEvent) => JsonSerializer.Serialize(ontologyEvent, ontologyEvent.GetType(), Options);

    /// <summary>Reads a body without the rules of <see cref="Read(string?, string?, byte[])"/>.</summary>
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>Reads a UTF-8 body without the rules of <see cref="Read(string?, string?, byte[])"/>.</summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json) => JsonSerializer.Deserialize<T>(utf8Json, Options);

    /// <summary>
    /// Reads a message of the topic. Returns null for a message of a newer contract version, which
    /// readers skip quietly: a value with an event type that is no upsert of this version, or a
    /// tombstone whose key is none of this version. A tombstone (null value) is an
    /// <see cref="OntologyDeleted"/> with the id of its key, whatever its event type.
    /// </summary>
    /// <remarks>
    /// The key is the identity: an id missing in the body is taken from the key, an id that differs from
    /// the key fails.
    /// </remarks>
    /// <param name="key">The message key, <see cref="OntologyEventKeys.Ontology"/>.</param>
    /// <param name="eventType">The value of the <see cref="OntologyEventHeaders.Type"/> header, or null.</param>
    /// <param name="value">The message value.</param>
    /// <param name="tombstone">True if the message value is null.</param>
    /// <exception cref="FormatException">The message has no key, an upsert has a key that is no ontology key, or a body names another ontology than its key.</exception>
    /// <exception cref="JsonException">The body is not JSON of the event type.</exception>
    public static OntologyEvent? Read(string? key, string? eventType, ReadOnlySpan<byte> value, bool tombstone)
    {
        if (!tombstone && eventType != OntologyEventTypes.OntologyUpserted)
            return null;
        if (string.IsNullOrEmpty(key))
            throw new FormatException("The message has no key.");
        var isOntology = OntologyEventKeys.TryParseOntology(key, out var ontologyId);
        if (tombstone)
            return isOntology ? new OntologyDeleted { OntologyId = ontologyId } : null;
        if (!isOntology)
            throw new FormatException($"The key {key} is no ontology key.");

        var upserted = Deserialize<OntologyUpserted>(value) ?? throw new JsonException("The body is null.");
        if (upserted.OntologyId == Guid.Empty)
            return upserted with { OntologyId = ontologyId };
        if (upserted.OntologyId != ontologyId)
            throw new FormatException($"The body names ontology {upserted.OntologyId}, the key {key}.");
        return upserted;
    }

    /// <inheritdoc cref="Read(string?, string?, ReadOnlySpan{byte}, bool)"/>
    public static OntologyEvent? Read(string? key, string? eventType, byte[]? value) =>
        Read(key, eventType, value, value is null);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            // Labels contain umlauts and quotes; the bodies never end up in HTML as is.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
