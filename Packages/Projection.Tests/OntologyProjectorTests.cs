// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text;
using Gaeco.Ontology.Projection.Entities;
using Gaeco.Ontology.Projection.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Gaeco.Ontology.Contracts;
using static Gaeco.Ontology.Projection.Tests.TestEvents;

namespace Gaeco.Ontology.Projection.Tests;

/// <summary>Batches, rebuilds and the checkpoint as the reader runs them, on PostgreSQL without Kafka.</summary>
public sealed class OntologyProjectorTests(Containers containers) : IAsyncLifetime
{
    private const string Topic = OntologyTopics.Ontologies;
    private const int BlockSize = OntologyProjector<SampleDbContext>.BlockSize;

    private DbProjection _projection = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HandlerLog Log => _projection.Log;

    public async ValueTask InitializeAsync() => _projection = await DbProjection.CreateAsync(containers);

    public async ValueTask DisposeAsync()
    {
        if (_projection is not null)
            await _projection.DisposeAsync();
    }

    [Theory]
    [InlineData(QueryTrackingBehavior.TrackAll)]
    [InlineData(QueryTrackingBehavior.NoTracking)]
    public async Task Batch_UpsertsAndTombstones_AreSavedWithThePosition_TheLastMessagePerOntologyCounts(QueryTrackingBehavior tracking)
    {
        await _projection.DisposeAsync();
        _projection = await DbProjection.CreateAsync(containers, tracking);
        await ReadingAsync();

        await ApplyBatchAsync(3, Brick(O1), Brick(O2, "Copy"), Upsert(O3, "Third"));
        await ApplyBatchAsync(9, Brick(O1, "Brick 2"), Delete(O2), Upsert(O3, "Third"), Delete(O2), Brick(O2, "Copy changed"));

        Assert.Equal((9L, false), await CheckpointAsync());
        Assert.Equal([(O1, "Brick 2"), (O2, "Copy changed"), (O3, "Third")], (await RowsAsync()).Select(r => (r.Id, r.Name)));
        Assert.Equal(
            [(O1, true), (O2, true), (O3, true), (O1, false), (O2, false)],
            Log.Of<OntologyUpsertedChange>().Select(c => (c.OntologyId, c.IsNew)));
        Assert.Empty(Log.Of<OntologyDeletedChange>());
        Assert.Equal(5, (await _projection.RowsAsync<HandledEvent>()).Count);
        Assert.Equal(16, (await _projection.RowsAsync<ProjectedOntologyClass>()).Count);
    }

    [Fact]
    public async Task HookLists_AreInMessageOrder_OneCallPerBatch_NoCallWithoutChanges()
    {
        await ReadingAsync();
        await ApplyBatchAsync(2, Brick(O1), Brick(O2));
        Log.Clear();

        await ApplyBatchAsync(6, Brick(O2), Delete(O1), Upsert(O4, "Fourth"), Upsert(O3, "Third"), Brick(O2, "Changed"));

        var changes = Assert.Single(Log.Batches);
        Assert.Equal([(O4, true), (O3, true), (O2, false)], changes.UpsertedOntologies.Select(c => (c.OntologyId, c.IsNew)));
        Assert.Equal([O1], changes.DeletedOntologies.Select(c => c.OntologyId));
        Assert.Equal("Changed", changes.UpsertedOntologies[^1].Name);

        // Nothing changed: no call, but the position moves.
        await ApplyBatchAsync(7, Brick(O2, "Changed"), Delete(O5));
        Assert.Single(Log.Batches);
        Assert.Equal((7L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task Batch_HandlerQueriesTheProjectionAsTheBatchLeavesIt_AndItsChangesCommitWithIt()
    {
        await ReadingAsync();
        await ApplyBatchAsync(1, Brick(O1));
        List<Guid> seen = [];
        Log.OnCall = async (db, _) => seen = await db.Set<ProjectedOntologyClass>().Select(c => c.OntologyId).Distinct().OrderBy(id => id).ToListAsync(Ct);

        await ApplyBatchAsync(3, Delete(O1), Brick(O2));

        Assert.Equal([O2], seen);
        Assert.Equal(["Upserted", "Upserted", "Deleted"], (await _projection.RowsAsync<HandledEvent>()).OrderBy(h => h.Id).Select(h => h.Hook));
    }

    [Fact]
    public async Task Batch_HandlerFails_RollsBackTheBatchAndThePosition()
    {
        await ReadingAsync();
        Log.FailuresLeft = 1;

        await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyBatchAsync(1, Brick(O1)));

        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<ProjectedOntologyClass>());
        Assert.Empty(await _projection.RowsAsync<HandledEvent>());
        Assert.Equal((0L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task Batch_WithoutCheckpoint_FailsAndWritesNothing()
    {
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 1, 0, false, Brick(O1))], Ct)));

        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task TwoReaders_OnOneDatabase_SecondFailsCleanly_NoDoubleHooks()
    {
        await ReadingAsync();
        var seen = await _projection.ProjectorAsync(p => p.ReadCheckpointAsync(Topic, Ct));

        // Both readers read the checkpoint at 0 and the same messages.
        await _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 2, seen!.Generation, false, Brick(O1))], Ct));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 2, seen!.Generation, false, Brick(O1), Brick(O2))], Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.SavePositionAsync(Topic, 0, seen!.Generation, 3, Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.StartRebuildAsync(Topic, "b", 0, seen, Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.StartRebuildAsync(Topic, "b", 0, null, Ct)));

        Assert.Equal([O1], (await RowsAsync()).Select(r => r.Id));
        Assert.Equal([O1], (await _projection.RowsAsync<HandledEvent>()).Select(h => h.OntologyId));
        Assert.Equal((2L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task TwoReaders_OneEndsTheRebuildOfAnEmptyTopic_TheOtherStillRebuildingFails()
    {
        await StartRebuildAsync("a");
        var seen = (await _projection.ProjectorAsync(p => p.ReadCheckpointAsync(Topic, Ct)))!;

        // The first reader ends the rebuild at the same position; the second still takes it for a rebuild.
        await FinishRebuildAsync(0);
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.ApplyAsync([Batch(0, 1, seen.Generation, rebuilding: true, Brick(O1))], Ct)));
        await Assert.ThrowsAsync<CheckpointConflictException>(() =>
            _projection.ProjectorAsync(p => p.StartRebuildAsync(Topic, "b", 0, seen, Ct)));

        // Its batch would have kept the state before it and raised no hook.
        await ApplyBatchAsync(1, Brick(O1));
        Assert.Equal([(O1, true)], Log.Of<OntologyUpsertedChange>().Select(c => (c.OntologyId, c.IsNew)));
    }

    [Fact]
    public async Task UnchangedOntology_GetsOnlyTheNewGeneration_WithoutHook_AndTheSameGenerationWritesNothing()
    {
        await ReadingAsync();
        await ApplyBatchAsync(1, Brick(O1));
        var (written, _) = await StampAsync();
        Log.Clear();

        var second = await StartRebuildAsync("b");
        await ApplyBatchAsync(1, Brick(O1));
        await FinishRebuildAsync(2);

        Assert.Empty(Log.Batches);
        Assert.Equal((O1, "Brick", second), Assert.Single(await RowsAsync()));
        var (updatedAt, version) = await StampAsync();
        Assert.Equal(written, updatedAt);

        // The same content and generation again: the row is not written at all.
        await ApplyBatchAsync(3, Brick(O1));
        Assert.Equal(version, (await StampAsync()).Version);
    }

    [Fact]
    public async Task Upsert_ReplacesEveryRowOfTheOntologyAndLeavesTheOthers()
    {
        await _projection.ApplyAsync(Brick(O1), Brick(O2, "Copy"));

        await _projection.ApplyAsync(Upsert(O1, "Brick 2", [Class(Ahu, "Air handler", Equipment)], [Predicate(Feeds, "feeds")], [Relation([Ahu], Feeds, [Room])]));

        var o1 = (await _projection.RowsAsync<ProjectedOntologyClass>()).Where(c => c.OntologyId == O1).ToList();
        Assert.Equal([(Ahu, "Air handler")], o1.Select(c => (c.Uri, c.Label)));
        Assert.Equal([(Ahu, Equipment)], (await _projection.RowsAsync<ProjectedOntologySubClassOf>()).Where(s => s.OntologyId == O1).Select(s => (s.ClassUri, s.ParentUri)));
        Assert.Equal([(Feeds, "feeds")], (await _projection.RowsAsync<ProjectedOntologyPredicate>()).Where(p => p.OntologyId == O1).Select(p => (p.Uri, p.Label)));
        Assert.Equal(
            [(Ahu, OntologyRelationRole.Subject), (Room, OntologyRelationRole.Object)],
            (await _projection.RowsAsync<ProjectedOntologyRelationClass>()).Where(r => r.OntologyId == O1).Select(r => (r.ClassUri, r.Role)).Order());
        Assert.Equal(8, (await _projection.RowsAsync<ProjectedOntologyClass>()).Count(c => c.OntologyId == O2));
        Assert.Equal(6, (await _projection.RowsAsync<ProjectedOntologyRelationClass>()).Count(c => c.OntologyId == O2 && c.Role == OntologyRelationRole.Object));
        Assert.Equal("Brick 2", (await _projection.RowsAsync<ProjectedOntology>()).Single(o => o.OntologyId == O1).Name);
    }

    [Fact]
    public async Task Upsert_SameContentInAnotherOrder_IsNoChange()
    {
        await _projection.ApplyAsync(Brick(O1));
        var brick = Brick(O1);
        Log.Clear();

        await _projection.ApplyAsync(brick with
        {
            Classes = brick.Classes!.Reverse().ToList(),
            Predicates = brick.Predicates!.Reverse().ToList(),
            Relations = brick.Relations!.Reverse().Select(r => r with { Subjects = r.Subjects.Reverse().ToList() }).ToList(),
        });

        Assert.Empty(Log.Batches);
    }

    [Fact]
    public async Task Upsert_ReadingRules_EmptyNameIsTheId_FirstEntryCounts_EntriesWithoutIriAreLeftOut()
    {
        await _projection.ApplyAsync(Upsert(O1, "", [Class("", "no IRI"), Class(Ahu, "first", Equipment, Equipment, ""), Class(Ahu, "second")],
            [Predicate(Feeds, "a"), Predicate(Feeds, "b"), Predicate("", "c")],
            [Relation([Ahu, Ahu, ""], Feeds, [Room]), Relation([Room], Feeds, [Ahu]), Relation([Room], "", [Ahu])]));

        Assert.Equal(O1.ToString(), (await _projection.RowsAsync<ProjectedOntology>()).Single().Name);
        Assert.Equal(O1.ToString(), Assert.Single(Log.Of<OntologyUpsertedChange>()).Name);
        Assert.Equal([(Ahu, "first")], (await _projection.RowsAsync<ProjectedOntologyClass>()).Select(c => (c.Uri, c.Label)));
        Assert.Equal([(Ahu, Equipment)], (await _projection.RowsAsync<ProjectedOntologySubClassOf>()).Select(s => (s.ClassUri, s.ParentUri)));
        Assert.Equal("a", (await _projection.RowsAsync<ProjectedOntologyPredicate>()).Single().Label);
        Assert.Equal(
            [(Ahu, OntologyRelationRole.Subject), (Room, OntologyRelationRole.Object)],
            (await _projection.RowsAsync<ProjectedOntologyRelationClass>()).Select(r => (r.ClassUri, r.Role)).Order());
    }

    [Fact]
    public async Task TestApi_HashesLikeTheReader()
    {
        var brick = Brick(O1);
        // Another spelling of the same content, as another writer might send it.
        var body = OntologyEventJson.Serialize(brick).Replace("\"Name\"", "\"Unknown\":1,\"name\"", StringComparison.Ordinal);
        var fromReader = OntologyEventJson.Read(OntologyEventKeys.Ontology(O1), OntologyEventTypes.OntologyUpserted, Encoding.UTF8.GetBytes(body))!;
        await ReadingAsync();
        await ApplyBatchAsync(1, fromReader);
        var stored = await HashAsync(O1);
        Log.Clear();

        await _projection.ApplyAsync(brick);

        Assert.Equal(stored, await HashAsync(O1));
        Assert.Empty(Log.Batches);
    }

    [Fact]
    public async Task Upsert_AChangedLabel_IsAChange()
    {
        await _projection.ApplyAsync(Brick(O1));
        var stored = await HashAsync(O1);
        var brick = Brick(O1);
        Log.Clear();

        await _projection.ApplyAsync(brick with { Classes = [.. brick.Classes!.Select(c => c.Uri == Ahu ? c with { Label = "Air handler" } : c)] });

        Assert.NotEqual(stored, await HashAsync(O1));
        Assert.Equal([O1], Log.Of<OntologyUpsertedChange>().Select(c => c.OntologyId));
    }

    [Fact]
    public async Task Tombstone_DeletesEveryRowOfTheOntology()
    {
        await _projection.ApplyAsync(Brick(O1), Brick(O2));

        await _projection.ApplyAsync(Delete(O1), Delete(O3));

        Assert.Equal([O2], (await _projection.RowsAsync<ProjectedOntology>()).Select(o => o.OntologyId));
        await AssertOnlyRowsOfAsync(O2);
        Assert.Equal([O1], Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId));
    }

    [Fact]
    public async Task Rebuild_OverUncompactedHistory_EmitsOnlyNetChanges()
    {
        var f = Ids(1)[0];
        await ReadingAsync();
        await ApplyBatchAsync(4, Upsert(O1, "A"), Upsert(O2, "B"), Upsert(O3, "C"), Upsert(O5, "E"));
        Log.Clear();

        // The topic again from its start, with every intermediate state of the last hour.
        await StartRebuildAsync("b");
        await ApplyBatchAsync(4, Upsert(O1, "A old"), Upsert(O2, "B"), Delete(O3), Upsert(O4, "D"));
        await ApplyBatchAsync(10, Delete(O1), Upsert(O1, "A"), Delete(O4), Upsert(O3, "C"), Upsert(O2, "B2"), Upsert(f, "F"));
        Assert.Empty(Log.Batches);

        await FinishRebuildAsync(11);

        // 1: deleted and recreated as before; 3: deleted and recreated; 4: created and deleted; 5: not on the topic.
        var call = Assert.Single(Log.Batches);
        Assert.Equal([(O2, "B2", false), (f, "F", true)], call.UpsertedOntologies.Select(c => (c.OntologyId, c.Name, c.IsNew)));
        Assert.Equal([O5], call.DeletedOntologies.Select(c => c.OntologyId));
        Assert.Equal([(O1, "A"), (O2, "B2"), (O3, "C"), (f, "F")], (await RowsAsync()).Select(r => (r.Id, r.Name)));
        Assert.Equal((11L, false), await CheckpointAsync());
        Assert.Empty(await _projection.RowsAsync<OntologyRebuildEntry>());
    }

    [Fact]
    public async Task Rebuild_SweptOntology_LosesEveryRow()
    {
        await ReadingAsync();
        await ApplyBatchAsync(2, Brick(O1), Brick(O2));
        await StartRebuildAsync("b");
        await ApplyBatchAsync(1, Brick(O2));

        await FinishRebuildAsync(2);

        await AssertOnlyRowsOfAsync(O2);
    }

    [Fact]
    public async Task CrashMidRebuild_ThenResume_EmitsTheCorrectNetChanges()
    {
        await ReadingAsync();
        await ApplyBatchAsync(3, Upsert(O1, "A"), Upsert(O2, "B"), Upsert(O3, "C"));
        Log.Clear();
        await StartRebuildAsync("b");
        await ApplyBatchAsync(3, Delete(O1), Upsert(O2, "B tmp"), Upsert(O4, "D tmp"));

        // The process stops here; the reader resumes the rebuild at its saved position, in its generation.
        Assert.Equal((3L, true), await CheckpointAsync());
        await ApplyBatchAsync(6, Upsert(O1, "A"), Upsert(O2, "B"), Delete(O4));
        await FinishRebuildAsync(7);

        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedOntologies);
        Assert.Equal([O3], call.DeletedOntologies.Select(c => c.OntologyId));
    }

    [Fact]
    public async Task CrashMidRebuild_ThenANewRebuild_EmitsTheNetChangesAgainstTheStateBeforeTheFirst()
    {
        await ReadingAsync();
        await ApplyBatchAsync(3, Upsert(O1, "A"), Upsert(O2, "B"), Upsert(O3, "C"));
        Log.Clear();
        var first = await StartRebuildAsync("b");
        await ApplyBatchAsync(3, Delete(O1), Upsert(O2, "B tmp"), Upsert(O4, "D tmp"));

        // The topic was recreated meanwhile: another rebuild, over the remains of the first.
        var second = await StartRebuildAsync("c");
        Assert.True(second > first);
        await ApplyBatchAsync(3, Upsert(O1, "A"), Upsert(O2, "B2"), Upsert(O4, "D"));
        await FinishRebuildAsync(4);

        var call = Assert.Single(Log.Batches);
        Assert.Equal([(O2, false), (O4, true)], call.UpsertedOntologies.Select(c => (c.OntologyId, c.IsNew)));
        Assert.Equal([O3], call.DeletedOntologies.Select(c => c.OntologyId));
        Assert.Equal([O1, O2, O4], (await RowsAsync()).Select(r => r.Id));
    }

    [Fact]
    public async Task FinishRebuild_InBlocks_AHandlerFailingInALaterBlock_ResumesWithoutLosingOrRepeatingChanges()
    {
        var gone = Ids(BlockSize + 2);
        await ReadingAsync();
        await ApplyBatchAsync(5, [Upsert(O1, "A"), .. gone.Select(id => Upsert(id, "G", [Class(Ahu, null)]))]);
        Log.Clear();
        await StartRebuildAsync("b");
        await ApplyBatchAsync(1, Upsert(O1, "A2"));
        Log.FailWhen = c => c is OntologyDeletedChange { OntologyId: var id } && id == gone[^1];

        await Assert.ThrowsAsync<InvalidOperationException>(() => FinishRebuildAsync(2));

        // The first block is reported and committed; the rest, and the end of the rebuild, are not.
        Assert.Equal([BlockSize], Log.Batches.Select(b => b.UpsertedOntologies.Count + b.DeletedOntologies.Count));
        Assert.Equal((1L, true), await CheckpointAsync());

        Log.FailWhen = null;
        await FinishRebuildAsync(2);

        Assert.Equal([O1], Log.Of<OntologyUpsertedChange>().Select(c => c.OntologyId));
        Assert.Equal(gone, Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId).Order());
        Assert.Equal(2, Log.Batches.Count);
        Assert.Equal([O1], (await RowsAsync()).Select(r => r.Id));
        Assert.Empty(await _projection.RowsAsync<ProjectedOntologyClass>());
        Assert.Equal((2L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task Rebuild_ThatWritesNothing_DeletesEverything_WhenFinished()
    {
        await ReadingAsync();
        await ApplyBatchAsync(2, Upsert(O1, "A"), Upsert(O2, "B"));
        Log.Clear();
        await StartRebuildAsync("b");

        await FinishRebuildAsync(4);

        Assert.Equal([O1, O2], Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId));
        Assert.Empty(await RowsAsync());
        Assert.Equal((4L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task StartRebuild_TakesAGenerationAboveTheCheckpointAndEveryRow()
    {
        Assert.Equal(1, await StartRebuildAsync("a"));
        await _projection.DbAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE ontology_checkpoint SET generation = 7", Ct));
        await ApplyBatchAsync(1, Brick(O1));

        Assert.Equal(8, await StartRebuildAsync("a"));
        Assert.Equal(9, await StartRebuildAsync("a"));
        // A checkpoint deleted by hand: still above the rows.
        await _projection.DbAsync(db => db.Database.ExecuteSqlRawAsync("DELETE FROM ontology_checkpoint", Ct));
        Assert.Equal(8, await StartRebuildAsync("a"));
    }

    [Fact]
    public async Task TestApi_Upserted_StoresTheOntologyAndRaisesTheHook()
    {
        await _projection.ApplyAsync(Brick(O1));

        var row = Assert.Single(await _projection.RowsAsync<ProjectedOntology>());
        Assert.Equal((O1, "Brick", 64), (row.OntologyId, row.Name, (await HashAsync(O1)).Length));
        var change = Assert.Single(Log.Of<OntologyUpsertedChange>());
        Assert.Equal((O1, "Brick", true), (change.OntologyId, change.Name, change.IsNew));
    }

    [Fact]
    public async Task TestApi_UpsertedAgain_ReplacesOnlyChangedContent_AndRaisesTheHookOnlyThen()
    {
        await _projection.ApplyAsync(Brick(O1), Brick(O2));

        await _projection.ApplyAsync(Brick(O1, "Brick 2"), Brick(O2));

        Assert.Equal([(O1, "Brick 2"), (O2, "Brick")], (await RowsAsync()).Select(r => (r.Id, r.Name)));
        Assert.Equal([(O1, true), (O2, true), (O1, false)], Log.Of<OntologyUpsertedChange>().Select(c => (c.OntologyId, c.IsNew)));
    }

    [Fact]
    public async Task TestApi_Deleted_RemovesTheOntology_AndRaisesTheHookOnlyWhenHeld()
    {
        await _projection.ApplyAsync(Brick(O1), Brick(O2, "Copy"));

        await _projection.ApplyAsync(Delete(O1), Delete(O3));

        Assert.Equal(O2, Assert.Single(await _projection.RowsAsync<ProjectedOntology>()).OntologyId);
        Assert.Equal(O1, Assert.Single(Log.Of<OntologyDeletedChange>()).OntologyId);
    }

    [Fact]
    public async Task TestApi_HandlerFails_RollsBackTheProjectionAndTheHandlersWrites()
    {
        Log.FailuresLeft = 1;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _projection.ApplyAsync(Brick(O1)));

        Assert.Empty(await _projection.RowsAsync<ProjectedOntology>());
        Assert.Empty(await _projection.RowsAsync<ProjectedOntologyClass>());
        Assert.Empty(await _projection.RowsAsync<HandledEvent>());
    }

    [Fact]
    public async Task TestApi_InTheCallersTransaction_KeepsItOpen()
    {
        await using var scope = _projection.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        var projector = scope.ServiceProvider.GetRequiredService<Testing.IOntologyProjector>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);

        await projector.ApplyAsync(Brick(O1), Ct);
        await projector.ApplyAsync(Delete(O1), Ct);
        await projector.ApplyAsync(Brick(O2), Ct);

        Assert.Same(transaction, db.Database.CurrentTransaction);
        await transaction.RollbackAsync(Ct);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task TestApi_DuringARebuild_WritesItsGeneration_SoTheSweepKeepsIt()
    {
        var generation = await StartRebuildAsync("a");

        await _projection.ApplyAsync(Brick(O1));
        Assert.Empty(Log.Batches);
        await FinishRebuildAsync(1);

        Assert.Equal([(O1, "Brick", generation)], await RowsAsync());
        Assert.Equal([(O1, true)], Log.Of<OntologyUpsertedChange>().Select(c => (c.OntologyId, c.IsNew)));
    }

    [Fact]
    public async Task HandlerThrowingATransientException_RollsBack_AndReachesTheCallerWrapped()
    {
        Log.Failure = () => new TimeoutException("Simulated timeout.");
        Log.FailuresLeft = 1;

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => _projection.ApplyAsync(Brick(O1)));

        Assert.IsType<TimeoutException>(thrown.GetBaseException());
        Assert.Empty(await RowsAsync());
        Assert.Empty(await _projection.RowsAsync<HandledEvent>());
    }

    [Fact]
    public async Task HandlerThrowingATransientException_WithRetryOnFailure_RetriesTheWholeBatch()
    {
        await _projection.DisposeAsync();
        _projection = await DbProjection.CreateAsync(containers, retryOnFailure: true);
        await ReadingAsync();
        Log.Failure = () => new TimeoutException("Simulated timeout.");
        Log.FailuresLeft = 1;

        await ApplyBatchAsync(1, Brick(O1));

        Assert.Equal([O1], (await RowsAsync()).Select(r => r.Id));
        // The failed attempt's handler row was rolled back; the retry wrote it once.
        Assert.Equal([O1], (await _projection.RowsAsync<HandledEvent>()).Select(h => h.OntologyId));
        Assert.Equal((1L, false), await CheckpointAsync());
    }

    [Fact]
    public async Task TestApi_EventWithoutId_ThrowsFormatException()
    {
        await Assert.ThrowsAsync<FormatException>(() => _projection.ApplyAsync(new OntologyUpserted { Name = "Brick" }));
        await Assert.ThrowsAsync<FormatException>(() => _projection.ApplyAsync(new OntologyDeleted()));
    }

    /// <summary>A checkpoint at 0 that is not rebuilding, as after a rebuild of an empty topic.</summary>
    private async Task ReadingAsync()
    {
        await StartRebuildAsync("a");
        await FinishRebuildAsync(0);
        Log.Clear();
    }

    private Task<long> StartRebuildAsync(string topicId) => _projection.ProjectorAsync(async p =>
        await p.StartRebuildAsync(Topic, topicId, 0, await p.ReadCheckpointAsync(Topic, Ct), Ct));

    /// <summary>Applies a batch from the stored position to <paramref name="next"/>, as the reader does.</summary>
    private Task ApplyBatchAsync(long next, params OntologyEvent[] events) => _projection.ProjectorAsync(async p =>
    {
        var checkpoint = (await p.ReadCheckpointAsync(Topic, Ct))!;
        await p.ApplyAsync([Batch(checkpoint.NextOffset, next, checkpoint.Generation, checkpoint.Rebuilding, events)], Ct);
    });

    private Task FinishRebuildAsync(long next) => _projection.ProjectorAsync(async p =>
    {
        var checkpoint = (await p.ReadCheckpointAsync(Topic, Ct))!;
        await p.FinishRebuildAsync(Topic, checkpoint.NextOffset, checkpoint.Generation, next, Ct);
    });

    private static TopicBatch Batch(long from, long next, long generation, bool rebuilding, params OntologyEvent[] events) =>
        new(Topic, from, next, generation, rebuilding, events.Select(Message).ToList());

    private async Task<(long Next, bool Rebuilding)> CheckpointAsync()
    {
        var checkpoint = Assert.Single(await _projection.RowsAsync<OntologyCheckpoint>());
        return (checkpoint.NextOffset, checkpoint.Rebuilding);
    }

    /// <summary>Only rows of <paramref name="ontologyId"/> in the class, superclass, predicate and relation tables.</summary>
    private async Task AssertOnlyRowsOfAsync(Guid ontologyId)
    {
        Assert.All(await _projection.RowsAsync<ProjectedOntologyClass>(), r => Assert.Equal(ontologyId, r.OntologyId));
        Assert.All(await _projection.RowsAsync<ProjectedOntologySubClassOf>(), r => Assert.Equal(ontologyId, r.OntologyId));
        Assert.All(await _projection.RowsAsync<ProjectedOntologyPredicate>(), r => Assert.Equal(ontologyId, r.OntologyId));
        Assert.All(await _projection.RowsAsync<ProjectedOntologyRelationClass>(), r => Assert.Equal(ontologyId, r.OntologyId));
        Assert.NotEmpty(await _projection.RowsAsync<ProjectedOntologyClass>());
    }

    /// <summary>When the row of <see cref="TestEvents.O1"/> last changed its content, and its row version.</summary>
    private async Task<(DateTimeOffset UpdatedAt, long Version)> StampAsync()
    {
        var updatedAt = (await _projection.RowsAsync<ProjectedOntology>()).Single(o => o.OntologyId == O1).UpdatedAt;
        var version = await _projection.DbAsync(db => db.Database
            .SqlQueryRaw<long>("SELECT xmin::text::bigint AS \"Value\" FROM ontology_ontology").SingleAsync(Ct));
        return (updatedAt, version);
    }

    private Task<List<(Guid Id, string Name, long Generation)>> RowsAsync() => _projection.DbAsync(async db =>
    {
        var rows = await db.Set<ProjectedOntology>().OrderBy(o => o.OntologyId)
            .Select(o => new { o.OntologyId, o.Name, Generation = EF.Property<long>(o, "Generation") })
            .ToListAsync(Ct);
        return rows.Select(r => (r.OntologyId, r.Name, r.Generation)).ToList();
    });

    /// <summary>The stored content hash of an ontology, a shadow column.</summary>
    private Task<string> HashAsync(Guid ontologyId) => _projection.DbAsync(db => db.Set<ProjectedOntology>()
        .Where(o => o.OntologyId == ontologyId).Select(o => EF.Property<string>(o, "ContentHash")).SingleAsync(Ct));
}
