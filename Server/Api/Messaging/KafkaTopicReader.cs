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

/// <summary>A message of a topic as read back.</summary>
/// <param name="Offset">Its offset.</param>
/// <param name="Key">Its key, or null.</param>
/// <param name="Headers">Its headers, as UTF-8 strings; the last value of each.</param>
/// <param name="Value">Its value, or null for a tombstone.</param>
public sealed record TopicMessage(long Offset, string? Key, IReadOnlyDictionary<string, string> Headers, byte[]? Value);

/// <summary>Reads back what a topic holds.</summary>
public interface ITopicReader
{
    /// <summary>
    /// Passes every committed message of the one partition of <paramref name="topic"/> to
    /// <paramref name="onMessage"/>, in order, up to the end of the committed data.
    /// </summary>
    /// <param name="topic">The topic.</param>
    /// <param name="highWatermark">The end of the topic as read before; 0 reads nothing.</param>
    /// <param name="onMessage">Called for every message.</param>
    /// <param name="ct">A cancellation token.</param>
    Task ReadAsync(string topic, long highWatermark, Action<TopicMessage> onMessage, CancellationToken ct = default);
}

/// <summary>Reads a topic with a consumer of its own, <c>read_committed</c>.</summary>
/// <remarks>
/// The partition is assigned, not subscribed: the reader joins no group and commits nothing. The
/// client still needs a group id, which is never used.
/// </remarks>
public sealed class KafkaTopicReader : ITopicReader
{
    /// <summary>The longest wait for the next message before the read fails.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private readonly KafkaOptions _options;
    private readonly KeycloakOptions _client;

    /// <summary>The connection state of the consumers of all reads.</summary>
    private readonly KafkaConnectionLog _connection;

    /// <summary>Initializes a new instance of the <see cref="KafkaTopicReader"/> class.</summary>
    /// <param name="options">The Kafka options.</param>
    /// <param name="client">The service's Keycloak client, its login to the broker.</param>
    /// <param name="logger">The logger.</param>
    public KafkaTopicReader(IOptions<KafkaOptions> options, IOptions<KeycloakOptions> client, ILogger<KafkaTopicReader> logger)
    {
        _options = options.Value;
        _client = client.Value;
        _connection = new KafkaConnectionLog(logger, $"{KafkaOptions.Source(_client)} topic reader");
    }

    /// <inheritdoc />
    public Task ReadAsync(string topic, long highWatermark, Action<TopicMessage> onMessage, CancellationToken ct = default) => Task.Run(() =>
    {
        if (highWatermark == 0)
            return;
        var config = new ConsumerConfig
        {
            BootstrapServers = _options.Address,
            GroupId = KafkaOptions.ConsumerGroup(_client, "topic-reader"),
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,
            IsolationLevel = IsolationLevel.ReadCommitted,
            // A topic that changes while it is read fails the read rather than skipping.
            AutoOffsetReset = AutoOffsetReset.Error,
            // The end of the committed data ends the read; offsets of commit markers carry no message.
            EnablePartitionEof = true,
        };
        KafkaOptions.LimitBuffers(config);
        _options.ApplyLogin(config, _client);
        using var consumer = new ConsumerBuilder<string?, byte[]?>(config)
            .SetLogHandler(_connection.OnLog)
            .SetErrorHandler(_connection.OnError)
            .Build();
        consumer.Assign(new TopicPartitionOffset(topic, 0, Offset.Beginning));
        try
        {
            var lastProgress = DateTime.UtcNow;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var result = consumer.Consume(TimeSpan.FromSeconds(1));
                if (result is null)
                {
                    if (DateTime.UtcNow - lastProgress > StallTimeout)
                        throw new InvalidOperationException($"Reading {topic} back stalled.");
                    continue;
                }
                _connection.Reachable();
                if (result.IsPartitionEOF)
                    return;
                onMessage(new TopicMessage(
                    result.Offset.Value,
                    result.Message.Key,
                    (result.Message.Headers ?? []).GroupBy(h => h.Key).ToDictionary(g => g.Key, g => Encoding.UTF8.GetString(g.Last().GetValueBytes())),
                    result.Message.Value));
                lastProgress = DateTime.UtcNow;
            }
        }
        finally
        {
            consumer.Close();
        }
    }, ct);
}
