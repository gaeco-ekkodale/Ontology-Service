// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Security.Cryptography;
using System.Text;
using Confluent.Kafka;
using Gaeco.Ontology.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Gaeco.Ontology.Api.Messaging;
using Gaeco.Ontology.Api.Options;
using Gaeco.Ontology.Api.Services.Publishing;
using Gaeco.Ontology.Domain.Repositories;
using Shouldly;
using static Gaeco.Ontology.Infrastructure.Tests.TestOntologies;

namespace Gaeco.Ontology.Infrastructure.Tests.Services;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

/// <summary>The publication against PostgreSQL and a transactional topic in memory.</summary>
public class OntologyPublicationTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _fixture;
    private readonly InMemoryStorage _storage = new();
    private readonly FakeBroker _broker = new();

    public OntologyPublicationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FirstPublish_SendsAnUpsertPerOntologyInOneTransactionWithCloudEventHeaders()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall \"outer\"");
        var slabs = await CreateAsync(services, "Slabs", "Slab");

        (await PublishAsync(services)).ShouldBeTrue();

        _broker.Transactions.ShouldBe(1);
        _broker.Messages.Select(m => m.Key).ShouldBe(Ordered(walls, slabs).Select(OntologyEventKeys.Ontology));
        var message = _broker.Messages.Single(m => m.Key == OntologyEventKeys.Ontology(walls));
        message.Headers.Keys.ShouldBe(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time", "content-type"]);
        (message.Headers["ce_specversion"], message.Headers["ce_type"], message.Headers["ce_source"], message.Headers["content-type"])
            .ShouldBe(("1.0", "OntologyUpserted", "core-ontology", "application/json"));
        message.Headers["ce_time"].ShouldEndWith("Z");
        _broker.Messages.Select(m => m.Headers["ce_id"]).Distinct().Count().ShouldBe(2);
        Encoding.UTF8.GetString(message.Value!).ShouldBe(
            $$"""{"OntologyId":"{{walls}}","Name":"Walls","Classes":[{"Uri":"http://example.org/C0","Label":"Wall \"outer\""}],"Predicates":[],"Relations":[]}""");

        var position = await PositionAsync();
        (position.TopicId, position.NextOffset).ShouldBe((_broker.TopicId, _broker.HighWatermark));
        (await PublishedAsync()).Keys.ShouldBe([walls, slabs], ignoreOrder: true);
    }

    [Fact]
    public async Task Commit_RecordsTheLastOffsetPlusTheMarkerWithoutAskingTheBrokerAgain()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        await CreateAsync(services, "Slabs", "Slab");

        await PublishAsync(services);

        _broker.Calls[^1].ShouldBe("commit");
        (await PositionAsync()).NextOffset.ShouldBe(_broker.Messages[^1].Offset + 2);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    [Fact]
    public async Task NextPublish_ReadsOnlyChangedFilesAndSendsTheChangeAndATombstone()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        var slabs = await CreateAsync(services, "Slabs", "Slab");
        await PublishAsync(services);
        var reads = _storage.Reads;
        await PublishAsync(services);
        (_broker.Transactions, _storage.Reads).ShouldBe((1, reads));

        await ReplaceAsync(services, walls, "Walls", "Wall", "Door");
        await DeleteAsync(services, slabs);
        await PublishAsync(services);

        _storage.Reads.ShouldBe(reads + 1);
        _broker.Transactions.ShouldBe(2);
        var (upsert, tombstone) = (_broker.Messages[^2], _broker.Messages[^1]);
        (upsert.Key, upsert.Headers["ce_type"]).ShouldBe((OntologyEventKeys.Ontology(walls), OntologyEventTypes.OntologyUpserted));
        (tombstone.Key, tombstone.Headers["ce_type"], tombstone.Value).ShouldBe((OntologyEventKeys.Ontology(slabs), OntologyEventTypes.OntologyDeleted, null));
        tombstone.Headers.Keys.ShouldBe(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time"]);
        (await PublishedAsync()).Keys.ShouldBe([walls]);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    [Fact]
    public async Task ReplacedWithTheSameContent_IsReadButNotSentAgain()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);

        await ReplaceAsync(services, walls, "Walls", "Wall");
        await PublishAsync(services);

        _broker.Messages.Count.ShouldBe(1);
        (await PublicationsAsync())[walls].ObjectKey.ShouldBe((await OntologyAsync(walls)).ObjectKey);
    }

    [Fact]
    public async Task MissingFile_SkipsThatOntologyWithoutDeletingItAndPublishesTheOthers()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        var slabs = await CreateAsync(services, "Slabs", "Slab");
        var file = _storage.Objects.Single(o => o.Key.Contains(walls.ToString()));
        _storage.Objects.TryRemove(file.Key, out _);

        (await PublishAsync(services)).ShouldBeTrue();

        _broker.Messages.Select(m => m.Key).ShouldBe([OntologyEventKeys.Ontology(slabs)]);
        services.GetRequiredService<OntologyPublicationProgress>().Current.Retrying.ShouldBeTrue();

        _storage.Objects[file.Key] = file.Value;
        await PublishAsync(services);

        _broker.Messages.Select(m => m.Key).ShouldBe([OntologyEventKeys.Ontology(slabs), OntologyEventKeys.Ontology(walls)]);
        services.GetRequiredService<OntologyPublicationProgress>().Current.Retrying.ShouldBeFalse();
    }

    [Fact]
    public async Task PublicationsRightAfterEachOther_ReadNothingBack()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);
        _broker.Calls.Clear();

        await ReplaceAsync(services, walls, "Walls", "Wall", "Door");
        await PublishAsync(services);
        await CreateAsync(services, "Slabs", "Slab");
        await PublishAsync(services);

        _broker.Calls.ShouldBe(["begin", "produce", "commit", "begin", "produce", "commit"]);
        _broker.Transactions.ShouldBe(3);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    [Fact]
    public async Task IdleCycle_MakesNoBrokerCall()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);
        _broker.Calls.Clear();

        (await PublishAsync(services)).ShouldBeTrue();

        _broker.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TopicRecreatedWhileRunning_IsFoundAtTheNextSendAndReadBack()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        var slabs = await CreateAsync(services, "Slabs", "Slab");
        await PublishAsync(services);

        _broker.Recreate();
        _broker.Calls.Clear();
        var roofs = await CreateAsync(services, "Roofs", "Roof");
        await PublishAsync(services);

        // The first message lands at 0 instead of the recorded 3: aborted, read back, sent again.
        _broker.Calls.ShouldBe(["begin", "produce", "abort", "ensure", "read", "begin", "produce", "produce", "produce", "commit"]);
        _broker.Messages.Select(m => m.Key).ShouldBe(Ordered(walls, slabs, roofs).Select(OntologyEventKeys.Ontology));
        var position = await PositionAsync();
        (position.TopicId, position.NextOffset).ShouldBe((_broker.TopicId, _broker.HighWatermark));
    }

    [Fact]
    public async Task StartWithARecreatedTopic_ReadsItBackAndPublishesTheDatabaseStateAgain()
    {
        await using (var running = await CreateServicesAsync())
        {
            await CreateAsync(running, "Walls", "Wall");
            await CreateAsync(running, "Slabs", "Slab");
            await PublishAsync(running);
        }

        _broker.Recreate();
        _broker.Calls.Clear();
        await using var services = await RestartAsync();
        await PublishAsync(services);

        _broker.Calls.ShouldBe(["init", "ensure", "read", "begin", "produce", "produce", "commit"]);
        _broker.Messages.Count.ShouldBe(2);
        var position = await PositionAsync();
        (position.TopicId, position.NextOffset).ShouldBe((_broker.TopicId, _broker.HighWatermark));
    }

    [Fact]
    public async Task DatabaseRestoredFromABackup_SendsTheCorrectionsAndATombstoneForWhatWasCreatedAfterIt()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        var slabs = await CreateAsync(services, "Slabs", "Slab");
        await PublishAsync(services);
        await BackUpAsync();
        await ReplaceAsync(services, walls, "Walls", "Wall", "Door");
        await DeleteAsync(services, slabs);
        var doors = await CreateAsync(services, "Doors", "Door");
        await PublishAsync(services);
        var sent = _broker.Messages.Count;

        await RestoreAsync();
        await using var restarted = await RestartAsync();
        await PublishAsync(restarted);

        // The topic holds the newer state; the database the older one, which goes out again.
        _broker.Messages.Skip(sent).Select(m => (m.Key, m.Headers["ce_type"])).ShouldBe(
            new[] { (walls, OntologyEventTypes.OntologyUpserted), (slabs, OntologyEventTypes.OntologyUpserted) }
                .OrderBy(e => e.Item1).Select(e => (OntologyEventKeys.Ontology(e.Item1), e.Item2))
                .Append((OntologyEventKeys.Ontology(doors), OntologyEventTypes.OntologyDeleted)));
        (await PublishedAsync()).Keys.ShouldBe([walls, slabs], ignoreOrder: true);
        await PublishAsync(restarted);
        _broker.Messages.Count.ShouldBe(sent + 3);
    }

    [Fact]
    public async Task OldOrForeignMessages_AreReplacedOrGetATombstone()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        // Messages of the former contract: an event with the old header and a run end marker.
        var body = Encoding.UTF8.GetBytes($$"""{"OntologyId":"{{walls}}","Name":"Walls","Classes":[{"Uri":"http://example.org/C0","Label":"Wall"}],"Predicates":[],"Relations":[]}""");
        _broker.AppendCommitted(OntologyEventKeys.Ontology(walls), new() { ["event_type"] = "OntologyUpserted" }, body);
        _broker.AppendCommitted("run-1", new() { ["event_type"] = "RunCompleted" }, Encoding.UTF8.GetBytes("""{"RunId":"run-1","Count":1}"""));

        await PublishAsync(services);

        _broker.Messages.Skip(2).Select(m => (m.Key, m.Headers["ce_type"], m.Value is null)).ShouldBe(
            [(OntologyEventKeys.Ontology(walls), OntologyEventTypes.OntologyUpserted, false), ("run-1", OntologyEventTypes.OntologyDeleted, true)]);
        await PublishAsync(services);
        _broker.Messages.Count.ShouldBe(4);
    }

    [Fact]
    public async Task FailedSend_AbortsTheTransactionAndTheNextCycleReadsBackAndSendsItAgain()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        var slabs = await CreateAsync(services, "Slabs", "Slab");
        _broker.FailOnKey = OntologyEventKeys.Ontology(Ordered(walls, slabs)[1]);

        await Should.ThrowAsync<InvalidOperationException>(() => PublishAsync(services));

        _broker.Messages.ShouldBeEmpty();
        _broker.Aborted.ShouldBe(1);
        (await PublishedAsync()).ShouldBeEmpty();

        _broker.FailOnKey = null;
        _broker.Calls.Clear();
        await PublishAsync(services);

        _broker.Calls.ShouldContain("read");
        _broker.Messages.Select(m => m.Key).ShouldBe(Ordered(walls, slabs).Select(OntologyEventKeys.Ontology));
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    [Fact]
    public async Task CommittedButNotRecorded_ReadsTheTopicBackAndSendsNothingTwice()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        _broker.ErrorAfterCommit = new InvalidOperationException("Simulated crash after the commit.");

        await Should.ThrowAsync<InvalidOperationException>(() => PublishAsync(services));
        await PublishAsync(services);

        _broker.Messages.Count.ShouldBe(1);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    [Fact]
    public async Task RetriableCommitError_CommitsAgainWithoutAbortingAndRecordsOnce()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);
        _broker.Calls.Clear();
        var roofs = await CreateAsync(services, "Roofs", "Roof");
        _broker.CommitErrors.Enqueue(Retriable());

        (await PublishAsync(services)).ShouldBeTrue();

        _broker.Calls.ShouldBe(["begin", "produce", "commit", "commit"]);
        (_broker.Transactions, _broker.Aborted).ShouldBe((2, 0));
        _broker.Messages.Count(m => m.Key == OntologyEventKeys.Ontology(roofs)).ShouldBe(1);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
        (await PublishedAsync()).Keys.ShouldContain(roofs);
    }

    [Fact]
    public async Task RetriableCommitErrorThatPersists_CreatesTheProducerAnewWithoutAbortingAndRecordsNothing()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);
        var before = await PositionAsync();
        _broker.Calls.Clear();
        var roofs = await CreateAsync(services, "Roofs", "Roof");
        for (var i = 0; i < OntologiesPublisher.MaxCommitAttempts; i++)
            _broker.CommitErrors.Enqueue(Retriable());

        await Should.ThrowAsync<KafkaRetriableException>(() => PublishAsync(services));

        _broker.Calls.ShouldBe(["begin", "produce", .. Enumerable.Repeat("commit", OntologiesPublisher.MaxCommitAttempts), "reset"]);
        (await PositionAsync()).NextOffset.ShouldBe(before.NextOffset);
        (await PublishedAsync()).Keys.ShouldNotContain(roofs);

        _broker.Calls.Clear();
        await PublishAsync(services);

        _broker.Calls.Take(3).ShouldBe(["init", "ensure", "read"]);
        _broker.Messages.Count(m => m.Key == OntologyEventKeys.Ontology(roofs)).ShouldBe(1);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    [Fact]
    public async Task CommitRequiresAbort_AbortsAndSendsAgainInANewTransaction()
    {
        await using var services = await CreateServicesAsync();
        var walls = await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);
        _broker.Calls.Clear();
        var roofs = await CreateAsync(services, "Roofs", "Roof");
        _broker.CommitErrors.Enqueue(new KafkaTxnRequiresAbortException(new Error(ErrorCode.InvalidTxnState, "Simulated abortable error.")));

        (await PublishAsync(services)).ShouldBeTrue();

        _broker.Calls.ShouldBe(["begin", "produce", "commit", "abort", "ensure", "read", "begin", "produce", "commit"]);
        _broker.Aborted.ShouldBe(1);
        _broker.Messages.Select(m => m.Key).ShouldBe([OntologyEventKeys.Ontology(walls), OntologyEventKeys.Ontology(roofs)]);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
        (await PublishedAsync()).Keys.ShouldBe([walls, roofs], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FatalCommitError_CreatesTheProducerAnewRecordsNothingAndTheNextCycleChecksTheTopic(bool committed)
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);
        var before = await PositionAsync();
        _broker.Calls.Clear();
        var roofs = await CreateAsync(services, "Roofs", "Roof");
        var fenced = new KafkaException(new Error(ErrorCode.Local_Fatal, "Simulated fencing.", true));
        if (committed)
            _broker.ErrorAfterCommit = fenced;
        else
            _broker.CommitErrors.Enqueue(fenced);

        (await Should.ThrowAsync<KafkaException>(() => PublishAsync(services))).ShouldBeSameAs(fenced);

        _broker.Calls.ShouldBe(["begin", "produce", "commit", "reset"]);
        (await PositionAsync()).NextOffset.ShouldBe(before.NextOffset);
        (await PublishedAsync()).Keys.ShouldNotContain(roofs);

        _broker.Calls.Clear();
        await PublishAsync(services);

        // The new producer's init aborts the transaction if it was not committed.
        _broker.Calls.Take(3).ShouldBe(["init", "ensure", "read"]);
        _broker.Messages.Count(m => m.Key == OntologyEventKeys.Ontology(roofs)).ShouldBe(1);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
        (await PublishedAsync()).Keys.ShouldContain(roofs);
    }

    [Fact]
    public async Task FailedAbort_CreatesTheProducerAnewAndTheNextCycleChecksTheTopic()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        await PublishAsync(services);
        _broker.Calls.Clear();
        var roofs = await CreateAsync(services, "Roofs", "Roof");
        _broker.FailOnKey = OntologyEventKeys.Ontology(roofs);
        _broker.AbortError = new KafkaException(new Error(ErrorCode.Local_TimedOut, "Simulated abort timeout."));

        await Should.ThrowAsync<InvalidOperationException>(() => PublishAsync(services));

        _broker.Calls.ShouldBe(["begin", "produce", "abort", "reset"]);
        (await PublishedAsync()).Keys.ShouldNotContain(roofs);

        (_broker.FailOnKey, _broker.AbortError) = (null, null);
        _broker.Calls.Clear();
        await PublishAsync(services);

        _broker.Calls.ShouldBe(["init", "ensure", "read", "begin", "produce", "commit"]);
        _broker.Messages.Count(m => m.Key == OntologyEventKeys.Ontology(roofs)).ShouldBe(1);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    private static KafkaRetriableException Retriable() => new(new Error(ErrorCode.RequestTimedOut, "Simulated timeout."));

    [Fact]
    public async Task TopicCheck_InitializesTheProducerBeforeReadingTheTopic()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        // A transaction a crashed instance left open: initializing aborts it.
        _broker.LeaveOpenTransaction("crashed", Encoding.UTF8.GetBytes("{}"));

        await PublishAsync(services);

        _broker.Calls.IndexOf("init").ShouldBeLessThan(_broker.Calls.IndexOf("ensure"));
        _broker.Messages.Single().Headers["ce_type"].ShouldBe(OntologyEventTypes.OntologyUpserted);
        (await PositionAsync()).NextOffset.ShouldBe(_broker.HighWatermark);
    }

    [Fact]
    public async Task AnotherPublicationHoldsTheLock_SkipsWithoutSending()
    {
        await using var services = await CreateServicesAsync();
        await CreateAsync(services, "Walls", "Wall");
        await using var other = services.CreateAsyncScope();
        await using (var held = await other.ServiceProvider.GetRequiredService<IOntologyPublicationRepository>().TryLockPublishingAsync(Ct))
        {
            held.ShouldNotBeNull();

            (await PublishAsync(services)).ShouldBeFalse();
            _broker.Messages.ShouldBeEmpty();
        }

        (await PublishAsync(services)).ShouldBeTrue();
        _broker.Messages.Count.ShouldBe(1);
    }

    [Fact]
    public void Fold_KeepsTheLastMessagePerKeyAndSeparatesOtherKeys()
    {
        var fold = new TopicFold();
        var (walls, slabs, roofs) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var current = new Dictionary<string, string> { [OntologyEventHeaders.Type] = OntologyEventTypes.OntologyUpserted };

        foreach (var message in new[]
        {
            new TopicMessage(0, walls.ToString(), current, [1]),
            new TopicMessage(1, walls.ToString(), current, [2]),
            new TopicMessage(2, slabs.ToString(), current, [3]),
            new TopicMessage(3, slabs.ToString(), current, null),
            new TopicMessage(4, roofs.ToString(), new Dictionary<string, string> { ["event_type"] = "OntologyUpserted" }, [4]),
            new TopicMessage(5, "run-1", new Dictionary<string, string>(), [5]),
            new TopicMessage(6, walls.ToString().ToUpperInvariant(), current, [6]),
            new TopicMessage(7, "gone", current, null),
            new TopicMessage(8, null, current, [7]),
        })
            fold.Add(message);

        var (ontologies, foreign) = fold.Complete();
        ontologies.ShouldBe(new Dictionary<Guid, string>
        {
            [walls] = Convert.ToHexStringLower(SHA256.HashData([2])),
            [roofs] = TopicFold.Unsettled,
        }, ignoreOrder: true);
        foreign.ShouldBe(new[] { "run-1", walls.ToString().ToUpperInvariant() }.Order(StringComparer.Ordinal));
    }

    /// <summary>The ids in the order a batch sends them.</summary>
    private static List<Guid> Ordered(params Guid[] ids) => [.. ids.Order()];

    private Task<ServiceProvider> CreateServicesAsync() => _fixture.CreateServicesAsync(_storage, Configure);

    /// <summary>The services of a new instance on the same database, storage and topic.</summary>
    private Task<ServiceProvider> RestartAsync()
    {
        _broker.NewProducer();
        return _fixture.CreateServicesAsync(_storage, Configure, keepData: true);
    }

    private void Configure(IServiceCollection s)
    {
        s.AddSingleton<IKafkaProducer>(_broker);
        s.AddSingleton<ITopicAdmin>(_broker);
        s.AddSingleton<ITopicReader>(_broker);
        s.AddSingleton(Microsoft.Extensions.Options.Options.Create(new KeycloakOptions()));
        s.AddSingleton(TimeProvider.System);
        s.AddScoped<OntologiesPublisher>();
    }

    private static async Task<bool> PublishAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OntologiesPublisher>().PublishAsync(Ct);
    }

    private async Task<TopicPosition> PositionAsync()
    {
        await using var read = _fixture.CreateContext();
        return await read.TopicPositions.SingleAsync(Ct);
    }

    private async Task<Dictionary<Guid, OntologyPublication>> PublicationsAsync()
    {
        await using var read = _fixture.CreateContext();
        return await read.OntologyPublications.AsNoTracking().ToDictionaryAsync(p => p.OntologyId, Ct);
    }

    private async Task<Dictionary<Guid, string>> PublishedAsync() =>
        (await PublicationsAsync()).ToDictionary(p => p.Key, p => p.Value.Hash);

    private async Task<Ontology> OntologyAsync(Guid id)
    {
        await using var read = _fixture.CreateContext();
        return await read.Ontologies.AsNoTracking().SingleAsync(o => o.Id == id, Ct);
    }

    private async Task BackUpAsync()
    {
        _storage.BackUp();
        await SqlAsync(t => $"DROP TABLE IF EXISTS backup_{t}; CREATE TABLE backup_{t} AS SELECT * FROM {t};");
    }

    private async Task RestoreAsync()
    {
        _storage.Restore();
        await SqlAsync(t => $"DELETE FROM {t}; INSERT INTO {t} SELECT * FROM backup_{t};");
    }

    private async Task SqlAsync(Func<string, string> sql)
    {
        await using var db = _fixture.CreateContext();
        foreach (var table in new[] { "ontology", "ontology_publication", "topic_position" })
            await db.Database.ExecuteSqlRawAsync(sql(table), Ct);
    }

    /// <summary>A record of the topic: a message of a transaction, or a commit or abort marker.</summary>
    private sealed record Record(long Offset, string? Key, Dictionary<string, string> Headers, byte[]? Value, int Transaction, bool Marker);

    /// <summary>
    /// A topic with one partition in memory with transactions as Kafka has them: messages become
    /// visible to readers when their transaction commits, and every commit or abort takes an offset.
    /// Also the producer, admin client and reader for it.
    /// </summary>
    private sealed class FakeBroker : IKafkaProducer, ITopicAdmin, ITopicReader
    {
        private readonly List<Record> _log = [];
        private readonly HashSet<int> _committed = [];
        private int _topics = 1;
        private int _transaction;
        private bool _open;
        private bool _initialized;

        public string TopicId => $"topic-{_topics}";

        public long HighWatermark => _log.Count;

        /// <summary>The committed messages, in order.</summary>
        public List<Record> Messages => _log.Where(r => !r.Marker && _committed.Contains(r.Transaction)).ToList();

        public int Transactions => _committed.Count;

        public int Aborted { get; private set; }

        /// <summary>A send for this key fails.</summary>
        public string? FailOnKey { get; set; }

        /// <summary>Errors the next commits throw, one each, without committing.</summary>
        public Queue<Exception> CommitErrors { get; } = new();

        /// <summary>The commit succeeds, but the call throws this, once.</summary>
        public Exception? ErrorAfterCommit { get; set; }

        /// <summary>An abort throws this and leaves the transaction open.</summary>
        public Exception? AbortError { get; set; }

        /// <summary>The calls in order: init, begin, produce, commit, abort, reset, ensure, read.</summary>
        public List<string> Calls { get; } = [];

        /// <summary>A new instance of the service: its producer is not initialized yet.</summary>
        public void NewProducer() => _initialized = false;

        public void Recreate()
        {
            _topics++;
            _log.Clear();
        }

        public void AppendCommitted(string key, Dictionary<string, string> headers, byte[]? value)
        {
            _transaction++;
            _log.Add(new Record(_log.Count, key, headers, value, _transaction, false));
            _committed.Add(_transaction);
        }

        public void LeaveOpenTransaction(string key, byte[] value)
        {
            _transaction++;
            _open = true;
            _log.Add(new Record(_log.Count, key, new() { [OntologyEventHeaders.Type] = OntologyEventTypes.OntologyUpserted }, value, _transaction, false));
        }

        public void Initialize()
        {
            if (_initialized)
                return;
            Calls.Add("init");
            _initialized = true;
            if (_open)
                Marker(commit: false);
        }

        public void BeginTransaction()
        {
            Initialize();
            Calls.Add("begin");
            _open.ShouldBeFalse();
            _transaction++;
            _open = true;
        }

        public Task<long> ProduceAsync(string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default)
        {
            Calls.Add("produce");
            topic.ShouldBe(OntologyTopics.Ontologies);
            _open.ShouldBeTrue();
            if (key == FailOnKey)
                return Task.FromException<long>(new InvalidOperationException("Simulated broker failure."));
            _log.Add(new Record(_log.Count, key, headers.ToDictionary(), value, _transaction, false));
            return Task.FromResult(_log.Count - 1L);
        }

        public void CommitTransaction()
        {
            Calls.Add("commit");
            _open.ShouldBeTrue();
            if (CommitErrors.TryDequeue(out var error))
                throw error;
            Marker(commit: true);
            if (ErrorAfterCommit is { } after)
            {
                ErrorAfterCommit = null;
                throw after;
            }
        }

        public void AbortTransaction()
        {
            Calls.Add("abort");
            if (AbortError is not null)
                throw AbortError;
            if (_open)
                Marker(commit: false);
        }

        /// <summary>A new producer: the next init aborts a transaction left open.</summary>
        public void Reset()
        {
            Calls.Add("reset");
            _initialized = false;
        }

        private void Marker(bool commit)
        {
            _log.Add(new Record(_log.Count, null, [], null, _transaction, true));
            if (commit)
                _committed.Add(_transaction);
            else
                Aborted++;
            _open = false;
        }

        public Task<TopicState> EnsureTopicAsync(string topic, CancellationToken ct = default)
        {
            Calls.Add("ensure");
            return Task.FromResult(new TopicState(TopicId, HighWatermark));
        }

        public Task ReadAsync(string topic, long highWatermark, Action<TopicMessage> onMessage, CancellationToken ct = default)
        {
            Calls.Add("read");
            foreach (var record in Messages)
                onMessage(new TopicMessage(record.Offset, record.Key, record.Headers, record.Value));
            return Task.CompletedTask;
        }
    }
}
