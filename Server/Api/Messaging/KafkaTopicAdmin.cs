// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Gaeco.Ontology.Contracts;
using Microsoft.Extensions.Options;
using Gaeco.Ontology.Api.Options;

namespace Gaeco.Ontology.Api.Messaging;

/// <summary>A topic as the broker has it right now.</summary>
/// <param name="TopicId">
/// The Kafka topic id, or <c>null</c> if the broker has none. A topic that is deleted and created
/// anew keeps its name but gets a new id.
/// </param>
/// <param name="HighWatermark">The offset the next record of its one partition will get.</param>
public sealed record TopicState(string? TopicId, long HighWatermark);

/// <summary>Creates the topics the service writes and keeps their settings.</summary>
public interface ITopicAdmin
{
    /// <summary>
    /// Creates <paramref name="topic"/> with <see cref="OntologyTopics.Partitions"/> and
    /// <see cref="OntologyTopics.Configs"/> if it does not exist, sets its settings back if they
    /// differ, and returns its id and end.
    /// </summary>
    /// <param name="topic">The topic.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <exception cref="InvalidOperationException">The topic has another number of partitions.</exception>
    Task<TopicState> EnsureTopicAsync(string topic, CancellationToken ct = default);
}

/// <summary>Creates, checks and reads topics with the Kafka admin API.</summary>
/// <remarks>The topic is created explicitly, never by a producer's metadata request, so it never gets the broker's defaults.</remarks>
public sealed class KafkaTopicAdmin : ITopicAdmin, IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly IAdminClient _admin;
    private readonly KafkaConnectionLog _connection;
    private readonly ILogger<KafkaTopicAdmin> _logger;

    /// <summary>Initializes a new instance of the <see cref="KafkaTopicAdmin"/> class.</summary>
    /// <param name="options">The Kafka options.</param>
    /// <param name="client">The service's Keycloak client, its login to the broker.</param>
    /// <param name="logger">The logger.</param>
    public KafkaTopicAdmin(IOptions<KafkaOptions> options, IOptions<KeycloakOptions> client, ILogger<KafkaTopicAdmin> logger)
    {
        var config = new AdminClientConfig { BootstrapServers = options.Value.Address };
        options.Value.ApplyLogin(config, client.Value);
        _connection = new KafkaConnectionLog(logger, $"{KafkaOptions.Source(client.Value)} topic admin");
        _admin = new AdminClientBuilder(config)
            .SetLogHandler(_connection.OnLog)
            .SetErrorHandler(_connection.OnError)
            .Build();
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TopicState> EnsureTopicAsync(string topic, CancellationToken ct = default)
    {
        var description = await DescribeAsync(topic, ct) ?? await CreateAsync(topic, ct);
        if (description.Partitions.Count != OntologyTopics.Partitions)
            throw new InvalidOperationException(
                $"Topic {topic} has {description.Partitions.Count} partitions; the contract requires {OntologyTopics.Partitions}. Recreate it.");

        await RestoreConfigsAsync(topic, ct);

        // An all-zero id comes from a broker without topic ids.
        var topicId = description.TopicId is { } id && (id.MostSignificantBits != 0 || id.LeastSignificantBits != 0)
            ? id.ToString()
            : null;
        var state = new TopicState(topicId, await EndAsync(topic, ct));
        _connection.Reachable();
        return state;
    }

    private async Task<long> EndAsync(string topic, CancellationToken ct)
    {
        // A topic created or recreated a moment ago may have no partition leader yet.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var listed = await _admin.ListOffsetsAsync(
                    [new TopicPartitionOffsetSpec { TopicPartition = new TopicPartition(topic, 0), OffsetSpec = OffsetSpec.Latest() }],
                    new ListOffsetsOptions { RequestTimeout = RequestTimeout }).WaitAsync(ct);
                return listed.ResultInfos.Single().TopicPartitionOffsetError.Offset.Value;
            }
            // Which error the broker reports meanwhile differs (no leader, unknown topic id, stale metadata);
            // a lasting one is thrown after about five seconds.
            catch (ListOffsetsException) when (attempt < 20)
            {
                await Task.Delay(250, ct);
            }
        }
    }

    /// <summary>The topic, or null if it does not exist. Never creates it.</summary>
    private async Task<TopicDescription?> DescribeAsync(string topic, CancellationToken ct)
    {
        try
        {
            var described = await _admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([topic]),
                new DescribeTopicsOptions { RequestTimeout = RequestTimeout }).WaitAsync(ct);
            return described.TopicDescriptions.Single();
        }
        catch (DescribeTopicsException ex)
            when (ex.Results.TopicDescriptions.SingleOrDefault()?.Error.Code == ErrorCode.UnknownTopicOrPart)
        {
            return null;
        }
    }

    /// <summary>Creates the topic, or takes the one another instance created meanwhile.</summary>
    private async Task<TopicDescription> CreateAsync(string topic, CancellationToken ct)
    {
        try
        {
            await _admin.CreateTopicsAsync(
                [new TopicSpecification
                {
                    Name = topic,
                    NumPartitions = OntologyTopics.Partitions,
                    // The broker's default.
                    ReplicationFactor = -1,
                    Configs = OntologyTopics.Configs.ToDictionary(),
                }],
                new CreateTopicsOptions { RequestTimeout = RequestTimeout }).WaitAsync(ct);
            _logger.LogInformation("Created topic {Topic} with the settings of the contract.", topic);
        }
        catch (CreateTopicsException ex) when (ex.Results.Single().Error.Code == ErrorCode.TopicAlreadyExists)
        {
        }

        // A new topic takes a moment to show up in the metadata.
        for (var attempt = 0; ; attempt++)
        {
            if (await DescribeAsync(topic, ct) is { } description)
                return description;
            if (attempt == 20)
                throw new InvalidOperationException($"Topic {topic} was created but does not show up.");
            await Task.Delay(250, ct);
        }
    }

    /// <summary>Sets the settings back where they differ, e.g. after a manual change or on a topic created otherwise.</summary>
    private async Task RestoreConfigsAsync(string topic, CancellationToken ct)
    {
        var resource = new ConfigResource { Type = ResourceType.Topic, Name = topic };
        var described = await _admin.DescribeConfigsAsync([resource],
            new DescribeConfigsOptions { RequestTimeout = RequestTimeout }).WaitAsync(ct);
        var entries = described.Single().Entries;
        var drifted = OntologyTopics.Configs
            .Where(c => !entries.TryGetValue(c.Key, out var entry) || entry.Value != c.Value)
            .ToList();
        if (drifted.Count == 0)
            return;

        _logger.LogWarning("Topic {Topic} has other settings ({Settings}); setting them to {Expected}.",
            topic,
            string.Join(", ", drifted.Select(c => $"{c.Key}={(entries.TryGetValue(c.Key, out var e) ? e.Value : "unset")}")),
            string.Join(", ", drifted.Select(c => $"{c.Key}={c.Value}")));
        await _admin.IncrementalAlterConfigsAsync(
            new Dictionary<ConfigResource, List<ConfigEntry>>
            {
                [resource] = drifted.Select(c => new ConfigEntry { Name = c.Key, Value = c.Value, IncrementalOperation = AlterConfigOpType.Set }).ToList(),
            },
            new IncrementalAlterConfigsOptions { RequestTimeout = RequestTimeout }).WaitAsync(ct);
    }

    /// <summary>Disposes the admin client.</summary>
    public void Dispose() => _admin.Dispose();
}
