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
using Gaeco.Ontology.Api.Messaging;

namespace Gaeco.Ontology.Api.Services.Publishing;

/// <summary>
/// The state of the compacted topic from its committed messages read back in order: the last
/// message per key.
/// </summary>
internal sealed class TopicFold
{
    /// <summary>The hash of a value that is no upsert of this contract: matches no body, so it is sent again.</summary>
    public const string Unsettled = "";

    // Per key the hash of its last value, or null for a tombstone. Only hashes are kept, not the values.
    private readonly Dictionary<string, string?> _keys = new(StringComparer.Ordinal);

    /// <summary>Folds the next message.</summary>
    public void Add(TopicMessage message)
    {
        if (message.Key is null)
            return;
        if (message.Value is null)
        {
            _keys[message.Key] = null;
            return;
        }
        message.Headers.TryGetValue(OntologyEventHeaders.Type, out var eventType);
        _keys[message.Key] = eventType == OntologyEventTypes.OntologyUpserted ? OntologiesPublisher.Hash(message.Value) : Unsettled;
    }

    /// <summary>
    /// The ontologies with a value on the topic, with the hash of the value, and the other keys with
    /// a value (not an ontology id in the "D" format), which get a tombstone.
    /// </summary>
    public (Dictionary<Guid, string> Ontologies, List<string> ForeignKeys) Complete()
    {
        var ontologies = new Dictionary<Guid, string>();
        var foreign = new List<string>();
        foreach (var (key, hash) in _keys)
        {
            if (hash is null)
                continue;
            if (Guid.TryParse(key, out var id) && OntologyEventKeys.Ontology(id) == key)
                ontologies[id] = hash;
            else
                foreign.Add(key);
        }
        foreign.Sort(StringComparer.Ordinal);
        return (ontologies, foreign);
    }
}
