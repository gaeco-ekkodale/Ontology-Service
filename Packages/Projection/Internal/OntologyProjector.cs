// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations.Schema;
using Gaeco.Ontology.Projection.Entities;
using Gaeco.Ontology.Projection.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Gaeco.Ontology.Contracts;
using static Gaeco.Ontology.Projection.Internal.ProjectionDb;
using static Gaeco.Ontology.Projection.OntologyProjectionModelBuilderExtensions;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>The decoded messages of one topic in a polled batch, and the read position before and after them.</summary>
internal sealed record TopicBatch(string Topic, long From, long Next, long Generation, bool Rebuilding, IReadOnlyList<OntologyMessage> Messages);

/// <summary>An ontology row the upsert wrote.</summary>
internal sealed class UpsertedRow
{
    [Column("ontology_id")]
    public Guid OntologyId { get; set; }

    [Column("is_new")]
    public bool IsNew { get; set; }
}

/// <summary>An ontology at the end of a rebuild: its state before the rebuild against its state now.</summary>
internal sealed class NetChangeRow
{
    [Column("ontology_id")]
    public Guid OntologyId { get; set; }

    [Column("changed")]
    public bool Changed { get; set; }

    [Column("was_absent")]
    public bool WasAbsent { get; set; }

    [Column("is_absent")]
    public bool IsAbsent { get; set; }

    [Column("name")]
    public string? Name { get; set; }
}

/// <summary>
/// Writes the projection: batches with their read positions, the start of a rebuild and its end.
/// </summary>
/// <remarks>
/// <para>
/// Every message holds the full state of its ontology, so within a batch only the last message per
/// ontology counts. Ontology rows are written set-based (<c>unnest</c>, <c>ON CONFLICT</c>,
/// <c>RETURNING</c>), each stamped with the generation of the checkpoint; an ontology with the same
/// <see cref="ContentHash"/> gets only that, and is no change. The class, superclass, predicate and relation rows of
/// a changed ontology are replaced, again set-based. Then the handlers run once with what changed, and
/// <c>SaveChanges</c> writes what they changed.
/// </para>
/// <para>
/// A rebuild runs no handlers while it reads. Before it first writes an ontology, it keeps the
/// ontology's content hash (null if absent) in <c>{prefix}ontology_rebuild</c>. At its end it deletes
/// the ontologies it did not write, keeping their hash the same way, and then compares every kept hash
/// with the row now: only the difference reaches the handlers. The hashes commit with the data, so a
/// crash loses nothing; the next rebuild keeps the hashes already there.
/// </para>
/// </remarks>
internal sealed class OntologyProjector<TDbContext>(
    TDbContext db,
    IEnumerable<IOntologyProjectionHandler> handlers,
    IOptions<OntologyProjectionOptions> options,
    ILogger<OntologyProjector<TDbContext>> logger) : IOntologyProjector
    where TDbContext : DbContext
{
    /// <summary>The most ontologies the end of a rebuild deletes or reports in one transaction.</summary>
    internal const int BlockSize = 1000;

    private readonly IOntologyProjectionHandler[] _handlers = handlers.ToArray();
    private readonly OntologyCheckpoints _checkpoints = new(db, options.Value.ConsumerGroup!);

    public Task<OntologyCheckpoint?> ReadCheckpointAsync(string topic, CancellationToken ct) => _checkpoints.ReadAsync(topic, ct);

    /// <summary>Whether the projection holds rows of the topic.</summary>
    public Task<bool> HasRowsAsync(string topic, CancellationToken ct) => db.Set<ProjectedOntology>().AnyAsync(ct);

    /// <inheritdoc cref="OntologyCheckpoints.StartRebuildAsync"/>
    public Task<long> StartRebuildAsync(string topic, string? topicId, long from, OntologyCheckpoint? seen, CancellationToken ct) =>
        db.InTransactionAsync(async token =>
        {
            var highest = await db.Set<ProjectedOntology>().MaxAsync(o => (long?)EF.Property<long>(o, Generation), token) ?? 0;
            return await _checkpoints.StartRebuildAsync(topic, topicId, from, seen, highest, token);
        }, ct);

    /// <summary>Applies the batches and moves their read positions, in one transaction, with the handlers.</summary>
    /// <exception cref="CheckpointConflictException">Another reader moved a position.</exception>
    public Task ApplyAsync(IReadOnlyList<TopicBatch> batches, CancellationToken ct) => ApplyAsync(batches, new BatchTimings(), ct);

    /// <inheritdoc cref="ApplyAsync(IReadOnlyList{TopicBatch}, CancellationToken)"/>
    /// <param name="batches">The batches, one per topic.</param>
    /// <param name="timings">Collects where the time went.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task ApplyAsync(IReadOnlyList<TopicBatch> batches, BatchTimings timings, CancellationToken ct)
    {
        await db.InTransactionAsync(async token =>
        {
            timings.Start();
            foreach (var batch in batches)
            {
                // First: a second reader fails here, before it writes anything.
                await _checkpoints.MoveAsync(batch.Topic, batch.From, batch.Generation, batch.Rebuilding, batch.Next, endRebuild: false, token);
                var changes = await WriteAsync(batch.Messages, batch.Generation, batch.Rebuilding, token);
                timings.Written(batch.Topic);
                await NotifyAsync(changes, token);
                timings.Handled();
            }
        }, ct);
        timings.Committed();
    }

    /// <summary>Tells the handlers that the reader is at the end of the topic and saves what they changed.</summary>
    public Task CaughtUpAsync(string topic, CancellationToken ct) => _handlers.Length == 0 ? Task.CompletedTask
        : db.InTransactionAsync(async token =>
        {
            foreach (var handler in _handlers)
                await handler.OnCaughtUpAsync(topic, token);
            await db.SaveChangesAsync(token);
        }, ct);

    /// <summary>Moves the read position past offsets without data.</summary>
    public Task SavePositionAsync(string topic, long from, long generation, long next, CancellationToken ct) =>
        db.InTransactionAsync(token => _checkpoints.MoveAsync(topic, from, generation, rebuilding: false, next, endRebuild: false, token), ct);

    /// <summary>
    /// Ends a rebuild at the end of the topic: deletes the ontologies it did not write with their rows,
    /// then reports the net change of each ontology, <see cref="BlockSize"/> per transaction; the last
    /// one sets the read position and ends the rebuild. A crash in between resumes here.
    /// </summary>
    /// <remarks>
    /// Each block first claims the checkpoint, unchanged: blocks of two readers cannot interleave, and
    /// the one that is no longer at <paramref name="from"/> fails.
    /// </remarks>
    public async Task FinishRebuildAsync(string topic, long from, long generation, long next, CancellationToken ct)
    {
        var table = db.Table<ProjectedOntology>();
        var rebuild = db.Table<OntologyRebuildEntry>();
        Task ClaimAsync(CancellationToken token) => _checkpoints.MoveAsync(topic, from, generation, rebuilding: true, from, endRebuild: false, token);

        // Keyset paging: each block starts after the last one, so deleted rows are not scanned again.
        Guid? after = null;
        while (true)
        {
            var gone = await db.InTransactionAsync(async token =>
            {
                await ClaimAsync(token);
                return await db.Database.SqlQueryRaw<Guid>($"""
                WITH gone AS (
                    DELETE FROM {table} AS t WHERE t.ontology_id IN (
                        SELECT ontology_id FROM {table} WHERE generation < @g {After(after)} ORDER BY ontology_id LIMIT {BlockSize})
                    RETURNING t.ontology_id, t.content_hash),
                kept AS (
                    INSERT INTO {rebuild} (ontology_id, content_hash) SELECT ontology_id, content_hash FROM gone
                    ON CONFLICT (ontology_id) DO NOTHING),
                {DeleteChildren("IN (SELECT ontology_id FROM gone)")}
                SELECT ontology_id AS "Value" FROM gone ORDER BY ontology_id
                """, [Parameter("g", generation), .. AfterParameter(after)]).ToListAsync(token);
            }, ct);
            if (gone.Count < BlockSize)
                break;
            after = gone[^1];
        }

        after = null;
        while (true)
        {
            var rows = await db.InTransactionAsync(async token =>
            {
                await ClaimAsync(token);
                var rows = await db.Database.SqlQueryRaw<NetChangeRow>($"""
                    WITH done AS (
                        DELETE FROM {rebuild} AS r WHERE r.ontology_id IN (
                            SELECT ontology_id FROM {rebuild} WHERE true {After(after)} ORDER BY ontology_id LIMIT {BlockSize})
                        RETURNING r.ontology_id, r.content_hash)
                    SELECT d.ontology_id, d.content_hash IS DISTINCT FROM t.content_hash AS changed,
                        d.content_hash IS NULL AS was_absent, t.ontology_id IS NULL AS is_absent, t.name
                    FROM done d LEFT JOIN {table} t ON t.ontology_id = d.ontology_id
                    ORDER BY d.ontology_id
                    """, AfterParameter(after)).ToListAsync(token);
                var changed = rows.Where(r => r.Changed).ToList();
                await NotifyAsync(new OntologyChanges
                {
                    UpsertedOntologies = changed.Where(r => !r.IsAbsent)
                        .Select(r => new OntologyUpsertedChange { OntologyId = r.OntologyId, Name = r.Name!, IsNew = r.WasAbsent })
                        .ToList(),
                    DeletedOntologies = changed.Where(r => r.IsAbsent).Select(r => new OntologyDeletedChange { OntologyId = r.OntologyId }).ToList(),
                }, token);
                if (rows.Count < BlockSize)
                    await _checkpoints.MoveAsync(topic, from, generation, rebuilding: true, next, endRebuild: true, token);
                return rows;
            }, ct);
            if (rows.Count < BlockSize)
                return;
            after = rows[^1].OntologyId;
        }
    }

    async Task IOntologyProjector.ApplyAsync(OntologyEvent ontologyEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ontologyEvent);
        var message = OntologyMessage.From(ontologyEvent);
        await db.InTransactionAsync(async ct =>
        {
            var checkpoint = await _checkpoints.ReadAsync(OntologyTopics.Ontologies, ct);
            await NotifyAsync(await WriteAsync([message], checkpoint?.Generation ?? 0, checkpoint?.Rebuilding ?? false, ct), ct);
        }, cancellationToken);
    }

    /// <summary>
    /// Writes the last message of each ontology: a delete for a tombstone, an upsert otherwise. Returns
    /// what changed, in message order; nothing during a rebuild, which keeps the state before it instead.
    /// </summary>
    private async Task<OntologyChanges> WriteAsync(IReadOnlyList<OntologyMessage> messages, long generation, bool rebuilding, CancellationToken ct)
    {
        var latest = LastPerKey(messages, m => m.OntologyId);
        if (latest.Count == 0)
            return new OntologyChanges();
        var table = db.Table<ProjectedOntology>();

        if (rebuilding)
        {
            await db.Database.ExecuteSqlRawAsync($"""
                INSERT INTO {db.Table<OntologyRebuildEntry>()} (ontology_id, content_hash)
                SELECT x.id, t.content_hash FROM unnest(@ids) AS x(id) LEFT JOIN {table} t ON t.ontology_id = x.id
                ON CONFLICT (ontology_id) DO NOTHING
                """, [Parameter("ids", latest.Select(m => m.OntologyId).ToArray())], ct);
        }

        var tombstones = latest.Where(m => m.Rows is null).Select(m => m.OntologyId).ToArray();
        var deleted = tombstones.Length == 0 ? [] : (await db.Database.SqlQueryRaw<Guid>($"""
            WITH {DeleteChildren("= ANY(@ids)")}
            DELETE FROM {table} WHERE ontology_id = ANY(@ids) RETURNING ontology_id AS "Value"
            """, Parameter("ids", tombstones)).ToListAsync(ct)).ToHashSet();
        if (deleted.Count > 0)
            logger.LogInformation("Deleted ontologies {OntologyIds} from the projection.", string.Join(", ", tombstones.Where(deleted.Contains)));

        // A changed or new ontology is written in full; an unchanged one gets only the generation, if it has another.
        var live = latest.Where(m => m.Rows is not null).ToArray();
        var written = live.Length == 0 ? [] : (await db.Database.SqlQueryRaw<UpsertedRow>($"""
            WITH x AS (
                SELECT x.id, x.name, x.content_hash, t.ontology_id IS NULL AS is_new
                FROM unnest(@ids, @names, @hashes) AS x(id, name, content_hash)
                LEFT JOIN {table} t ON t.ontology_id = x.id),
            written AS (
                INSERT INTO {table} AS t (ontology_id, name, content_hash, updated_at, generation)
                SELECT x.id, x.name, x.content_hash, now(), @g FROM x
                ON CONFLICT (ontology_id) DO UPDATE SET name = excluded.name, content_hash = excluded.content_hash,
                    updated_at = excluded.updated_at, generation = excluded.generation
                WHERE t.content_hash IS DISTINCT FROM excluded.content_hash
                RETURNING t.ontology_id),
            stamped AS (
                UPDATE {table} t SET generation = @g FROM x
                WHERE t.ontology_id = x.id AND t.generation <> @g AND x.id NOT IN (SELECT ontology_id FROM written))
            SELECT x.id AS ontology_id, x.is_new FROM x JOIN written w ON w.ontology_id = x.id
            """,
            Parameter("ids", live.Select(m => m.OntologyId).ToArray()),
            Parameter("names", live.Select(m => m.Rows!.Name).ToArray()),
            Parameter("hashes", live.Select(m => m.Rows!.ContentHash).ToArray()),
            Parameter("g", generation)).ToListAsync(ct)).ToDictionary(r => r.OntologyId, r => r.IsNew);

        var changed = live.Where(m => written.ContainsKey(m.OntologyId)).ToList();
        await ReplaceChildrenAsync(changed, replaced: changed.Where(m => !written[m.OntologyId]).Select(m => m.OntologyId).ToArray(), ct);
        foreach (var m in changed)
        {
            logger.LogInformation("Projected ontology {OntologyId} ({Name}): {Classes} classes, {Predicates} predicates, {Relations} relations.",
                m.OntologyId, m.Rows!.Name, m.Rows.Classes.Count, m.Rows.Predicates.Count, m.Rows.Relations);
        }

        if (rebuilding)
            return new OntologyChanges();
        return new OntologyChanges
        {
            UpsertedOntologies = changed
                .Select(m => new OntologyUpsertedChange { OntologyId = m.OntologyId, Name = m.Rows!.Name, IsNew = written[m.OntologyId] })
                .ToList(),
            DeletedOntologies = tombstones.Where(deleted.Contains).Select(id => new OntologyDeletedChange { OntologyId = id }).ToList(),
        };
    }

    /// <summary>
    /// Deletes the class, superclass, predicate and relation rows of the <paramref name="replaced"/>
    /// ontologies and inserts those of the <paramref name="changed"/> ones, set-based.
    /// </summary>
    private async Task ReplaceChildrenAsync(List<OntologyMessage> changed, Guid[] replaced, CancellationToken ct)
    {
        if (replaced.Length > 0)
        {
            await db.Database.ExecuteSqlRawAsync($"""
                WITH {DeleteChildren("= ANY(@ids)")}
                SELECT 1
                """, [Parameter("ids", replaced)], ct);
        }
        if (changed.Count == 0)
            return;

        var classes = changed.SelectMany(m => m.Rows!.Classes.Select(c => (m.OntologyId, c.Uri, c.Label))).ToList();
        var subClassOf = changed.SelectMany(m => m.Rows!.SubClassOf.Select(s => (m.OntologyId, s.ClassUri, s.ParentUri))).ToList();
        var predicates = changed.SelectMany(m => m.Rows!.Predicates.Select(p => (m.OntologyId, p.Uri, p.Label))).ToList();
        var relationClasses = changed.SelectMany(m => m.Rows!.RelationClasses.Select(r => (m.OntologyId, r.PropertyUri, Role: r.Role == OntologyRelationRole.Subject ? "S" : "O", r.ClassUri))).ToList();
        await db.Database.ExecuteSqlRawAsync($"""
            WITH c AS (
                INSERT INTO {db.Table<ProjectedOntologyClass>()} (ontology_id, uri, label)
                SELECT * FROM unnest(@classIds, @classUris, @classLabels)),
            s AS (
                INSERT INTO {db.Table<ProjectedOntologySubClassOf>()} (ontology_id, class_uri, parent_uri)
                SELECT * FROM unnest(@subIds, @subClassUris, @subParentUris)),
            p AS (
                INSERT INTO {db.Table<ProjectedOntologyPredicate>()} (ontology_id, uri, label)
                SELECT * FROM unnest(@predicateIds, @predicateUris, @predicateLabels))
            INSERT INTO {db.Table<ProjectedOntologyRelationClass>()} (ontology_id, property_uri, role, class_uri)
            SELECT * FROM unnest(@relationIds, @relationPropertyUris, @relationRoles, @relationClassUris)
            """,
            [
                Parameter("classIds", classes.Select(c => c.OntologyId).ToArray()),
                Parameter("classUris", classes.Select(c => c.Uri).ToArray()),
                Parameter("classLabels", classes.Select(c => c.Label).ToArray()),
                Parameter("subIds", subClassOf.Select(s => s.OntologyId).ToArray()),
                Parameter("subClassUris", subClassOf.Select(s => s.ClassUri).ToArray()),
                Parameter("subParentUris", subClassOf.Select(s => s.ParentUri).ToArray()),
                Parameter("predicateIds", predicates.Select(p => p.OntologyId).ToArray()),
                Parameter("predicateUris", predicates.Select(p => p.Uri).ToArray()),
                Parameter("predicateLabels", predicates.Select(p => p.Label).ToArray()),
                Parameter("relationIds", relationClasses.Select(r => r.OntologyId).ToArray()),
                Parameter("relationPropertyUris", relationClasses.Select(r => r.PropertyUri).ToArray()),
                Parameter("relationRoles", relationClasses.Select(r => r.Role).ToArray()),
                Parameter("relationClassUris", relationClasses.Select(r => r.ClassUri).ToArray()),
            ], ct);
    }

    /// <summary>
    /// Common table expressions that delete the class, superclass, predicate and relation rows of the
    /// ontologies whose id matches <paramref name="condition"/>, e.g. <c>= ANY(@ids)</c>.
    /// </summary>
    private string DeleteChildren(string condition) => $"""
        children_class AS (DELETE FROM {db.Table<ProjectedOntologyClass>()} WHERE ontology_id {condition}),
        children_subclass_of AS (DELETE FROM {db.Table<ProjectedOntologySubClassOf>()} WHERE ontology_id {condition}),
        children_predicate AS (DELETE FROM {db.Table<ProjectedOntologyPredicate>()} WHERE ontology_id {condition}),
        children_relation_class AS (DELETE FROM {db.Table<ProjectedOntologyRelationClass>()} WHERE ontology_id {condition})
        """;

    /// <summary>The last message of each key, in the order of these last messages.</summary>
    internal static List<T> LastPerKey<T, TKey>(IReadOnlyList<T> messages, Func<T, TKey> key) where TKey : notnull
    {
        var seen = new HashSet<TKey>();
        var last = new List<T>(messages.Count);
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (seen.Add(key(messages[i])))
                last.Add(messages[i]);
        }
        last.Reverse();
        return last;
    }

    /// <summary>The keyset condition of a block after <paramref name="after"/>, parameter <c>@after</c>.</summary>
    private static string After(Guid? after) => after is null ? "" : "AND ontology_id > @after";

    private static object[] AfterParameter(Guid? after) => after is null ? [] : [Parameter("after", after.Value)];

    /// <summary>Runs the handlers, in registration order, on what a batch changed and saves what they changed.</summary>
    private async Task NotifyAsync(OntologyChanges changes, CancellationToken ct)
    {
        if (_handlers.Length == 0 || changes.IsEmpty)
            return;
        foreach (var handler in _handlers)
            await handler.OnBatchAppliedAsync(changes, ct);
        // What the handlers changed through the shared DbContext.
        await db.SaveChangesAsync(ct);
    }
}
