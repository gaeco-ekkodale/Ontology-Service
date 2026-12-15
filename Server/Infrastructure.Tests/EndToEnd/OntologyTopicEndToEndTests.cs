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
using Shouldly;
using static Gaeco.Ontology.Infrastructure.Tests.TestOntologies;

namespace Gaeco.Ontology.Infrastructure.Tests.EndToEnd;

/// <summary>The publication and the projection package against a real broker.</summary>
public sealed class OntologyTopicEndToEndTests(KafkaPostgresFixture fixture) : IClassFixture<KafkaPostgresFixture>
{
    [Fact]
    public async Task FirstPublish_CreatesTheCompactedTopicAndTheConsumerGetsEveryOntology()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        await CreateAsync(world.Services, "Walls", "Wall");
        await CreateAsync(world.Services, "Slabs", "Slab");
        await world.StartConsumerAsync();

        await world.PublishAsync();

        await world.WaitUntilConvergedAsync();
        var (partitions, configs) = await world.DescribeTopicAsync();
        partitions.ShouldBe(1);
        (configs["cleanup.policy"], configs["delete.retention.ms"], configs["segment.ms"], configs["max.compaction.lag.ms"])
            .ShouldBe(("compact", "604800000", "3600000", "3600000"));
        var messages = await world.ReadTopicAsync();
        messages.Count.ShouldBe(2);
        messages.ShouldAllBe(m => m.Headers["ce_specversion"] == "1.0" && m.Headers["ce_type"] == OntologyEventTypes.OntologyUpserted
            && m.Headers["ce_source"] == "core-ontology" && m.Headers["content-type"] == "application/json");
    }

    [Fact]
    public async Task Publish_RecordsTheEndItsCommitLeaves()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        await CreateAsync(world.Services, "Walls", "Wall");
        await CreateAsync(world.Services, "Slabs", "Slab");

        await world.PublishAsync();

        // Two messages and the commit marker, recorded without asking the broker.
        (await world.RecordedEndAsync()).ShouldBe(3);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (await world.EndAsync() < 3 && DateTime.UtcNow < until)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        (await world.EndAsync()).ShouldBe(3);
    }

    [Fact]
    public async Task PublicationsRightAfterEachOther_ReadNothingBack()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        var walls = await CreateAsync(world.Services, "Walls", "Wall");
        await world.PublishAsync();

        // Each cycle right after the commit of the one before, maybe before the broker wrote its marker.
        await ReplaceAsync(world.Services, walls, "Walls", "Wall", "Door");
        await world.PublishAsync();
        await CreateAsync(world.Services, "Slabs", "Slab");
        await world.PublishAsync();

        // Only the one at start.
        world.ReadBacks.ShouldBe(1);
        (await world.ReadTopicAsync()).Count.ShouldBe(3);
        (await world.RecordedEndAsync()).ShouldBe(6);
    }

    [Fact]
    public async Task Start_InitializesTheProducer_AbortingATransactionACrashedInstanceLeftOpen_WhileAnotherInstanceHoldsTheLock()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        await CreateAsync(world.Services, "Walls", "Wall");
        await world.PublishAsync();
        await world.StopProducerAsync();
        using var crashed = await world.LeaveOpenTransactionAsync("crashed");
        world.StartProducer();
        // read_committed readers stop before the open transaction.
        (await world.EndAsync(readCommitted: true)).ShouldBeLessThan(await world.EndAsync());

        // No cycle runs while another instance publishes.
        await using var publishingLock = await world.HoldPublishingLockAsync();
        await world.Publication.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            // The broker itself would abort it only after the transaction timeout (15 minutes).
            var until = DateTime.UtcNow.AddSeconds(20);
            while (await world.EndAsync(readCommitted: true) < await world.EndAsync() && DateTime.UtcNow < until)
                await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        finally
        {
            await world.Publication.StopAsync(CancellationToken.None);
        }
        (await world.EndAsync(readCommitted: true)).ShouldBe(await world.EndAsync());
        (await world.ReadTopicAsync()).Select(m => m.Key).ShouldNotContain("crashed");
        world.ReadBacks.ShouldBe(0);
    }

    [Fact]
    public async Task DriftedTopicSettings_AreSetBackAtStart()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        await world.PublishAsync();
        await world.SetTopicConfigAsync("cleanup.policy", "delete");
        await world.SetTopicConfigAsync("segment.ms", "604800000");

        await world.StopProducerAsync();
        world.StartProducer();
        await world.PublishAsync();

        var (_, configs) = await world.DescribeTopicAsync();
        (configs["cleanup.policy"], configs["segment.ms"]).ShouldBe(("compact", "3600000"));
    }

    [Fact]
    public async Task Delete_TheTombstoneDeletesTheOntologyAtTheConsumer()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        var walls = await CreateAsync(world.Services, "Walls", "Wall");
        await CreateAsync(world.Services, "Slabs", "Slab");
        await world.StartConsumerAsync();
        await world.PublishAsync();
        await world.WaitUntilConvergedAsync();

        await DeleteAsync(world.Services, walls);
        await world.PublishAsync();

        await world.WaitUntilConvergedAsync();
        var tombstone = (await world.ReadTopicAsync())[^1];
        (tombstone.Key, tombstone.Value, tombstone.Headers["ce_type"]).ShouldBe((OntologyEventKeys.Ontology(walls), null, OntologyEventTypes.OntologyDeleted));
        tombstone.Headers.ShouldNotContainKey("content-type");
    }

    [Fact]
    public async Task FailedPublication_TheAbortedTransactionStaysInvisibleAndTheNextCycleSendsIt()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        var walls = await CreateAsync(world.Services, "Walls", "Wall");
        var slabs = await CreateAsync(world.Services, "Slabs", "Slab");
        await world.StartConsumerAsync();
        world.Producer.FailAfterSending = OntologyEventKeys.Ontology(new[] { walls, slabs }.Max());

        await Should.ThrowAsync<InvalidOperationException>(world.PublishAsync);

        (await world.ReadTopicAsync()).ShouldBeEmpty();
        world.Producer.FailAfterSending = null;
        await world.PublishAsync();
        await world.WaitUntilConvergedAsync();
        (await world.ReadTopicAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task TopicRecreatedWhileRunning_IsFoundAtTheNextSendAndTheConsumerRebuilds()
    {
        await using var world = await OntologyTopicWorld.CreateAsync(fixture);
        var walls = await CreateAsync(world.Services, "Walls", "Wall");
        await CreateAsync(world.Services, "Slabs", "Slab");
        await world.StartConsumerAsync();
        await world.PublishAsync();
        await world.WaitUntilConvergedAsync();
        await world.StopConsumerAsync();

        await world.RecreateTopicAsync();
        await DeleteAsync(world.Services, walls);
        await CreateAsync(world.Services, "Roofs", "Roof");
        await world.PublishAsync();
        await world.StartConsumerAsync();

        await world.WaitUntilConvergedAsync();
        world.ReadBacks.ShouldBeGreaterThan(1);
        (await world.ReadTopicAsync()).Count.ShouldBe(2);
    }
}
