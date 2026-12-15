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
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using Gaeco.Ontology.Contracts;
using Gaeco.Ontology.Projection;
using Gaeco.Ontology.Projection.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Gaeco.Ontology.Api.Messaging;
using Gaeco.Ontology.Api.Options;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Services.Publishing;
using Gaeco.Ontology.Domain.Repositories;
using Gaeco.Ontology.Infrastructure.Repositories;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;

namespace Gaeco.Ontology.Infrastructure.Tests.EndToEnd;

/// <summary>A broker and a PostgreSQL server in containers, shared by the end-to-end tests.</summary>
public sealed class KafkaPostgresFixture : IAsyncLifetime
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
}

/// <summary>
/// The OntologyService's publication and a consuming service with the projection package, against a
/// real broker and PostgreSQL.
/// </summary>
public sealed class OntologyTopicWorld : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private readonly KafkaPostgresFixture _fixture;
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private ServiceProvider? _producer;
    private IHost? _consumer;

    private OntologyTopicWorld(KafkaPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>The producer, with a failure to simulate.</summary>
    public FailingProducer Producer { get; private set; } = null!;

    /// <summary>The object storage of the producer.</summary>
    public InMemoryStorage Storage { get; } = new();

    /// <summary>The producer's services, for the operations of <see cref="TestOntologies"/>.</summary>
    public IServiceProvider Services => _producer!;

    private string BootstrapServers => _fixture.Kafka!.GetBootstrapAddress();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A world with an empty producer database and no ontology topic.</summary>
    public static async Task<OntologyTopicWorld> CreateAsync(KafkaPostgresFixture fixture)
    {
        if (fixture.SkipReason is not null)
            Assert.Skip(fixture.SkipReason);
        var world = new OntologyTopicWorld(fixture);
        await world.DeleteTopicAsync();
        world.StartProducer();

        await using (var scope = world._producer!.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<OntologyDbContext>().Database.MigrateAsync(Ct);
        await using (var db = world.ConsumerDb())
            await db.Database.EnsureCreatedAsync(Ct);
        return world;
    }

    /// <summary>Starts the producer's services, as a new instance of the service on the same database and storage.</summary>
    public void StartProducer()
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(new TestOutputLoggerProvider("producer")));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddDbContext<OntologyDbContext>(o => o.UseNpgsql(ConnectionString($"producer_{_suffix}")));
        services.AddScoped<IOntologyMetadataRepository, OntologyMetadataRepository>();
        services.AddScoped<IOntologyPublicationRepository, OntologyPublicationRepository>();
        services.AddSingleton<IOntologyStorageRepository>(Storage);
        services.AddSingleton<OntologyPublicationSignal>();
        services.AddSingleton<OntologyTopicCheck>();
        services.AddSingleton<OntologyPublicationProgress>();
        services.AddScoped<OntologyAppService>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new KafkaOptions { Address = BootstrapServers }));
        // No client id: the test broker has no login.
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new KeycloakOptions()));
        services.AddSingleton<KafkaProducer>();
        services.AddSingleton<FailingProducer>();
        services.AddSingleton<IKafkaProducer>(p => p.GetRequiredService<FailingProducer>());
        services.AddSingleton<ITopicAdmin, KafkaTopicAdmin>();
        services.AddSingleton<KafkaTopicReader>();
        services.AddSingleton<CountingTopicReader>();
        services.AddSingleton<ITopicReader>(p => p.GetRequiredService<CountingTopicReader>());
        services.AddScoped<OntologiesPublisher>();
        services.AddSingleton<OntologyPublicationHostedService>();
        _producer = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Producer = _producer.GetRequiredService<FailingProducer>();
    }

    /// <summary>How often the publication read the topic back since <see cref="StartProducer"/>.</summary>
    public int ReadBacks => _producer!.GetRequiredService<CountingTopicReader>().Count;

    /// <summary>The publication as the service runs it, not started.</summary>
    public OntologyPublicationHostedService Publication => _producer!.GetRequiredService<OntologyPublicationHostedService>();

    /// <summary>Takes the publishing lock, as another instance that is publishing holds it.</summary>
    /// <returns>Releases the lock when disposed.</returns>
    public async Task<IAsyncDisposable> HoldPublishingLockAsync()
    {
        var scope = _producer!.CreateAsyncScope();
        var publishingLock = await scope.ServiceProvider.GetRequiredService<IOntologyPublicationRepository>().TryLockPublishingAsync(Ct);
        Assert.NotNull(publishingLock);
        return new Releaser(publishingLock, scope);
    }

    private sealed class Releaser(IAsyncDisposable publishingLock, AsyncServiceScope scope) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await publishingLock.DisposeAsync();
            await scope.DisposeAsync();
        }
    }

    /// <summary>Stops the producer's services, as a crash would.</summary>
    public async Task StopProducerAsync()
    {
        await _producer!.DisposeAsync();
        _producer = null;
    }

    /// <summary>
    /// Writes a message in a transaction under the service's transactional id and leaves it open, as
    /// an instance that crashed while publishing does. The broker would abort it after 15 minutes.
    /// </summary>
    /// <returns>The producer of the crashed instance, to be disposed after the test.</returns>
    public async Task<IDisposable> LeaveOpenTransactionAsync(string key)
    {
        var producer = new ProducerBuilder<string, byte[]?>(new ProducerConfig
        {
            BootstrapServers = BootstrapServers,
            TransactionalId = KafkaOptions.TransactionalId(new KeycloakOptions()),
            TransactionTimeoutMs = 15 * 60 * 1000,
        }).Build();
        producer.InitTransactions(TimeSpan.FromSeconds(30));
        producer.BeginTransaction();
        await producer.ProduceAsync(OntologyTopics.Ontologies, new Message<string, byte[]?> { Key = key, Value = [] }, Ct);
        return producer;
    }

    /// <summary>The end of the topic the publication recorded.</summary>
    public async Task<long> RecordedEndAsync()
    {
        await using var scope = _producer!.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<OntologyDbContext>().TopicPositions.AsNoTracking().SingleAsync(Ct)).NextOffset;
    }

    /// <summary>The end of the topic: its high watermark, or for <c>read_committed</c> its last stable offset.</summary>
    public async Task<long> EndAsync(bool readCommitted = false)
    {
        using var admin = Admin();
        var listed = await admin.ListOffsetsAsync(
            [new TopicPartitionOffsetSpec { TopicPartition = new TopicPartition(OntologyTopics.Ontologies, 0), OffsetSpec = OffsetSpec.Latest() }],
            new ListOffsetsOptions { IsolationLevel = readCommitted ? IsolationLevel.ReadCommitted : IsolationLevel.ReadUncommitted });
        return listed.ResultInfos.Single().TopicPartitionOffsetError.Offset.Value;
    }

    /// <summary>One publication cycle.</summary>
    public async Task PublishAsync()
    {
        await using var scope = _producer!.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<OntologiesPublisher>().PublishAsync(Ct));
    }

    /// <summary>The stored ontologies as the consumer should have them: id and name.</summary>
    public async Task<List<(string OntologyId, string Name)>> ExpectedAsync()
    {
        await using var scope = _producer!.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<OntologyDbContext>().Ontologies.AsNoTracking().ToListAsync(Ct))
            .Select(o => (OntologyEventKeys.Ontology(o.Id), o.Name))
            .Order()
            .ToList();
    }

    // The consumer side.

    public async Task StartConsumerAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddProvider(new TestOutputLoggerProvider("consumer"));
        builder.Services.AddDbContext<ConsumerDbContext>(o => o.UseNpgsql(ConnectionString($"consumer_{_suffix}"), n => n.EnableRetryOnFailure()));
        builder.Services.AddOntologyProjection<ConsumerDbContext>(o =>
        {
            o.ConsumerGroup = $"app-consumer.{_suffix}";
            o.BootstrapServers = BootstrapServers;
        });
        _consumer = builder.Build();
        await _consumer.StartAsync(Ct);
    }

    public async Task StopConsumerAsync()
    {
        await _consumer!.StopAsync(Ct);
        _consumer.Dispose();
        _consumer = null;
    }

    public OntologyProjectionProgress Progress => _consumer!.Services.GetRequiredService<IOntologyProjectionProgress>().Current;

    public async Task<List<(string OntologyId, string Name)>> ProjectedAsync()
    {
        await using var db = ConsumerDb();
        return (await db.Set<ProjectedOntology>().AsNoTracking().ToListAsync(Ct)).Select(o => (o.OntologyId.ToString(), o.Name)).Order().ToList();
    }

    /// <summary>Waits until the consumer has caught up with the stored ontologies.</summary>
    public async Task WaitUntilConvergedAsync()
    {
        var expected = await ExpectedAsync();
        var until = DateTime.UtcNow + Timeout;
        while (!(Progress.CaughtUp && (await ProjectedAsync()).SequenceEqual(expected)))
        {
            if (DateTime.UtcNow > until)
                Assert.Fail($"Not converged: expected [{string.Join(", ", expected)}], projected [{string.Join(", ", await ProjectedAsync())}], {Progress}.");
            await Task.Delay(100, Ct);
        }
    }

    private ConsumerDbContext ConsumerDb() =>
        new(new DbContextOptionsBuilder<ConsumerDbContext>().UseNpgsql(ConnectionString($"consumer_{_suffix}")).Options);

    // The topic.

    /// <summary>The committed messages of the topic: key, headers and value.</summary>
    public Task<List<(string? Key, Dictionary<string, string> Headers, byte[]? Value)>> ReadTopicAsync() => Task.Run(() =>
    {
        using var consumer = new ConsumerBuilder<string?, byte[]?>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers,
            GroupId = "test-reader",
            IsolationLevel = IsolationLevel.ReadCommitted,
            EnablePartitionEof = true,
            EnableAutoCommit = false,
        }).Build();
        consumer.Assign(new TopicPartitionOffset(OntologyTopics.Ontologies, 0, Offset.Beginning));
        var messages = new List<(string?, Dictionary<string, string>, byte[]?)>();
        while (consumer.Consume(TimeSpan.FromSeconds(10)) is { IsPartitionEOF: false } result)
        {
            messages.Add((result.Message.Key,
                result.Message.Headers.ToDictionary(h => h.Key, h => Encoding.UTF8.GetString(h.GetValueBytes())),
                result.Message.Value));
        }
        return messages;
    });

    public async Task<(int Partitions, Dictionary<string, string> Configs)> DescribeTopicAsync()
    {
        using var admin = Admin();
        var topic = (await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([OntologyTopics.Ontologies]))).TopicDescriptions.Single();
        var configs = (await admin.DescribeConfigsAsync([new ConfigResource { Type = ResourceType.Topic, Name = OntologyTopics.Ontologies }])).Single();
        return (topic.Partitions.Count, configs.Entries.ToDictionary(e => e.Key, e => e.Value.Value));
    }

    public async Task SetTopicConfigAsync(string name, string value)
    {
        using var admin = Admin();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, List<ConfigEntry>>
        {
            [new ConfigResource { Type = ResourceType.Topic, Name = OntologyTopics.Ontologies }] =
                [new ConfigEntry { Name = name, Value = value, IncrementalOperation = AlterConfigOpType.Set }],
        });
    }

    /// <summary>Deletes the topic and waits until it is gone.</summary>
    public async Task DeleteTopicAsync()
    {
        using var admin = Admin();
        try
        {
            await admin.DeleteTopicsAsync([OntologyTopics.Ontologies]);
        }
        catch (DeleteTopicsException)
        {
            return;
        }
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([OntologyTopics.Ontologies]));
            }
            catch (DescribeTopicsException)
            {
                return;
            }
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>Deletes the topic and creates it again with the settings of the contract, under a new id.</summary>
    public async Task RecreateTopicAsync()
    {
        await DeleteTopicAsync();
        await _producer!.GetRequiredService<ITopicAdmin>().EnsureTopicAsync(OntologyTopics.Ontologies, Ct);
    }

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();

    private string ConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(_fixture.Postgres!.GetConnectionString()) { Database = database }.ConnectionString;

    public async ValueTask DisposeAsync()
    {
        if (_consumer is not null)
        {
            await _consumer.StopAsync(CancellationToken.None);
            _consumer.Dispose();
        }
        if (_producer is not null)
            await _producer.DisposeAsync();
    }
}

/// <summary>A consuming service's DbContext with the projection.</summary>
public sealed class ConsumerDbContext(DbContextOptions<ConsumerDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyOntologyProjection("ontology_");
}

/// <summary>The real producer, failing a send on request.</summary>
public sealed class FailingProducer(KafkaProducer inner) : IKafkaProducer
{
    /// <summary>A send for this key fails after the message was written into the transaction.</summary>
    public string? FailAfterSending { get; set; }

    public void Initialize() => inner.Initialize();

    public void BeginTransaction() => inner.BeginTransaction();

    public async Task<long> ProduceAsync(string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default)
    {
        var offset = await inner.ProduceAsync(topic, key, value, headers, cancellationToken);
        if (key == FailAfterSending)
            throw new InvalidOperationException("Simulated failure.");
        return offset;
    }

    public void CommitTransaction() => inner.CommitTransaction();

    public void AbortTransaction() => inner.AbortTransaction();

    public void Reset() => inner.Reset();
}

/// <summary>The real reader, counting the read backs.</summary>
public sealed class CountingTopicReader(KafkaTopicReader inner) : ITopicReader
{
    private int _count;

    public int Count => _count;

    public Task ReadAsync(string topic, long highWatermark, Action<TopicMessage> onMessage, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _count);
        return inner.ReadAsync(topic, highWatermark, onMessage, ct);
    }
}

internal sealed class TestOutputLoggerProvider(string source) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new TestOutputLogger(source,
        // The SQL of every command would drown what the producer and the consumer do.
        categoryName.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ? LogLevel.Warning : LogLevel.Information);

    public void Dispose()
    {
    }

    private sealed class TestOutputLogger(string source, LogLevel minimum) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            try
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"{DateTime.Now:HH:mm:ss.fff} {source} {logLevel}: {formatter(state, exception)}{(exception is null ? "" : " " + exception.Message)}");
            }
            catch (InvalidOperationException)
            {
                // Logged after the test finished.
            }
        }
    }
}
