// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Projection.Entities;
using Microsoft.EntityFrameworkCore;
using static Gaeco.Ontology.Projection.Internal.ProjectionDb;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>Another reader wrote the checkpoint since this one read it.</summary>
internal sealed class CheckpointConflictException(string topic)
    : Exception($"Another reader moved the read position of {topic}; one reader per database.");

/// <summary>
/// The read positions, one row per topic and partition. Every write is conditional on the position,
/// generation and rebuild mark the reader last saw, so two readers on one database can never both save
/// a batch: the second one fails with <see cref="CheckpointConflictException"/>, rolls back and starts
/// over. The rebuild mark counts as well: the end of a rebuild of an empty topic leaves the position
/// as it is, and a reader that still takes it for a rebuild must not write past it.
/// </summary>
internal sealed class OntologyCheckpoints(DbContext db, string consumerGroup)
{
    public Task<OntologyCheckpoint?> ReadAsync(string topic, CancellationToken ct) =>
        db.Set<OntologyCheckpoint>().AsNoTracking().SingleOrDefaultAsync(c => c.Topic == topic && c.Partition == 0, ct);

    /// <summary>
    /// Starts a rebuild at <paramref name="from"/> and returns its generation, above the checkpoint's
    /// and every row's, so that the rows the rebuild does not write keep a lower one.
    /// </summary>
    /// <param name="topic">The topic.</param>
    /// <param name="topicId">The topic id, or null for a broker without topic ids.</param>
    /// <param name="from">The first offset of the partition.</param>
    /// <param name="seen">The checkpoint as the reader read it, or null if there was none.</param>
    /// <param name="highestRowGeneration">The highest generation of the topic's rows.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <exception cref="CheckpointConflictException">The checkpoint is no longer <paramref name="seen"/>.</exception>
    public async Task<long> StartRebuildAsync(string topic, string? topicId, long from, OntologyCheckpoint? seen, long highestRowGeneration, CancellationToken ct)
    {
        var generation = 1 + Math.Max(seen?.Generation ?? 0, highestRowGeneration);
        var table = db.Table<OntologyCheckpoint>();
        var written = seen is null
            ? await db.Database.ExecuteSqlRawAsync($"""
                INSERT INTO {table} (topic, partition, next_offset, topic_id, generation, rebuilding, consumer_group, updated_at)
                VALUES (@topic, 0, @next, @topicId, @g, true, @group, now())
                ON CONFLICT (topic, partition) DO NOTHING
                """, [Parameter("topic", topic), Parameter("next", from), Text("topicId", topicId), Parameter("g", generation), Parameter("group", consumerGroup)], ct)
            : await db.Database.ExecuteSqlRawAsync($"""
                UPDATE {table} SET next_offset = @next, topic_id = @topicId, generation = @g, rebuilding = true, consumer_group = @group, updated_at = now()
                WHERE topic = @topic AND partition = 0 AND next_offset = @seenNext AND generation = @seenG AND rebuilding = @seenRebuilding
                """, [Parameter("topic", topic), Parameter("next", from), Text("topicId", topicId), Parameter("g", generation), Parameter("group", consumerGroup),
                    Parameter("seenNext", seen.NextOffset), Parameter("seenG", seen.Generation), Parameter("seenRebuilding", seen.Rebuilding)], ct);
        if (written == 0)
            throw new CheckpointConflictException(topic);
        return generation;
    }

    /// <summary>Moves the read position from <paramref name="from"/> to <paramref name="next"/>, and ends a rebuild if asked.</summary>
    /// <exception cref="CheckpointConflictException">
    /// The checkpoint is no longer at <paramref name="from"/> in <paramref name="generation"/> with the rebuild mark <paramref name="rebuilding"/>.
    /// </exception>
    public async Task MoveAsync(string topic, long from, long generation, bool rebuilding, long next, bool endRebuild, CancellationToken ct)
    {
        var moved = await db.Database.ExecuteSqlRawAsync($"""
            UPDATE {db.Table<OntologyCheckpoint>()} SET next_offset = @next, {(endRebuild ? "rebuilding = false, " : "")}consumer_group = @group, updated_at = now()
            WHERE topic = @topic AND partition = 0 AND next_offset = @from AND generation = @g AND rebuilding = @rebuilding
            """, [Parameter("topic", topic), Parameter("next", next), Parameter("group", consumerGroup), Parameter("from", from), Parameter("g", generation),
                Parameter("rebuilding", rebuilding)], ct);
        if (moved == 0)
            throw new CheckpointConflictException(topic);
    }
}
