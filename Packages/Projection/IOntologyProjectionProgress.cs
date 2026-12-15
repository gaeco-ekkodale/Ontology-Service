// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Ontology.Projection;

/// <summary>How far the projection is behind its topics. Singleton.</summary>
public interface IOntologyProjectionProgress
{
    /// <summary>The latest state; replaced as a whole, so any thread can read it.</summary>
    OntologyProjectionProgress Current { get; }

    /// <summary>
    /// Raised after <see cref="Current"/> changed, on the reader's thread: a handler returns at once,
    /// e.g. it only wakes up whoever sends the progress. A handler that throws is logged; the other
    /// handlers and the reader go on.
    /// </summary>
    event EventHandler? Changed;
}

/// <summary>The state of the reader over all its topics.</summary>
public sealed record OntologyProjectionProgress
{
    /// <summary>The state per topic the reader reads.</summary>
    public IReadOnlyDictionary<string, OntologyTopicProgress> Topics { get; init; } = new Dictionary<string, OntologyTopicProgress>();

    /// <summary>True when every topic is <see cref="OntologyTopicProgress.CaughtUp"/>.</summary>
    public bool CaughtUp => Topics.Count > 0 && Topics.Values.All(t => t.CaughtUp);

    /// <summary>True while any topic is rebuilt.</summary>
    public bool Rebuilding => Topics.Values.Any(t => t.Rebuilding);

    /// <summary>The messages not applied yet, over all topics.</summary>
    public long Pending => Topics.Values.Sum(t => t.Pending);

    /// <summary>The error that last restarted the reader; null again once the reader saves.</summary>
    public string? LastError { get; init; }
}

/// <summary>The state of the reader on one topic.</summary>
public sealed record OntologyTopicProgress
{
    /// <summary>
    /// The read position saved with the data (the checkpoint's next offset): loaded when the reader
    /// assigns the topic, unchanged until it saves again; 0 while nothing is saved.
    /// </summary>
    public long Position { get; init; }

    /// <summary>
    /// Messages not applied yet: the client's cached end of the partition (high watermark) minus
    /// <see cref="Position"/>; 0 when <see cref="CaughtUp"/>. Commit markers count.
    /// </summary>
    public long Pending { get; init; }

    /// <summary>
    /// True while the topic is read anew from its start: a new or recreated topic, or a read position
    /// the topic no longer holds. The ontologies stay readable meanwhile. Also true while an empty or
    /// missing topic is kept from replacing ontologies.
    /// </summary>
    public bool Rebuilding { get; init; }

    /// <summary>
    /// The catch-up rule: true only while <see cref="Position"/> is the end of the committed data
    /// (partition EOF under <c>read_committed</c>). The OntologyService writes one publication per
    /// transaction, so every publication seen is then complete. A missing topic with no ontologies is
    /// caught up as well.
    /// </summary>
    public bool CaughtUp { get; init; }
}
