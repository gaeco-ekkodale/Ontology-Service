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
using Microsoft.Extensions.Options;
using Gaeco.Ontology.Api.Options;

namespace Gaeco.Ontology.Api.Messaging;

/// <summary>A transactional Kafka producer: what it sends between begin and commit is one transaction.</summary>
public interface IKafkaProducer
{
    /// <summary>
    /// Initializes the producer if it is not yet: aborts a transaction a previous instance with the
    /// same <c>transactional.id</c> left open and fences that instance.
    /// </summary>
    void Initialize();

    /// <summary>Begins a transaction, initializing the producer first if needed.</summary>
    void BeginTransaction();

    /// <summary>Sends a message in the open transaction and waits for the broker's acknowledgement.</summary>
    /// <param name="topic">The topic.</param>
    /// <param name="key">The key.</param>
    /// <param name="value">The value, or null for a tombstone.</param>
    /// <param name="headers">The headers, UTF-8 encoded.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The offset of the message.</returns>
    Task<long> ProduceAsync(string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default);

    /// <summary>
    /// Commits the open transaction. Throws <see cref="KafkaRetriableException"/> when it may be called
    /// again, <see cref="KafkaTxnRequiresAbortException"/> when the transaction must be aborted.
    /// </summary>
    void CommitTransaction();

    /// <summary>Aborts the open transaction, if there is a producer.</summary>
    void AbortTransaction();

    /// <summary>
    /// Disposes the producer after a fatal error, a failed abort or a commit of unknown outcome; the
    /// next <see cref="Initialize"/> creates a new one and initializes its transactions again.
    /// </summary>
    void Reset();
}

/// <summary>The transactional producer of the service, with the fixed <see cref="KafkaOptions.TransactionalId"/>.</summary>
public sealed class KafkaProducer : IKafkaProducer, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ProducerConfig _config;
    private readonly ILogger<KafkaProducer> _logger;

    /// <summary>The connection state of the producers, kept while they are created anew.</summary>
    private readonly KafkaConnectionLog _connection;

    private IProducer<string, byte[]?>? _producer;

    public KafkaProducer(IOptions<KafkaOptions> options, IOptions<KeycloakOptions> client, ILogger<KafkaProducer> logger)
    {
        _logger = logger;
        var transactionalId = KafkaOptions.TransactionalId(client.Value);
        _connection = new KafkaConnectionLog(logger, transactionalId);
        _config = new ProducerConfig
        {
            BootstrapServers = options.Value.Address,
            TransactionalId = transactionalId,
            EnableIdempotence = true,
            Acks = Acks.All,
            CompressionType = CompressionType.Zstd,
            // A batch reads every ontology file once after the topic was lost; the broker's default maximum is 15 minutes.
            TransactionTimeoutMs = 15 * 60 * 1000,
            MessageMaxBytes = 10 * 1024 * 1024,
            // Only KafkaTopicAdmin creates the topic, with the settings of the contract.
            AllowAutoCreateTopics = false,
        };
        KafkaOptions.LimitBuffers(_config);
        options.Value.ApplyLogin(_config, client.Value);
    }

    /// <inheritdoc />
    public void Initialize()
    {
        if (_producer is not null)
            return;
        var producer = new ProducerBuilder<string, byte[]?>(_config)
            .SetLogHandler(_connection.OnLog)
            .SetErrorHandler(_connection.OnError)
            .Build();
        try
        {
            producer.InitTransactions(Timeout);
            _connection.Reachable();
        }
        catch
        {
            producer.Dispose();
            throw;
        }
        _producer = producer;
        _logger.LogInformation("Kafka producer initialized with transactional id {TransactionalId}.", _config.TransactionalId);
    }

    /// <inheritdoc />
    public void BeginTransaction()
    {
        Initialize();
        _producer!.BeginTransaction();
    }

    /// <inheritdoc />
    public async Task<long> ProduceAsync(string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default)
    {
        var message = new Message<string, byte[]?> { Key = key, Value = value, Headers = [] };
        foreach (var (name, headerValue) in headers)
            message.Headers.Add(name, Encoding.UTF8.GetBytes(headerValue));
        var delivered = await _producer!.ProduceAsync(topic, message, cancellationToken);
        _connection.Reachable();
        return delivered.Offset.Value;
    }

    /// <inheritdoc />
    public void CommitTransaction()
    {
        _producer!.CommitTransaction(Timeout);
        _connection.Reachable();
    }

    /// <inheritdoc />
    public void AbortTransaction() => _producer?.AbortTransaction(Timeout);

    /// <inheritdoc />
    public void Reset()
    {
        if (_producer is null)
            return;
        _producer.Dispose();
        _producer = null;
        _logger.LogWarning("Kafka producer with transactional id {TransactionalId} disposed; the next cycle creates a new one.", _config.TransactionalId);
    }

    /// <summary>Disposes the producer.</summary>
    public void Dispose() => _producer?.Dispose();
}
