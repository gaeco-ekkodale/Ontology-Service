// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Gaeco.Ontology.Contracts;

/// <summary>The Kafka topic of the ontologies; fixed by the contract.</summary>
/// <remarks>
/// <see cref="Partitions"/> partition, compacted (<see cref="Configs"/>): per key (the ontology id)
/// the latest message is kept. A delete is a tombstone. The OntologyService is the only writer.
/// </remarks>
public static class OntologyTopics
{
    /// <summary><see cref="OntologyEventTypes.OntologyUpserted"/> and tombstones (<see cref="OntologyEventTypes.OntologyDeleted"/>).</summary>
    public const string Ontologies = "ekkodale.gaeco.core-ontology.public.ontologies";

    /// <summary>The number of partitions.</summary>
    public const int Partitions = 1;

    /// <summary>
    /// The topic settings of the contract: compacted, tombstones kept for 7 days (a reader with unread
    /// messages older than that reads from the start), and a replaced value gone within about two hours,
    /// so a rebuild reads little history.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Configs { get; } = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>
    {
        ["cleanup.policy"] = "compact",
        ["delete.retention.ms"] = "604800000",
        ["segment.ms"] = "3600000",
        ["max.compaction.lag.ms"] = "3600000",
    });
}

/// <summary>
/// The Kafka headers of the ontology messages: CloudEvents 1.0, Kafka binary content mode. Values are
/// UTF-8 strings. Tombstones carry them as well, without <see cref="ContentType"/>.
/// </summary>
public static class OntologyEventHeaders
{
    /// <summary><c>1.0</c>.</summary>
    public const string SpecVersion = "ce_specversion";

    /// <summary>The event type, one of <see cref="OntologyEventTypes"/>.</summary>
    public const string Type = "ce_type";

    /// <summary>A unique id of the event, a new GUID per message.</summary>
    public const string Id = "ce_id";

    /// <summary>The writer, as its Keycloak client id, e.g. <c>core-ontology</c>. Informational.</summary>
    public const string Source = "ce_source";

    /// <summary>When the event occurred, RFC 3339 in UTC. Informational.</summary>
    public const string Time = "ce_time";

    /// <summary><c>application/json</c>; absent on a tombstone.</summary>
    public const string ContentType = "content-type";

    /// <summary>The value of <see cref="SpecVersion"/>.</summary>
    public const string SpecVersionValue = "1.0";

    /// <summary>The value of <see cref="ContentType"/>.</summary>
    public const string JsonContentType = "application/json";

    /// <summary>The headers of one message, with a new <see cref="Id"/> on each call.</summary>
    /// <param name="eventType">One of <see cref="OntologyEventTypes"/>.</param>
    /// <param name="source">The writer's Keycloak client id.</param>
    /// <param name="time">When the event occurred.</param>
    /// <param name="tombstone">Whether the message is a tombstone, which has no <see cref="ContentType"/>.</param>
    public static IReadOnlyList<KeyValuePair<string, string>> Create(string eventType, string source, DateTimeOffset time, bool tombstone = false)
    {
        var headers = new List<KeyValuePair<string, string>>(6)
        {
            new(SpecVersion, SpecVersionValue),
            new(Type, eventType),
            new(Id, Guid.NewGuid().ToString("D")),
            new(Source, source),
            new(Time, time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)),
        };
        if (!tombstone)
            headers.Add(new(ContentType, JsonContentType));
        return headers;
    }
}

/// <summary>The values of <see cref="OntologyEventHeaders.Type"/>.</summary>
public static class OntologyEventTypes
{
    /// <summary>Body: <see cref="Gaeco.Ontology.Contracts.OntologyUpserted"/>.</summary>
    public const string OntologyUpserted = "OntologyUpserted";

    /// <summary>A tombstone: no body; the ontology id is the key.</summary>
    public const string OntologyDeleted = "OntologyDeleted";

    /// <summary>
    /// Whether <paramref name="eventType"/> belongs to this contract version. Readers skip unknown
    /// types quietly.
    /// </summary>
    public static bool IsKnown(string? eventType) => eventType is OntologyUpserted or OntologyDeleted;
}

/// <summary>
/// The Kafka message keys. A key part is percent-encoded (every UTF-8 byte except
/// <c>A-Z a-z 0-9 - _ . ~</c> becomes <c>%XX</c>); a GUID has nothing to encode.
/// </summary>
public static class OntologyEventKeys
{
    /// <summary>The key of an ontology: its id in the "D" format (lower-case, with hyphens).</summary>
    /// <param name="ontologyId">The OntologyService id of the ontology.</param>
    public static string Ontology(Guid ontologyId) => ontologyId.ToString("D");

    /// <summary>Reads a key of <see cref="OntologyTopics.Ontologies"/>; false if it is none. Never throws.</summary>
    /// <param name="key">The message key.</param>
    /// <param name="ontologyId">The ontology.</param>
    public static bool TryParseOntology(string? key, out Guid ontologyId)
    {
        ontologyId = Guid.Empty;
        return key is not null && Guid.TryParse(DecodePart(key), out ontologyId);
    }

    /// <summary>Percent-encodes one key part.</summary>
    /// <param name="part">The part.</param>
    public static string EncodePart(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var builder = new StringBuilder(part.Length);
        foreach (var b in Encoding.UTF8.GetBytes(part))
        {
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9'
                or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                builder.Append((char)b);
            else
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    /// <summary>Decodes one percent-encoded key part.</summary>
    /// <param name="part">The part.</param>
    public static string DecodePart(string part) => Uri.UnescapeDataString(part);
}

/// <summary>An event of one ontology: <see cref="OntologyUpserted"/> or <see cref="OntologyDeleted"/>.</summary>
public abstract record OntologyEvent
{
    /// <summary>Only the event types of this contract derive from it.</summary>
    private protected OntologyEvent()
    {
    }

    /// <summary>The OntologyService id of the ontology; the same as in the key.</summary>
    [JsonPropertyOrder(-1)]
    public Guid OntologyId { get; init; }

    /// <summary>The topic the event belongs to.</summary>
    [JsonIgnore]
    public string Topic => OntologyTopics.Ontologies;

    /// <summary>The message key of the event (<see cref="OntologyEventKeys.Ontology"/>).</summary>
    public string ToKey() => OntologyEventKeys.Ontology(OntologyId);
}

/// <summary>
/// The full state of an ontology. A consumer replaces everything it holds for the ontology with it.
/// </summary>
public sealed record OntologyUpserted : OntologyEvent
{
    /// <summary>The display name of the ontology in gaeco (the file name without extension).</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The classes with label and superclasses, ordered by <see cref="OntologyClassContent.Uri"/>.</summary>
    public IReadOnlyList<OntologyClassContent>? Classes { get; init; }

    /// <summary>The predicates with label, ordered by <see cref="OntologyPredicateContent.Uri"/>.</summary>
    public IReadOnlyList<OntologyPredicateContent>? Predicates { get; init; }

    /// <summary>
    /// The allowed relations, at most one per predicate, ordered by
    /// <see cref="OntologyRelationContent.PredicateUri"/>.
    /// </summary>
    public IReadOnlyList<OntologyRelationContent>? Relations { get; init; }
}

/// <summary>
/// The ontology was deleted. On the topic this is a tombstone, a message without a value; the type
/// carries its key to the reader and is never serialized.
/// </summary>
public sealed record OntologyDeleted : OntologyEvent;
