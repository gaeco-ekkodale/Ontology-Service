// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Microsoft.Extensions.Logging;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>Keeps <see cref="OntologyProjectionProgress"/>; written by the reader, read from any thread.</summary>
internal sealed class OntologyProjectionProgressTracker(ILogger<OntologyProjectionProgressTracker> logger) : IOntologyProjectionProgress
{
    private readonly Lock _lock = new();
    private OntologyProjectionProgress _current = new();

    public OntologyProjectionProgress Current => Volatile.Read(ref _current);

    public event EventHandler? Changed;

    /// <summary>Sets the state of a topic; a null <paramref name="position"/> or <paramref name="pending"/> keeps the last one.</summary>
    public void Set(string topic, long? position, long? pending, bool rebuilding, bool caughtUp)
    {
        lock (_lock)
        {
            var last = _current.Topics.GetValueOrDefault(topic);
            var next = new OntologyTopicProgress
            {
                Position = position ?? last?.Position ?? 0,
                Pending = caughtUp ? 0 : Math.Max(0, pending ?? last?.Pending ?? 0),
                Rebuilding = rebuilding,
                CaughtUp = caughtUp,
            };
            if (next == last)
                return;
            var topics = new Dictionary<string, OntologyTopicProgress>(_current.Topics, StringComparer.Ordinal) { [topic] = next };
            Volatile.Write(ref _current, _current with { Topics = topics });
        }
        Notify();
    }

    /// <summary>Sets or clears the error that last restarted the reader.</summary>
    public void SetError(string? error)
    {
        lock (_lock)
        {
            if (_current.LastError == error)
                return;
            Volatile.Write(ref _current, _current with { LastError = error });
        }
        Notify();
    }

    /// <summary>Tells every subscriber; one that throws is logged and keeps neither the others nor the reader from going on.</summary>
    private void Notify()
    {
        if (Changed is not { } changed)
            return;
        foreach (var subscriber in changed.GetInvocationList().Cast<EventHandler>())
        {
            try
            {
                subscriber(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A subscriber of the ontology projection progress failed.");
            }
        }
    }
}
