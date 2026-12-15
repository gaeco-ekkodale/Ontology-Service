// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Gaeco.Ontology.Projection.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Gaeco.Ontology.Projection.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Gaeco.Ontology.Contracts;
using static Gaeco.Ontology.Projection.Tests.TestEvents;

namespace Gaeco.Ontology.Projection.Tests;

/// <summary>The wire format of Gaeco.Ontology.Contracts, and the schema and settings of the projection.</summary>
public sealed class OntologyContractTests
{
    private static readonly string Id1 = O1.ToString();
    private static readonly string Id2 = O2.ToString();

    [Fact]
    public void Serialize_Upserted_WritesPascalCaseWithoutNullsAndPropertyUri()
    {
        var upserted = new OntologyUpserted
        {
            OntologyId = Guid.Parse("8F0C2C55-1B2A-4C3D-9E8F-0A1B2C3D4E5F"),
            Name = "Gebäude \"A\"",
            Classes = [new OntologyClassContent { Uri = "x:A" }, new OntologyClassContent { Uri = "x:B", Label = "B", SubClassOf = ["x:A"] }],
            Predicates = [],
            Relations = [new OntologyRelationContent { Subjects = ["x:A"], PredicateUri = "x:p", Objects = ["x:B"] }],
        };

        Assert.Equal(
            """{"OntologyId":"8f0c2c55-1b2a-4c3d-9e8f-0a1b2c3d4e5f","Name":"Gebäude \"A\"","Classes":[{"Uri":"x:A"},{"Uri":"x:B","Label":"B","SubClassOf":["x:A"]}],"Predicates":[],"Relations":[{"Subjects":["x:A"],"PropertyUri":"x:p","Objects":["x:B"]}]}""",
            OntologyEventJson.Serialize(upserted));
    }

    [Fact]
    public void Read_Tombstone_IsADeleteWithTheIdOfTheKey()
    {
        Assert.Equal(Delete(O1), OntologyEventJson.Read(Id1, OntologyEventTypes.OntologyDeleted, null));
        // Readers do not depend on the headers of a tombstone.
        Assert.Equal(Delete(O1), OntologyEventJson.Read(Id1, null, null));
    }

    [Fact]
    public void Read_Upsert_CaseInsensitiveAndIdFromTheKeyWhenAbsent()
    {
        var read = Assert.IsType<OntologyUpserted>(OntologyEventJson.Read(Id1, OntologyEventTypes.OntologyUpserted,
            Encoding.UTF8.GetBytes("""{"ontologyid":"11111111-1111-1111-1111-111111111111","NAME":"N","Newer":1,"Relations":[{"propertyUri":"x:p"}]}""")));
        Assert.Equal((O1, "N", "x:p"), (read.OntologyId, read.Name, read.Relations![0].PredicateUri));

        Assert.Equal(O1, OntologyEventJson.Read(Id1, OntologyEventTypes.OntologyUpserted, """{"Name":"N"}"""u8.ToArray())!.OntologyId);
        // Another spelling of the same GUID is the same ontology.
        Assert.Equal(O1, OntologyEventJson.Read(Id1.ToUpperInvariant(), OntologyEventTypes.OntologyUpserted, Encoding.UTF8.GetBytes(OntologyEventJson.Serialize(Brick(O1))))!.OntologyId);
    }

    [Fact]
    public void Read_UnknownType_IsNull_MalformedThrows()
    {
        Assert.Null(OntologyEventJson.Read(Id1, "OntologyRenamed", "{}"u8.ToArray()));
        Assert.Null(OntologyEventJson.Read(Id1, null, "{}"u8.ToArray()));
        Assert.Throws<FormatException>(() => OntologyEventJson.Read(null, OntologyEventTypes.OntologyUpserted, "{}"u8.ToArray()));
        Assert.Throws<FormatException>(() => OntologyEventJson.Read(null, null, null));
        Assert.Throws<FormatException>(() => OntologyEventJson.Read(Id2, OntologyEventTypes.OntologyUpserted,
            Encoding.UTF8.GetBytes(OntologyEventJson.Serialize(Brick(O1)))));
        Assert.ThrowsAny<JsonException>(() => OntologyEventJson.Read(Id1, OntologyEventTypes.OntologyUpserted, "not json"u8.ToArray()));
        Assert.ThrowsAny<JsonException>(() => OntologyEventJson.Read(Id1, OntologyEventTypes.OntologyUpserted, "null"u8.ToArray()));
        Assert.ThrowsAny<JsonException>(() => OntologyEventJson.Read(Id1, OntologyEventTypes.OntologyUpserted, """{"OntologyId":"ontology-1"}"""u8.ToArray()));
    }

    [Theory]
    [InlineData("ontology-1")]
    [InlineData(" ")]
    public void Read_UpsertWithAKeyThatIsNoOntologyKey_Throws(string key)
    {
        var ex = Assert.Throws<FormatException>(() => OntologyEventJson.Read(key, OntologyEventTypes.OntologyUpserted, """{"Name":"N"}"""u8.ToArray()));
        Assert.Contains("no ontology key", ex.Message, StringComparison.Ordinal);
        Assert.False(OntologyEventKeys.TryParseOntology(key, out _));
    }

    [Theory]
    [InlineData("OntologyRenamed", "{}")]
    [InlineData(OntologyEventTypes.OntologyDeleted, null)]
    [InlineData(null, null)]
    public void Read_TheTypeComesBeforeTheKey_UnknownTypeOrTombstoneKeyOfANewerVersionIsNull(string? eventType, string? body)
    {
        // A newer contract version may bring a new type with a key of a new shape: skipped, not an error.
        var value = body is null ? null : Encoding.UTF8.GetBytes(body);
        Assert.Null(OntologyEventJson.Read("ontology/o-1", eventType, value));
    }

    [Fact]
    public void Options_AreReadOnly()
    {
        Assert.True(OntologyEventJson.Options.IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => OntologyEventJson.Options.WriteIndented = true);
    }

    [Fact]
    public void Contract_TopicConfigsKeyAndEventTypes()
    {
        Assert.Equal("ekkodale.gaeco.core-ontology.public.ontologies", OntologyTopics.Ontologies);
        Assert.Equal(1, OntologyTopics.Partitions);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["cleanup.policy"] = "compact",
                ["delete.retention.ms"] = "604800000",
                ["segment.ms"] = "3600000",
                ["max.compaction.lag.ms"] = "3600000",
            },
            OntologyTopics.Configs);
        Assert.IsType<System.Collections.ObjectModel.ReadOnlyDictionary<string, string>>(OntologyTopics.Configs);
        Assert.Equal("8f0c2c55-1b2a-4c3d-9e8f-0a1b2c3d4e5f", OntologyEventKeys.Ontology(Guid.Parse("8F0C2C55-1B2A-4C3D-9E8F-0A1B2C3D4E5F")));
        Assert.Equal(Id1, Brick(O1).ToKey());
        Assert.Equal(Id1, Delete(O1).ToKey());
        Assert.Equal(OntologyTopics.Ontologies, Delete(O1).Topic);
        Assert.True(OntologyEventKeys.TryParseOntology(Id1, out var parsed));
        Assert.Equal(O1, parsed);
        // Each part is decoded, so an encoded key reads the same.
        Assert.True(OntologyEventKeys.TryParseOntology(Id1.Replace("-", "%2D", StringComparison.Ordinal), out parsed));
        Assert.Equal(O1, parsed);
        Assert.False(OntologyEventKeys.TryParseOntology(null, out _));
        Assert.Equal("a%2Fb%C3%BC-_.~", OntologyEventKeys.EncodePart("a/bü-_.~"));
        Assert.Equal("a/bü-_.~", OntologyEventKeys.DecodePart("a%2Fb%C3%BC-_.~"));
        Assert.True(OntologyEventTypes.IsKnown(OntologyEventTypes.OntologyUpserted));
        Assert.True(OntologyEventTypes.IsKnown(OntologyEventTypes.OntologyDeleted));
        Assert.False(OntologyEventTypes.IsKnown("RunCompleted"));
        Assert.False(OntologyEventTypes.IsKnown(null));
    }

    [Fact]
    public void Headers_CloudEventsBinaryMode_ContentTypeOnlyWithAValue()
    {
        var time = new DateTimeOffset(2026, 11, 10, 10, 30, 0, 123, TimeSpan.FromHours(1));

        var upsert = OntologyEventHeaders.Create(OntologyEventTypes.OntologyUpserted, "core-ontology", time).ToDictionary();
        var tombstone = OntologyEventHeaders.Create(OntologyEventTypes.OntologyDeleted, "core-ontology", time, tombstone: true).ToDictionary();

        Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time", "content-type"], upsert.Keys);
        Assert.Equal("1.0", upsert["ce_specversion"]);
        Assert.Equal("OntologyUpserted", upsert["ce_type"]);
        Assert.True(Guid.TryParseExact(upsert["ce_id"], "D", out _));
        Assert.Equal("core-ontology", upsert["ce_source"]);
        Assert.Equal("2026-11-10T09:30:00.123Z", upsert["ce_time"]);
        Assert.Equal(time, DateTimeOffset.Parse(upsert["ce_time"], CultureInfo.InvariantCulture));
        Assert.Equal("application/json", upsert["content-type"]);
        Assert.Equal(["ce_specversion", "ce_type", "ce_id", "ce_source", "ce_time"], tombstone.Keys);
        Assert.Equal("OntologyDeleted", tombstone["ce_type"]);
        Assert.NotEqual(upsert["ce_id"], tombstone["ce_id"]);
    }

    [Fact]
    public void ApplyOntologyProjection_MapsSnakeCaseTables_UuidIds_IrisInCollationC_NoForeignKeys()
    {
        using var db = new SchemaDbContext(new DbContextOptionsBuilder<SchemaDbContext>().UseNpgsql("Host=unused").Options);
        var model = db.GetService<IDesignTimeModel>().Model;

        var tables = model.GetEntityTypes().ToDictionary(e => e.ClrType, e => (e.GetSchema(), e.GetTableName()));
        Assert.Equal(7, tables.Count);
        Assert.Equal(("projection", "x_ontology"), tables[typeof(ProjectedOntology)]);
        Assert.Equal(("projection", "x_class"), tables[typeof(ProjectedOntologyClass)]);
        Assert.Equal(("projection", "x_subclass_of"), tables[typeof(ProjectedOntologySubClassOf)]);
        Assert.Equal(("projection", "x_predicate"), tables[typeof(ProjectedOntologyPredicate)]);
        Assert.Equal(("projection", "x_relation_class"), tables[typeof(ProjectedOntologyRelationClass)]);
        Assert.Equal(("projection", "x_ontology_rebuild"), tables[typeof(OntologyRebuildEntry)]);
        Assert.Equal(("projection", "x_checkpoint"), tables[typeof(OntologyCheckpoint)]);
        Assert.All(model.GetEntityTypes(), e => Assert.Empty(e.GetForeignKeys()));
        Assert.All(model.GetEntityTypes(), e => Assert.All(e.GetProperties().Where(p => p.ClrType == typeof(Guid)), p => Assert.Equal("uuid", p.GetColumnType())));

        var ontology = model.FindEntityType(typeof(ProjectedOntology))!;
        Assert.Equal("PK_x_ontology", ontology.FindPrimaryKey()!.GetName());
        Assert.Equal(["content_hash", "generation", "name", "ontology_id", "updated_at"], ontology.GetProperties().Select(p => p.GetColumnName()).Order());
        Assert.True(ontology.FindProperty("ContentHash")!.IsShadowProperty());
        Assert.False(ontology.FindProperty("ContentHash")!.IsNullable);

        var classes = model.FindEntityType(typeof(ProjectedOntologyClass))!;
        Assert.Equal(["OntologyId", "Uri"], classes.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Equal(["label", "ontology_id", "uri"], classes.GetProperties().Select(p => p.GetColumnName()).Order());
        Assert.Equal("C", Column(classes, nameof(ProjectedOntologyClass.Uri)).GetCollation());
        Assert.Equal([["Uri"]], classes.GetIndexes().Select(i => i.Properties.Select(p => p.Name)));

        var subClassOf = model.FindEntityType(typeof(ProjectedOntologySubClassOf))!;
        Assert.Equal(["OntologyId", "ClassUri", "ParentUri"], subClassOf.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Equal(["C", "C"], new[] { "ClassUri", "ParentUri" }.Select(p => Column(subClassOf, p).GetCollation()));
        Assert.Equal([["ClassUri"]], subClassOf.GetIndexes().Select(i => i.Properties.Select(p => p.Name)));

        var predicate = model.FindEntityType(typeof(ProjectedOntologyPredicate))!;
        Assert.Equal(["OntologyId", "Uri"], predicate.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Equal("C", Column(predicate, nameof(ProjectedOntologyPredicate.Uri)).GetCollation());
        Assert.Empty(predicate.GetIndexes());

        var relationClass = model.FindEntityType(typeof(ProjectedOntologyRelationClass))!;
        Assert.Equal(["OntologyId", "PropertyUri", "Role", "ClassUri"], relationClass.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Equal(["class_uri", "ontology_id", "property_uri", "role"], relationClass.GetProperties().Select(p => p.GetColumnName()).Order());
        Assert.Equal(["C", "C"], new[] { "PropertyUri", "ClassUri" }.Select(p => Column(relationClass, p).GetCollation()));
        Assert.Equal([["ClassUri", "Role"]], relationClass.GetIndexes().Select(i => i.Properties.Select(p => p.Name)));

        var rebuild = model.FindEntityType(typeof(OntologyRebuildEntry))!;
        Assert.Equal(["content_hash", "ontology_id"], rebuild.GetProperties().Select(p => p.GetColumnName()).Order());

        var checkpoint = model.FindEntityType(typeof(OntologyCheckpoint))!;
        Assert.Equal(["Topic", "Partition"], checkpoint.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Equal("C", Column(checkpoint, nameof(OntologyCheckpoint.Topic)).GetCollation());
        Assert.Equal(
            ["consumer_group", "generation", "next_offset", "partition", "rebuilding", "topic", "topic_id", "updated_at"],
            checkpoint.GetProperties().Select(p => p.GetColumnName()).Order());
    }

    [Fact]
    public void TestProjector_OnlyWhereTheTestsAddIt()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddOntologyProjector<SampleDbContext>());

        services.AddOntologyProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = "broker:9092"; });
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IOntologyProjector));

        services.AddOntologyProjector<SampleDbContext>();
        Assert.Contains(services, d => d.ServiceType == typeof(IOntologyProjector));
    }

    [Fact]
    public void AddOntologyProjection_MissingOptionOrCalledTwice_Throws()
    {
        var services = new ServiceCollection();

        Assert.Contains(nameof(OntologyProjectionOptions.ConsumerGroup), Assert.Throws<ArgumentException>(
            () => services.AddOntologyProjection<SampleDbContext>(o => o.BootstrapServers = "broker:9092")).Message);
        Assert.Contains(nameof(OntologyProjectionOptions.BootstrapServers), Assert.Throws<ArgumentException>(
            () => services.AddOntologyProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = " "; })).Message);

        services.AddOntologyProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = "broker:9092"; });
        Assert.Throws<InvalidOperationException>(() =>
            services.AddOntologyProjection<SampleDbContext>(o => { o.ConsumerGroup = "group"; o.BootstrapServers = "broker:9092"; }));
    }

    [Fact]
    public void ConsumerConfig_FollowsTheRuleSet_WhateverTheServiceConfigures()
    {
        var config = Internal.OntologyProjectionConsumer<SampleDbContext>.CreateConsumerConfig(new OntologyProjectionOptions
        {
            ConsumerGroup = "app-test.ontology",
            BootstrapServers = "broker:9092",
            ConfigureKafka = c =>
            {
                c.Set("sasl.mechanism", "OAUTHBEARER");
                c.Set("queued.max.messages.kbytes", "1");
                // The reading rules, which the service cannot change.
                c.Set("bootstrap.servers", "other:9092");
                c.Set("group.id", "other");
                c.Set("client.id", "other");
                c.Set("isolation.level", "read_uncommitted");
                c.Set("auto.offset.reset", "earliest");
                c.Set("enable.auto.offset.store", "true");
                c.Set("enable.auto.commit", "false");
                c.Set("enable.partition.eof", "false");
                c.Set("fetch.queue.backoff.ms", "1000");
                c.Set("fetch.wait.max.ms", "30000");
            },
        });

        Assert.Equal("broker:9092", config.BootstrapServers);
        Assert.Equal(("app-test.ontology", "app-test.ontology"), (config.GroupId, config.ClientId));
        Assert.Equal(Confluent.Kafka.IsolationLevel.ReadCommitted, config.IsolationLevel);
        Assert.Equal(Confluent.Kafka.AutoOffsetReset.Error, config.AutoOffsetReset);
        Assert.False(config.EnableAutoOffsetStore);
        Assert.True(config.EnableAutoCommit);
        Assert.True(config.EnablePartitionEof);
        Assert.Equal(0, config.FetchQueueBackoffMs);
        Assert.Equal(5000, config.FetchWaitMaxMs);
        // The login and the fetch sizes are the service's.
        Assert.Equal("OAUTHBEARER", config.Get("sasl.mechanism"));
        Assert.Equal(1, config.QueuedMaxMessagesKbytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("_")]
    [InlineData("ontology")]
    [InlineData("Ontology_")]
    [InlineData("onto-logy_")]
    [InlineData("ontology _")]
    public void ApplyOntologyProjection_InvalidTablePrefix_Throws(string? tablePrefix)
    {
        var error = Assert.ThrowsAny<ArgumentException>(() => new ModelBuilder().ApplyOntologyProjection(tablePrefix!));

        Assert.Equal("tablePrefix", error.ParamName);
    }

    private static IProperty Column(IEntityType entity, string property) => entity.FindProperty(property)!;

    private sealed class SchemaDbContext(DbContextOptions<SchemaDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyOntologyProjection("x_", "projection");
    }
}
