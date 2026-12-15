// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Diagnostics;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>Where the time of one applied batch went, for the reader's batch log.</summary>
internal sealed class BatchTimings
{
    private readonly Stopwatch _clock = new();
    private TimeSpan _mark;

    /// <summary>Per topic, the time its read position and rows took to write.</summary>
    public Dictionary<string, TimeSpan> Writes { get; } = new(StringComparer.Ordinal);

    /// <summary>The time all topics took to write.</summary>
    public TimeSpan Write => TimeSpan.FromTicks(Writes.Values.Sum(w => w.Ticks));

    /// <summary>The time the handlers took, with saving what they changed.</summary>
    public TimeSpan Handlers { get; private set; }

    /// <summary>The time from the last handler to the end of the commit.</summary>
    public TimeSpan Commit { get; private set; }

    /// <summary>The transaction starts; a retry starts over.</summary>
    public void Start()
    {
        Writes.Clear();
        (Handlers, Commit, _mark) = (TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        _clock.Restart();
    }

    /// <summary>A topic is written.</summary>
    public void Written(string topic) => Writes[topic] = Lap();

    /// <summary>The handlers ran on what a topic changed.</summary>
    public void Handled() => Handlers += Lap();

    /// <summary>The transaction is committed.</summary>
    public void Committed() => Commit = Lap();

    private TimeSpan Lap()
    {
        var now = _clock.Elapsed;
        var lap = now - _mark;
        _mark = now;
        return lap;
    }
}
