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
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Gaeco.Ontology.Projection.Internal;
using Gaeco.Ontology.Projection.Testing;
using Gaeco.Ontology.Projection.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;
using Xunit;
using Gaeco.Ontology.Contracts;

[assembly: AssemblyFixture(typeof(Containers))]

namespace Gaeco.Ontology.Projection.Tests;

/// <summary>One PostgreSQL and one Kafka container for all tests; each test uses a database of its own.</summary>
public sealed class Containers : IAsyncLifetime
{
    public KafkaContainer? Kafka { get; private set; }

    public PostgreSqlContainer? Postgres { get; private set; }

    /// <summary>Why the tests are skipped, or null.</summary>
    public string? SkipReason { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            // The platform runs apache/kafka 4.3, whose listeners Testcontainers 4.15 cannot configure;
            // transactions and compaction work the same. Memory is capped: other test runs share the host.
            Kafka = new KafkaBuilder("apache/kafka:3.7.2")
                .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms256m")
                .WithCreateParameterModifier(p => (p.HostConfig ??= new()).Memory = 1024L * 1024 * 1024)
                .Build();
            Postgres = new PostgreSqlBuilder("postgres:18")
                .WithCreateParameterModifier(p => (p.HostConfig ??= new()).Memory = 512L * 1024 * 1024)
                .Build();
            await Task.WhenAll(Kafka.StartAsync(), Postgres.StartAsync());
        }
        catch (DockerUnavailableException ex)
        {
            SkipReason = $"Docker is not available: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Kafka is not null)
            await Kafka.DisposeAsync();
        if (Postgres is not null)
            await Postgres.DisposeAsync();
    }

    public void SkipWithoutDocker()
    {
        if (SkipReason is not null)
            Assert.Skip(SkipReason);
    }

    /// <summary>The connection string of a new database, created on first use.</summary>
    /// <remarks>
    /// Every database has a pool of its own. Idle connections close after two seconds, so the pools of
    /// finished tests do not use up the connections of the shared server.
    /// </remarks>
    public string NewDatabase() =>
        $"{Postgres!.GetConnectionString()};Database=projection_{Guid.NewGuid():N};Connection Idle Lifetime=2;Connection Pruning Interval=1";
}

/// <summary>A projection on its own PostgreSQL database, without Kafka.</summary>
internal sealed class DbProjection : IAsyncDisposable
{
    public const string ConsumerGroup = "test-group";

    private DbProjection(string connectionString, QueryTrackingBehavior tracking, bool retryOnFailure)
    {
        ConnectionString = connectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Log);
        services.AddDbContext<SampleDbContext>(o => o
            .UseNpgsql(connectionString, n =>
            {
                if (retryOnFailure)
                    n.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(10), null);
            })
            .UseQueryTrackingBehavior(tracking));
        services.AddOntologyProjection<SampleDbContext>(o =>
        {
            o.ConsumerGroup = ConsumerGroup;
            o.BootstrapServers = "localhost:9092";
        });
        services.AddOntologyProjectionHandler<RecordingHandler>();
        services.AddOntologyProjector<SampleDbContext>();
        Services = services.BuildServiceProvider(validateScopes: true);
    }

    public string ConnectionString { get; }

    public ServiceProvider Services { get; }

    public HandlerLog Log { get; } = new();

    /// <param name="containers">The containers.</param>
    /// <param name="tracking">The query tracking default of the service's DbContext.</param>
    /// <param name="retryOnFailure">Whether the service's DbContext uses <c>EnableRetryOnFailure</c>.</param>
    public static async Task<DbProjection> CreateAsync(
        Containers containers, QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll, bool retryOnFailure = false)
    {
        containers.SkipWithoutDocker();
        var projection = new DbProjection(containers.NewDatabase(), tracking, retryOnFailure);
        await using var scope = projection.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        return projection;
    }

    /// <summary>Applies events one by one through the test API, each in its own scope.</summary>
    public async Task ApplyAsync(params OntologyEvent[] events)
    {
        foreach (var ontologyEvent in events)
        {
            await using var scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Testing.IOntologyProjector>().ApplyAsync(ontologyEvent, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Runs <paramref name="work"/> with the internal projector in a scope of its own.</summary>
    public async Task<T> ProjectorAsync<T>(Func<OntologyProjector<SampleDbContext>, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<OntologyProjector<SampleDbContext>>());
    }

    public Task ProjectorAsync(Func<OntologyProjector<SampleDbContext>, Task> work) =>
        ProjectorAsync(async p =>
        {
            await work(p);
            return true;
        });

    public async Task<T> DbAsync<T>(Func<SampleDbContext, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<SampleDbContext>());
    }

    public async Task<T> CatalogAsync<T>(Func<IOntologyCatalog, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<IOntologyCatalog>());
    }

    public Task<List<T>> RowsAsync<T>() where T : class =>
        DbAsync(db => db.Set<T>().AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));

    public ValueTask DisposeAsync() => Services.DisposeAsync();
}

public class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    /// <summary>The service's own data, written by <see cref="RecordingHandler"/> inside the projection transaction.</summary>
    public DbSet<HandledEvent> HandledEvents => Set<HandledEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<HandledEvent>(e =>
        {
            e.ToTable("handled_event");
            e.HasKey(h => h.Id);
        });
        modelBuilder.ApplyOntologyProjection("ontology_");
    }
}

public class HandledEvent
{
    public int Id { get; set; }

    public string Hook { get; set; } = string.Empty;

    public Guid OntologyId { get; set; }
}

public sealed class HandlerLog
{
    private readonly Lock _lock = new();
    private readonly List<OntologyChanges> _batches = [];

    /// <summary>How many more handler calls throw, to simulate a failing reaction.</summary>
    public int FailuresLeft { get; set; }

    /// <summary>What a failing handler call throws.</summary>
    public Func<Exception> Failure { get; set; } = () => new InvalidOperationException("Simulated handler failure.");

    /// <summary>A handler call with a change for which this returns true throws.</summary>
    public Func<object, bool>? FailWhen { get; set; }

    /// <summary>Runs inside every handler call, in its transaction, with the handler's DbContext.</summary>
    public Func<SampleDbContext, OntologyChanges, Task>? OnCall { get; set; }

    /// <summary>The handler calls, one per batch that changed something.</summary>
    public List<OntologyChanges> Batches
    {
        get
        {
            lock (_lock)
                return [.. _batches];
        }
    }

    /// <summary>The topics of the caught-up calls.</summary>
    public ConcurrentQueue<string> CaughtUp { get; } = new();

    public void Add(OntologyChanges changes)
    {
        lock (_lock)
            _batches.Add(changes);
    }

    /// <summary>The changes of all calls, per call the upserts, then the deletes.</summary>
    public List<T> Of<T>() => Batches.SelectMany(Changes).OfType<T>().ToList();

    public void Clear()
    {
        lock (_lock)
            _batches.Clear();
    }

    public static IEnumerable<object> Changes(OntologyChanges changes) =>
        changes.UpsertedOntologies.Cast<object>().Concat(changes.DeletedOntologies);
}

public sealed class RecordingHandler(SampleDbContext db, HandlerLog log) : IOntologyProjectionHandler
{
    public async Task OnBatchAppliedAsync(OntologyChanges changes, CancellationToken cancellationToken)
    {
        foreach (var change in changes.UpsertedOntologies)
            db.HandledEvents.Add(new HandledEvent { Hook = "Upserted", OntologyId = change.OntologyId });
        foreach (var change in changes.DeletedOntologies)
            db.HandledEvents.Add(new HandledEvent { Hook = "Deleted", OntologyId = change.OntologyId });
        if (log.FailWhen is { } failWhen && HandlerLog.Changes(changes).Any(failWhen))
            throw log.Failure();
        if (log.FailuresLeft > 0)
        {
            log.FailuresLeft--;
            throw log.Failure();
        }
        if (log.OnCall is { } onCall)
            await onCall(db, changes);
        log.Add(changes);
    }

    public Task OnCaughtUpAsync(string topic, CancellationToken cancellationToken)
    {
        log.CaughtUp.Enqueue(topic);
        return Task.CompletedTask;
    }
}

/// <summary>Keeps every log message of Information and above.</summary>
public sealed class LogCapture : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(LogCapture owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                owner.Messages.Enqueue(formatter(state, exception));
        }
    }
}

/// <summary>Builders for ontology events, with a small Brick-like ontology.</summary>
internal static class TestEvents
{
    public static readonly Guid O1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid O2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid O3 = Guid.Parse("33333333-3333-3333-3333-333333333333");
    public static readonly Guid O4 = Guid.Parse("44444444-4444-4444-4444-444444444444");
    public static readonly Guid O5 = Guid.Parse("55555555-5555-5555-5555-555555555555");

    public const string Equipment = "brick:Equipment";
    public const string HvacEquipment = "brick:HVAC_Equipment";
    public const string Ahu = "brick:AHU";
    public const string Location = "brick:Location";
    public const string Room = "brick:Room";
    public const string Point = "brick:Point";
    public const string Sensor = "brick:Sensor";
    public const string TemperatureSensor = "brick:Temperature_Sensor";

    public const string Controls = "brick:controls";
    public const string Feeds = "brick:feeds";
    public const string HasPoint = "brick:hasPoint";
    public const string IsPointOf = "brick:isPointOf";
    public const string HasLocation = "brick:hasLocation";

    public static OntologyClassContent Class(string uri, string? label, params string[] subClassOf) =>
        new() { Uri = uri, Label = label, SubClassOf = subClassOf.Length == 0 ? null : subClassOf };

    public static OntologyPredicateContent Predicate(string uri, string? label) => new() { Uri = uri, Label = label };

    public static OntologyRelationContent Relation(string[] subjects, string predicateUri, string[] objects) =>
        new() { Subjects = subjects, PredicateUri = predicateUri, Objects = objects };

    public static OntologyUpserted Upsert(
        Guid ontologyId, string name, OntologyClassContent[]? classes = null,
        OntologyPredicateContent[]? predicates = null, OntologyRelationContent[]? relations = null) => new()
    {
        OntologyId = ontologyId,
        Name = name,
        Classes = classes,
        Predicates = predicates,
        Relations = relations,
    };

    /// <summary>A Brick-like ontology; <c>brick:controls</c> has no relations.</summary>
    public static OntologyUpserted Brick(Guid? ontologyId = null, string name = "Brick") => Upsert(ontologyId ?? O1, name,
        [
            Class(Equipment, "Equipment"),
            Class(HvacEquipment, "HVAC Equipment", Equipment),
            Class(Ahu, "AHU", HvacEquipment),
            Class(Location, "Location"),
            Class(Room, "Room", Location),
            Class(Point, "Point"),
            Class(Sensor, "Sensor", Point),
            Class(TemperatureSensor, "Temperature Sensor", Sensor),
        ],
        [
            Predicate(Controls, "controls"),
            Predicate(Feeds, "feeds"),
            Predicate(HasLocation, "has location"),
            Predicate(HasPoint, "has point"),
            Predicate(IsPointOf, "is point of"),
        ],
        [
            Relation([Equipment], Feeds, [Equipment, Location]),
            Relation([Equipment, Point], HasLocation, [Location]),
            Relation([Equipment, Location], HasPoint, [Point]),
            Relation([Point], IsPointOf, [Equipment, Location]),
        ]);

    public static OntologyDeleted Delete(Guid ontologyId) => new() { OntologyId = ontologyId };

    /// <summary>The decoded message of an event, as the reader passes it to the projector.</summary>
    public static OntologyMessage Message(OntologyEvent ontologyEvent) => OntologyMessage.From(ontologyEvent);

    /// <summary>Ontology ids that sort after the ids above.</summary>
    public static List<Guid> Ids(int count, int start = 0) =>
        Enumerable.Range(start, count).Select(i => Guid.Parse($"a0000000-0000-0000-0000-{i:D12}")).ToList();

    /// <summary>A value as the contract writes it.</summary>
    public static string Json<T>(T value) where T : class => JsonSerializer.Serialize(value, value.GetType(), OntologyEventJson.Options);
}
