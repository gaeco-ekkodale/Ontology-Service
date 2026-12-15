// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Collections.Concurrent;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Gaeco.Ontology.Projection.Entities;
using Gaeco.Ontology.Projection.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Gaeco.Ontology.Contracts;
using static Gaeco.Ontology.Projection.Tests.TestEvents;

namespace Gaeco.Ontology.Projection.Tests;

/// <summary>The reader against a real broker with transactions, and PostgreSQL. One topic: the tests of this class run one by one.</summary>
public sealed class OntologyProjectionKafkaTests(Containers containers) : IAsyncLifetime
{
    /// <summary>What the reader logs while an empty topic is kept from replacing the ontologies.</summary>
    private const string HoldMessage = "holds no message";

    private const string Topic = OntologyTopics.Ontologies;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private readonly string _connectionString = containers.SkipReason is null ? containers.NewDatabase() : "";
    private readonly string _group = $"group_{Guid.NewGuid():N}";
    private readonly List<IHost> _hosts = [];
    private IHost? _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HandlerLog Log { get; } = new();

    private LogCapture Logs { get; } = new();

    private OntologyProjectionProgress Progress => _host!.Services.GetRequiredService<IOntologyProjectionProgress>().Current;

    private OntologyTopicProgress TopicProgress => Progress.Topics[Topic];

    public async ValueTask InitializeAsync()
    {
        if (containers.SkipReason is not null)
            return;
        await DeleteTopicAsync();
        await CreateTopicAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }
    }

    [Fact]
    public async Task AbortedTransaction_StaysInvisible()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendAsync(Upsert(O1, "Brick"));
        await SendAsync(abort: true, Upsert(O2, "IFC"), Delete(O1));
        await SendAsync(Upsert(O3, "IBPDI"));

        await WaitUntilAsync([(O1, "Brick"), (O3, "IBPDI")]);
        Assert.Empty(Log.Of<OntologyDeletedChange>());
        Assert.DoesNotContain(O2, Log.Of<OntologyUpsertedChange>().Select(c => c.OntologyId));
    }

    [Fact]
    public async Task Tombstone_DeletesTheOntologyAndFiresTheDeletionHook()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);

        await SendAsync(Delete(O1));

        await WaitUntilAsync([(O2, "IFC")]);
        Assert.Equal([O1], Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId));
    }

    [Fact]
    public async Task UnknownEventType_IsSkippedQuietly()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendRawAsync(O1.ToString(), "OntologyRenamed", "{\"OntologyId\":\"" + O1 + "\"}");
        await SendAsync(Upsert(O2, "IFC"));

        await WaitUntilAsync([(O2, "IFC")]);
        Assert.DoesNotContain(Logs.Messages, m => m.Contains("Skipping", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UndecodableMessage_IsSkipped_ReaderContinues()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendRawAsync(O1.ToString(), OntologyEventTypes.OntologyUpserted, "not json");
        await SendRawAsync("ontology-1", OntologyEventTypes.OntologyUpserted, "{\"Name\":\"No GUID\"}");
        await SendRawAsync(O3.ToString(), OntologyEventTypes.OntologyUpserted, "null");
        await SendAsync(Upsert(O2, "IFC"));

        await WaitUntilAsync([(O2, "IFC")]);
        Assert.Equal(3, Logs.Messages.Count(m => m.StartsWith($"Skipping {Topic} [[0]] @", StringComparison.Ordinal)));
        Assert.Contains(Logs.Messages, m => m.Contains("(OntologyUpserted, key ontology-1)", StringComparison.Ordinal) && m.Contains("no ontology key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KeyNotBodyId_IsSkipped()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendRawAsync(O1.ToString(), OntologyEventTypes.OntologyUpserted, "{\"OntologyId\":\"" + O2 + "\",\"Name\":\"IFC\"}");
        await SendAsync(Upsert(O3, "IBPDI"));

        await WaitUntilAsync([(O3, "IBPDI")]);
        Assert.Contains(Logs.Messages, m => m.Contains($"key {O1}): The body names ontology {O2}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rebuild_OverUncompactedHistory_EmitsOnlyNetChanges()
    {
        containers.SkipWithoutDocker();
        // Deleted and recreated, changed and changed back: the topic keeps it all until compaction.
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await SendAsync(Delete(O1));
        await SendAsync(Upsert(O1, "Brick"));
        await SendAsync(Upsert(O2, "IFC changed"));
        await SendAsync(Upsert(O2, "IFC"));
        await StartAsync();
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        Assert.Equal([(O1, true), (O2, true)], Log.Of<OntologyUpsertedChange>().Select(c => (c.OntologyId, c.IsNew)));
        Assert.Empty(Log.Of<OntologyDeletedChange>());
        await StopAsync();

        // Another topic id: the next start reads all of it again.
        await ExecuteAsync("UPDATE ontology_checkpoint SET topic_id = 'another'");
        await SendAsync(Upsert(O3, "IBPDI"), Delete(O2));
        Log.Clear();
        await StartAsync();

        await WaitUntilAsync([(O1, "Brick"), (O3, "IBPDI")]);
        var call = Assert.Single(Log.Batches);
        Assert.Equal([(O3, true)], call.UpsertedOntologies.Select(c => (c.OntologyId, c.IsNew)));
        Assert.Equal([O2], call.DeletedOntologies.Select(c => c.OntologyId));
    }

    [Fact]
    public async Task CrashMidRebuild_ThenRestart_EmitsTheCorrectNetChanges()
    {
        containers.SkipWithoutDocker();
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await StartAsync();
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        await StopAsync();
        await ExecuteAsync("UPDATE ontology_checkpoint SET topic_id = 'another'");
        await SendAsync(Upsert(O3, "IBPDI"), Delete(O1));
        Log.Clear();

        // The end of the rebuild fails once; the reader restarts and resumes the rebuild.
        Log.FailuresLeft = 1;
        await StartAsync();

        await WaitUntilAsync([(O2, "IFC"), (O3, "IBPDI")]);
        Assert.Equal([O3], Log.Of<OntologyUpsertedChange>().Select(c => c.OntologyId));
        Assert.Equal([O1], Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId));
        Assert.Contains(Logs.Messages, m => m.Contains("restarting in 1 s", StringComparison.Ordinal));
        Assert.Null(Progress.LastError);
        // The failed call's writes were rolled back.
        var handled = await HandledAsync();
        Assert.Equal([O1], handled.Where(h => h.Hook == "Deleted").Select(h => h.OntologyId));
        Assert.Single(handled, h => h.OntologyId == O3);
    }

    [Fact]
    public async Task TwoReaders_OnOneDatabase_NoDoubleHooks()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        var second = await StartHostAsync();
        var ids = Ids(20);

        foreach (var id in ids)
            await SendAsync(Upsert(id, "Name " + id));
        await SendAsync(Delete(ids[0]));

        await WaitUntilAsync([.. ids.Skip(1).Select(id => (id, "Name " + id))]);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        var handled = await HandledAsync();
        Assert.Equal(ids.Count + 1, handled.Count);
        Assert.Equal(ids, handled.Where(h => h.Hook == "Upserted").Select(h => h.OntologyId).Order());
        Assert.Contains(Logs.Messages, m => m.Contains("Another reader moved the read position", StringComparison.Ordinal));
        Assert.False(second.Services.GetRequiredService<IOntologyProjectionProgress>().Current.Rebuilding);
    }

    [Fact]
    public async Task RecreatedTopic_KeepsWhatComesBack_AndDeletesWhatIsGoneOnlyAtTheEnd()
    {
        containers.SkipWithoutDocker();
        var kept = Ids(1200);
        var gone = Ids(50, start: 1200);
        await StartAsync();
        await SendAsync([.. kept.Concat(gone).Select(id => Upsert(id, "Name " + id))]);
        await WaitUntilCaughtUpAsync(kept.Count + gone.Count);
        var oldTopicId = (await CheckpointAsync()).TopicId;
        await StopAsync();

        await DeleteTopicAsync();
        await CreateTopicAsync();
        Log.Clear();

        // Watches the ontologies that come back: none may be missing at any time.
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var fewest = int.MaxValue;
        var watcher = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                await using var db = NewDb();
                var count = await db.Set<ProjectedOntology>().CountAsync(u => kept.Contains(u.OntologyId), CancellationToken.None);
                fewest = Math.Min(fewest, count);
                await Task.Delay(10, CancellationToken.None);
            }
        }, CancellationToken.None);
        // A deletion before the whole republish was applied would see fewer of it.
        var republishedAtDeletion = new ConcurrentBag<int>();
        Log.OnCall = async (db, call) =>
        {
            if (call.DeletedOntologies.Count > 0)
                republishedAtDeletion.Add(await db.Set<ProjectedOntology>().CountAsync(u => u.Name.StartsWith("Republished "), CancellationToken.None));
        };

        await StartAsync();
        await WaitForLogAsync(HoldMessage);
        Assert.Equal(new OntologyTopicProgress { Rebuilding = true }, TopicProgress);

        // The OntologyService republishes in one transaction, read in several batches.
        await SendAsync([.. kept.Select(id => Upsert(id, "Republished " + id))]);
        await WaitUntilCaughtUpAsync(kept.Count);
        watching.Cancel();
        await watcher;

        Assert.Equal(kept.Count, fewest);
        Assert.Equal(gone, Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId));
        Assert.NotEmpty(republishedAtDeletion);
        Assert.All(republishedAtDeletion, count => Assert.Equal(kept.Count, count));
        Assert.Equal(kept, Log.Of<OntologyUpsertedChange>().Where(c => !c.IsNew).Select(c => c.OntologyId));
        var checkpoint = await CheckpointAsync();
        Assert.NotEqual(oldTopicId, checkpoint.TopicId);
        Assert.False(checkpoint.Rebuilding);
        Assert.Equal(new OntologyTopicProgress { CaughtUp = true, Position = checkpoint.NextOffset }, TopicProgress);
    }

    [Fact]
    public async Task RecreatedEmptyTopic_DeletesNothing_UntilTheServiceRepublishes()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        // Past the rebuild of the empty topic, so the hooks report in message order.
        await WaitUntilAsync([]);
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"), Upsert(O3, "IBPDI"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC"), (O3, "IBPDI")]);
        await StopAsync();
        await DeleteTopicAsync();
        await CreateTopicAsync();

        await StartAsync();
        await WaitForLogAsync(HoldMessage);
        // An aborted transaction is no message either.
        await SendAsync(abort: true, Upsert(O4, "Energy"));
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);

        Assert.Equal([O1, O2, O3], await ProjectedIdsAsync());
        Assert.Empty(Log.Of<OntologyDeletedChange>());
        Assert.Equal(new OntologyTopicProgress { Rebuilding = true }, TopicProgress);
        Assert.True((await CheckpointAsync()).Rebuilding);

        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC changed"));

        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC changed")]);
        Assert.Equal([O3], Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId));
        Assert.Equal(
            [(O1, true), (O2, true), (O3, true), (O2, false)],
            Log.Of<OntologyUpsertedChange>().Select(c => (c.OntologyId, c.IsNew)));
    }

    [Fact]
    public async Task RecreatedTopicWithOnlyATombstone_IsNotEmpty()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        await StopAsync();

        await DeleteTopicAsync();
        await CreateTopicAsync();
        await SendAsync(Delete(O1));
        await StartAsync();

        await WaitUntilAsync([]);
        Assert.Equal([O1, O2], Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId));
    }

    [Fact]
    public async Task TopicDeleted_WhileCaughtUpAndIdle_KeepsTheOntologies_UntilTheTopicIsBack()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        Log.Clear();

        await DeleteTopicAsync();

        // The client reports the topic gone once topic.metadata.propagation.max.ms (30 s) has passed.
        await WaitForAsync(() => TopicProgress is { Rebuilding: true, CaughtUp: false }, "the reader to see the topic gone");
        Assert.Contains(Logs.Messages, m => m.Contains("An assigned topic is gone", StringComparison.Ordinal));
        Assert.False(Progress.CaughtUp);
        Assert.Equal([O1, O2], await ProjectedIdsAsync());
        Assert.Empty(Log.Batches);

        await CreateTopicAsync();
        await SendAsync(Upsert(O1, "Brick"));

        await WaitUntilAsync([(O1, "Brick")]);
        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedOntologies);
        Assert.Equal([O2], call.DeletedOntologies.Select(c => c.OntologyId));
    }

    [Fact]
    public async Task Ontology_WithClassesAndRelations_IsProjectedInFull_AndATombstoneTakesEveryRow()
    {
        containers.SkipWithoutDocker();
        await StartAsync();

        await SendAsync(Brick(O1), Brick(O2, "Copy"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "Copy")]);
        await using (var db = NewDb())
        {
            Assert.Equal(16, await db.Set<ProjectedOntologyClass>().CountAsync(Ct));
            Assert.Equal(10, await db.Set<ProjectedOntologySubClassOf>().CountAsync(Ct));
            Assert.Equal(10, await db.Set<ProjectedOntologyPredicate>().CountAsync(Ct));
            Assert.Equal(24, await db.Set<ProjectedOntologyRelationClass>().CountAsync(Ct));
        }

        await SendAsync(Delete(O1));

        await WaitUntilAsync([(O2, "Copy")]);
        await using (var db = NewDb())
        {
            Assert.Equal(0, await db.Set<ProjectedOntologyClass>().CountAsync(c => c.OntologyId == O1, Ct));
            Assert.Equal(0, await db.Set<ProjectedOntologyRelationClass>().CountAsync(c => c.OntologyId == O1, Ct));
            Assert.Equal(8, await db.Set<ProjectedOntologyClass>().CountAsync(Ct));
        }
    }

    [Fact]
    public async Task TopicRecreatedWhileReading_IsRebuilt()
    {
        containers.SkipWithoutDocker();
        var old = Ids(600);
        var fresh = Ids(700, start: 1000);
        await SendAsync(Upsert(old[0], "Old"));
        // Small fetches: the rest of the old topic waits in the broker while the reader is held.
        await StartAsync(o => o.ConfigureKafka = c => c.Set("queued.max.messages.kbytes", "1"));
        await WaitUntilAsync([(old[0], "Old")]);
        var blocked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Log.OnCall = async (_, _) =>
        {
            blocked.TrySetResult();
            await release.Task;
        };
        await SendAsync([.. old.Skip(1).Select(id => Upsert(id, "Old"))]);
        await blocked.Task.WaitAsync(Timeout, Ct);

        await DeleteTopicAsync();
        await CreateTopicAsync();
        await SendAsync([.. fresh.Select(id => Upsert(id, "Fresh"))]);
        Log.OnCall = null;
        release.TrySetResult();

        // A fetch while the new topic is shorter than the read position fails and restarts the reader;
        // otherwise the reader reads on at the old position, and only a restart compares the topic id.
        await WaitForPositionAsync(701);
        await StopAsync();
        await StartAsync();

        await WaitUntilAsync([.. fresh.Select(id => (id, "Fresh"))]);
        Assert.Contains(Logs.Messages, m => m.Contains("the topic was recreated", StringComparison.Ordinal));
        var deleted = Log.Of<OntologyDeletedChange>().Select(c => c.OntologyId).ToList();
        Assert.Equal(deleted.Count, deleted.Distinct().Count());
        Assert.All(deleted, id => Assert.Contains(id, old));
        Assert.Contains(old[0], deleted);
    }

    [Fact]
    public async Task TopicRecreatedEmpty_WhileIdle_KeepsTheOntologies_UntilTheServiceRepublishes()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        Log.Clear();

        await DeleteTopicAsync();
        await CreateTopicAsync();

        // The fetch at the old position is out of range.
        await WaitForLogAsync(HoldMessage);
        Assert.Contains(Logs.Messages, m => m.Contains("outside its partition", StringComparison.Ordinal));
        Assert.Equal([O1, O2], await ProjectedIdsAsync());
        Assert.Empty(Log.Batches);
        Assert.Equal(new OntologyTopicProgress { Rebuilding = true }, TopicProgress);

        await SendAsync(Upsert(O1, "Brick"));

        await WaitUntilAsync([(O1, "Brick")]);
        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedOntologies);
        Assert.Equal([O2], call.DeletedOntologies.Select(c => c.OntologyId));
    }

    [Fact]
    public async Task TopicRecreatedShorter_WhileIdle_IsRebuilt()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"), Upsert(O3, "IBPDI"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC"), (O3, "IBPDI")]);
        Log.Clear();

        await DeleteTopicAsync();
        await CreateTopicAsync();
        await SendAsync(Upsert(O1, "Brick"));

        await WaitUntilAsync([(O1, "Brick")]);
        Assert.Contains(Logs.Messages, m => m.Contains("outside its partition", StringComparison.Ordinal));
        var call = Assert.Single(Log.Batches);
        Assert.Empty(call.UpsertedOntologies);
        Assert.Equal([O2, O3], call.DeletedOntologies.Select(c => c.OntologyId));
    }

    [Fact]
    public async Task TopicRecreatedLonger_WhileIdle_IsReadOnAtTheOldPosition_UntilTheReaderRestarts()
    {
        containers.SkipWithoutDocker();
        // After the failed fetch of the deleted topic, the client waits until the new one holds more than
        // the old position, and reads on there without an error.
        await StartAsync(o => o.ConfigureKafka = c => c.Set("fetch.error.backoff.ms", "10000"));
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        Assert.Equal(3, TopicProgress.Position);

        await DeleteTopicAsync();
        await CreateTopicAsync();
        var fresh = Ids(6);
        await SendAsync([.. fresh.Select(id => Upsert(id, "Fresh"))]);

        // The topic id is compared only when the reader assigns the topic.
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC"), .. fresh.Skip(3).Select(id => (id, "Fresh"))]);
        Log.Clear();

        await StopAsync();
        await StartAsync();

        await WaitUntilAsync([.. fresh.Select(id => (id, "Fresh"))]);
        Assert.Contains(Logs.Messages, m => m.Contains("the topic was recreated", StringComparison.Ordinal));
        var call = Assert.Single(Log.Batches);
        Assert.Equal(fresh.Take(3), call.UpsertedOntologies.Select(c => c.OntologyId));
        Assert.Equal([O1, O2], call.DeletedOntologies.Select(c => c.OntologyId));
    }

    [Fact]
    public async Task CaughtUp_WithoutWaitingForAnEmptyFetchAnswer()
    {
        containers.SkipWithoutDocker();
        // The broker holds an empty fetch for fetch.wait.max.ms (5 s); the end is known before.
        var quick = TimeSpan.FromSeconds(4.5);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await StartAsync();
        await WaitUntilAsync([], quick);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, quick);

        // How soon the broker answers a held fetch once messages arrive is up to the broker, not the reader.
        await SendAsync(Upsert(O1, "Brick"));
        await WaitUntilAsync([(O1, "Brick")]);
        Assert.Equal(2, (await CheckpointAsync()).NextOffset);

        await SendAsync(Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        Assert.Equal(4, (await CheckpointAsync()).NextOffset);

        // Stopping does not wait for the fetch the broker holds.
        clock.Restart();
        await StopAsync();
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CleanStart_OnAnEmptyTopic_IsCaughtUpAtOnce()
    {
        containers.SkipWithoutDocker();
        await SendAsync(abort: true, Upsert(O1, "Brick"));

        await StartAsync();

        await WaitUntilAsync([]);
        Assert.Equal(new OntologyTopicProgress { CaughtUp = true, Position = 2 }, TopicProgress);
        var checkpoint = await CheckpointAsync();
        Assert.Equal(2, checkpoint.NextOffset);
        Assert.NotNull(checkpoint.TopicId);
        Assert.False(checkpoint.Rebuilding);
        Assert.Equal(_group, checkpoint.ConsumerGroup);
        Assert.Empty(Log.Batches);
        Assert.DoesNotContain(Logs.Messages, m => m.Contains(HoldMessage, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CleanStart_OnAMissingTopic_IsCaughtUp_AndReadsTheTopicOnceItExists()
    {
        containers.SkipWithoutDocker();
        await DeleteTopicAsync();

        await StartAsync();

        await WaitUntilAsync([]);
        await using (var db = NewDb())
            Assert.Empty(await db.Set<OntologyCheckpoint>().ToListAsync(Ct));

        await CreateTopicAsync();
        await SendAsync(Upsert(O1, "Brick"));
        await WaitUntilAsync([(O1, "Brick")]);
    }

    [Fact]
    public async Task Restart_ResumesAtTheStoredPosition()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"));
        await WaitUntilAsync([(O1, "Brick")]);
        await StopAsync();

        await SendAsync(Upsert(O2, "IFC"));
        await StartAsync();

        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        Assert.Equal([O1, O2], Log.Of<OntologyUpsertedChange>().Select(c => c.OntologyId));
        Assert.DoesNotContain(Logs.Messages, m => m.Contains("Rebuilding", StringComparison.Ordinal) && !m.Contains("no position is stored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Handlers_AreToldWhenTheReaderReachesTheEnd()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await WaitUntilAsync([]);

        Assert.Contains(Topic, Log.CaughtUp);
    }

    [Fact]
    public async Task CaughtUp_OnlyAtTheSavedEnd_AndFalseWhileABatchIsSaved()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await WaitUntilAsync([]);
        Assert.Equal(0, TopicProgress.Position);
        var caughtUpInHooks = new ConcurrentQueue<bool>();
        Log.OnCall = (_, _) =>
        {
            caughtUpInHooks.Enqueue(Progress.CaughtUp);
            return Task.CompletedTask;
        };

        // Each transaction ends with a commit marker: the end lies behind it.
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);
        Assert.Equal((3L, 3L), ((await CheckpointAsync()).NextOffset, TopicProgress.Position));

        await SendAsync(Upsert(O3, "IBPDI"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC"), (O3, "IBPDI")]);
        Assert.Equal((5L, 5L), ((await CheckpointAsync()).NextOffset, TopicProgress.Position));

        // The handlers run inside the batch's transaction.
        Assert.NotEmpty(caughtUpInHooks);
        Assert.DoesNotContain(true, caughtUpInHooks);
    }

    [Fact]
    public async Task Position_IsLoadedFromTheCheckpoint_WhenTheTopicIsAssigned()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"));
        await WaitUntilAsync([(O1, "Brick")]);
        await StopAsync();
        var stored = (await CheckpointAsync()).NextOffset;
        Assert.NotEqual(0, stored);
        await SendAsync(Upsert(O2, "IFC"));

        // Blocks the first batch after the restart, before it is saved.
        var blocked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Log.OnCall = async (_, _) =>
        {
            blocked.TrySetResult();
            await release.Task;
        };
        try
        {
            await StartAsync();
            await blocked.Task.WaitAsync(Timeout, Ct);

            Assert.Equal(new OntologyTopicProgress { Pending = 4 - stored, Position = stored }, TopicProgress);
        }
        finally
        {
            release.TrySetResult();
        }
        await WaitForPositionAsync(4);
    }

    [Fact]
    public async Task ConsumerGroup_GetsTheReadPosition_ForMonitoring()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"), Upsert(O2, "IFC"));
        await WaitUntilAsync([(O1, "Brick"), (O2, "IFC")]);

        // The end of the topic, past the commit marker at 2.
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        var partition = new ConsumerGroupTopicPartitions(_group, [new TopicPartition(Topic, 0)]);
        var deadline = DateTime.UtcNow + Timeout;
        long committed;
        while ((committed = (await admin.ListConsumerGroupOffsetsAsync([partition])).Single().Partitions.Single().Offset.Value) != 3)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"The consumer group is at {committed}, expected 3.");
            await Task.Delay(200, Ct);
        }
        Assert.Equal((await CheckpointAsync()).NextOffset, TopicProgress.Position);
    }

    [Fact]
    public async Task Pending_ComesFromTheHighWatermark()
    {
        containers.SkipWithoutDocker();
        await StartAsync();
        await SendAsync(Upsert(O1, "Brick"));
        await WaitUntilAsync([(O1, "Brick")]);

        // The reader is stopped while the messages are produced, so that its first fetch already
        // answers with the end of the topic; a reader that fetches while they arrive knows only part of it.
        await StopAsync();

        // Blocks the second batch, after the first was saved.
        var blocked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var calls = 0;
        Log.OnCall = async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                blocked.TrySetResult();
                await release.Task;
            }
        };
        // Outside a transaction, so that the high watermark has no commit marker.
        using (var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build())
        {
            foreach (var id in Ids(3000))
            {
                producer.Produce(Topic, new Message<string, byte[]>
                {
                    Key = OntologyEventKeys.Ontology(id),
                    Value = OntologyEventJson.SerializeToUtf8Bytes(Upsert(id, "Name " + id)),
                    Headers = new Headers { { OntologyEventHeaders.Type, Encoding.UTF8.GetBytes(OntologyEventTypes.OntologyUpserted) } },
                });
            }
            producer.Flush(Ct);
        }
        await StartAsync();
        try
        {
            await blocked.Task.WaitAsync(Timeout, Ct);

            var applied = (await CheckpointAsync()).NextOffset;
            Assert.InRange(applied, 3, 2 + OntologyProjectionConsumer<SampleDbContext>.MaxBatchSize);
            Assert.Equal(new OntologyTopicProgress { Pending = 3002 - applied, Position = applied }, TopicProgress);
            Assert.Equal(3002 - applied, Progress.Pending);
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitUntilCaughtUpAsync(3001);
        Assert.Equal(0, Progress.Pending);
    }

    private string BootstrapServers => containers.Kafka!.GetBootstrapAddress();

    private SampleDbContext NewDb() => new(new DbContextOptionsBuilder<SampleDbContext>().UseNpgsql(_connectionString).Options);

    private async Task StartAsync(Action<OntologyProjectionOptions>? configure = null) => _host = await StartHostAsync(configure);

    private async Task<IHost> StartHostAsync(Action<OntologyProjectionOptions>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddProvider(Logs);
        builder.Services.AddSingleton(Log);
        builder.Services.AddDbContext<SampleDbContext>(o => o.UseNpgsql(_connectionString));
        builder.Services.AddOntologyProjection<SampleDbContext>(o =>
        {
            o.ConsumerGroup = _group;
            o.BootstrapServers = BootstrapServers;
            configure?.Invoke(o);
        });
        builder.Services.AddOntologyProjectionHandler<RecordingHandler>();
        var host = builder.Build();
        _hosts.Add(host);
        await host.StartAsync(Ct);
        return host;
    }

    private async Task StopAsync()
    {
        await _host!.StopAsync(Ct);
        _hosts.Remove(_host);
        _host.Dispose();
        _host = null;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = NewDb();
        await db.Database.ExecuteSqlRawAsync(sql, Ct);
    }

    private async Task WaitForLogAsync(string text)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!Logs.Messages.Any(m => m.Contains(text, StringComparison.Ordinal)))
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"No log message contains \"{text}\".");
            await Task.Delay(100, Ct);
        }
    }

    private async Task WaitForAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting for {what} ({TopicProgress}).");
            await Task.Delay(100, Ct);
        }
    }

    private async Task<List<Guid>> ProjectedIdsAsync()
    {
        await using var db = NewDb();
        return await db.Set<ProjectedOntology>().AsNoTracking().OrderBy(u => u.OntologyId).Select(u => u.OntologyId).ToListAsync(Ct);
    }

    private async Task<List<HandledEvent>> HandledAsync()
    {
        await using var db = NewDb();
        return await db.HandledEvents.AsNoTracking().ToListAsync(Ct);
    }

    /// <summary>Waits until the projection is caught up and holds exactly <paramref name="expected"/>, ordered by id.</summary>
    private async Task WaitUntilAsync((Guid Id, string Name)[] expected, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? Timeout);
        while (true)
        {
            await using (var db = NewDb())
            {
                var rows = (await db.Set<ProjectedOntology>().AsNoTracking().OrderBy(u => u.OntologyId).ToListAsync(Ct)).Select(u => (u.OntologyId, u.Name)).ToList();
                if (Progress.CaughtUp && rows.SequenceEqual(expected))
                    return;
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"The projection holds [{string.Join(", ", rows.Take(5))}{(rows.Count > 5 ? ", ..." : "")}] ({TopicProgress}), expected [{string.Join(", ", expected.Take(5))}].");
            }
            await Task.Delay(200, Ct);
        }
    }

    private async Task WaitForPositionAsync(long position)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (TopicProgress.Position != position)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"The position is {TopicProgress.Position}, expected {position}.");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>Waits until the projection is caught up and holds <paramref name="count"/> ontologies.</summary>
    private async Task WaitUntilCaughtUpAsync(int count)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            await using (var db = NewDb())
            {
                var rows = await db.Set<ProjectedOntology>().CountAsync(Ct);
                if (Progress.CaughtUp && rows == count)
                    return;
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"The projection holds {rows} ontologies ({TopicProgress}), expected {count}.");
            }
            await Task.Delay(200, Ct);
        }
    }

    private async Task<OntologyCheckpoint> CheckpointAsync()
    {
        await using var db = NewDb();
        return await db.Set<OntologyCheckpoint>().AsNoTracking().SingleAsync(Ct);
    }

    private Task SendAsync(params OntologyEvent[] events) => SendAsync(abort: false, events);

    /// <summary>Sends the events in one transaction, as the OntologyService does; aborts it if asked.</summary>
    private async Task SendAsync(bool abort, params OntologyEvent[] events)
    {
        using var producer = new ProducerBuilder<string, byte[]?>(new ProducerConfig
        {
            BootstrapServers = BootstrapServers,
            TransactionalId = "core-ontology.test",
        }).Build();
        producer.InitTransactions(TimeSpan.FromSeconds(30));
        producer.BeginTransaction();
        var sent = new List<Task>();
        foreach (var ontologyEvent in events)
        {
            var upserted = ontologyEvent as OntologyUpserted;
            var headers = new Headers();
            var type = upserted is null ? OntologyEventTypes.OntologyDeleted : OntologyEventTypes.OntologyUpserted;
            foreach (var (name, value) in OntologyEventHeaders.Create(type, "core-ontology", DateTimeOffset.UtcNow, tombstone: upserted is null))
                headers.Add(name, Encoding.UTF8.GetBytes(value));
            sent.Add(producer.ProduceAsync(Topic, new Message<string, byte[]?>
            {
                Key = OntologyEventKeys.Ontology(ontologyEvent.OntologyId),
                Value = upserted is null ? null : OntologyEventJson.SerializeToUtf8Bytes(upserted),
                Headers = headers,
            }, Ct));
        }
        await Task.WhenAll(sent);
        if (abort)
            producer.AbortTransaction();
        else
            producer.CommitTransaction();
    }

    private async Task SendRawAsync(string key, string eventType, string body)
    {
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build();
        await producer.ProduceAsync(Topic, new Message<string, string>
        {
            Key = key,
            Value = body,
            Headers = new Headers { { OntologyEventHeaders.Type, Encoding.UTF8.GetBytes(eventType) } },
        }, Ct);
    }

    private async Task CreateTopicAsync()
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        await admin.CreateTopicsAsync([new TopicSpecification
        {
            Name = Topic,
            NumPartitions = 1,
            ReplicationFactor = 1,
            Configs = OntologyTopics.Configs.ToDictionary(),
        }]);
        // A new topic takes a moment to show up in the metadata.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var metadata = admin.GetMetadata(Topic, TimeSpan.FromSeconds(5));
            if (metadata.Topics.Single().Error.Code == ErrorCode.NoError && metadata.Topics.Single().Partitions.Count == 1)
                return;
            await Task.Delay(250, Ct);
        }
    }

    private async Task DeleteTopicAsync()
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        try
        {
            await admin.DeleteTopicsAsync([Topic]);
        }
        catch (DeleteTopicsException ex) when (ex.Results.All(r => r.Error.Code == ErrorCode.UnknownTopicOrPart))
        {
            return;
        }
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (admin.GetMetadata(TimeSpan.FromSeconds(5)).Topics.All(t => t.Topic != Topic))
                return;
            await Task.Delay(250, Ct);
        }
    }
}
