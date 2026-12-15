// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Gaeco.Ontology.Contracts;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>The topic changed under the reader; it starts over and decides from the database where to read.</summary>
internal sealed class RestartException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads the topics with <c>read_committed</c>, partition 0 assigned by itself, from the positions stored
/// in the database.
/// </summary>
/// <remarks>
/// A topic without a stored position, with another topic id, with a position outside its partition, or
/// with unread messages older than its <c>delete.retention.ms</c> (compaction may have removed tombstones
/// among them) is rebuilt: read from its start into the live tables under a new generation; at its
/// end, the rows it did not write are deleted and the net changes reported. An interrupted rebuild
/// resumes at its stored position. A rebuild that reaches the end without having read a message keeps
/// the rows and waits.
/// <para>
/// The reader asks the broker only when it assigns a topic: on start, on restart and when a missing
/// topic appears. Watermarks and offsets by time come from the consumer, the topic id and
/// <c>delete.retention.ms</c> from an admin client on the consumer's connection and login; its requests
/// wait behind a fetch the broker holds. A topic recreated empty or shorter than the read position fails
/// the next fetch (offset out of range); a deleted one reaches the error handler once the client stops
/// waiting for it (<c>topic.metadata.propagation.max.ms</c>, 30 s). Both restart the reader, which
/// compares the topic id again.
/// </para>
/// </remarks>
internal sealed class OntologyProjectionConsumer<TDbContext>(
    IServiceScopeFactory scopes,
    IOptions<OntologyProjectionOptions> options,
    OntologyProjectionProgressTracker progress,
    ILogger<OntologyProjectionConsumer<TDbContext>> logger)
    : BackgroundService where TDbContext : DbContext
{
    /// <summary>The most messages applied in one transaction; a batch takes only what is fetched already.</summary>
    internal const int MaxBatchSize = 2000;

    /// <summary>The message bytes at which a batch ends.</summary>
    internal const int MaxBatchBytes = 16 * 1024 * 1024;

    /// <summary>The topic setting of how long compaction keeps a tombstone.</summary>
    internal const string DeleteRetention = "delete.retention.ms";

    /// <summary>The log message of a skipped message.</summary>
    internal const string SkipMessage = "Skipping {TopicPartitionOffset} ({EventType}, key {Key}): {Reason}";

    /// <summary>The topics of this projection, each with one partition.</summary>
    internal static readonly string[] Topics = [OntologyTopics.Ontologies];

    private static readonly TimeSpan BrokerTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan MaxRestartDelay = TimeSpan.FromSeconds(60);

    /// <summary>The connection state of the reader's consumer, logged on change.</summary>
    private readonly KafkaConnectionLog _connection = new(logger, options.Value.ConsumerGroup ?? "ontology projection");

    /// <summary>Failures in a row; reset once the reader saves.</summary>
    private int _failures;

    /// <summary>A topic error the client reported to its error handler, until the reader takes it.</summary>
    private Error? _topicError;

    /// <summary>The reader's view of one topic; consumer thread only.</summary>
    private sealed class TopicState(string name)
    {
        public string Name { get; } = name;

        public bool Assigned { get; set; }

        public long Generation { get; set; }

        /// <summary>The read position saved with the data.</summary>
        public long Next { get; set; }

        public bool Rebuilding { get; set; }

        /// <summary>Whether the rebuild has applied a message.</summary>
        public bool Read { get; set; }

        /// <summary>Whether the reader is at the end of the topic and has read nothing since.</summary>
        public bool AtEnd { get; set; }
    }

    /// <summary>
    /// The consumer settings: the fetch sizes, then the service's <see cref="OntologyProjectionOptions.ConfigureKafka"/>,
    /// then the settings of the reading rules, which the service therefore cannot change.
    /// </summary>
    internal static ConsumerConfig CreateConsumerConfig(OntologyProjectionOptions options)
    {
        var config = new ConsumerConfig
        {
            // Small buffers: a batch ends at MaxBatchBytes, one fetch of the one partition fills it, and the
            // client keeps no more ahead.
            MaxPartitionFetchBytes = MaxBatchBytes,
            FetchMaxBytes = MaxBatchBytes,
            QueuedMaxMessagesKbytes = MaxBatchBytes / 1024,
        };
        options.ConfigureKafka?.Invoke(config);
        config.BootstrapServers = options.BootstrapServers;
        config.GroupId = options.ConsumerGroup;
        config.ClientId = options.ConsumerGroup;
        config.IsolationLevel = IsolationLevel.ReadCommitted;
        // The broker's offsets only feed the lag display; the reader assigns its partitions itself.
        config.EnableAutoCommit = true;
        config.EnableAutoOffsetStore = false;
        // Start positions come from the database; a position outside the partition fails and rebuilds.
        config.AutoOffsetReset = AutoOffsetReset.Error;
        // The end of the committed data: the catch-up rule.
        config.EnablePartitionEof = true;
        // Fetch again at once when the local queue has room, not after the default 1 s.
        config.FetchQueueBackoffMs = 0;
        // The broker answers a fetch as soon as data arrives; the wait only bounds an empty answer.
        config.FetchWaitMaxMs = 5000;
        return config;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(async () =>
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stoppingToken);
            }
            catch (RestartException ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex.InnerException, "{Reason} Restarting the ontology projection reader.", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // 1, 2, 4 ... 60 s.
                var delay = TimeSpan.FromSeconds(Math.Min(MaxRestartDelay.TotalSeconds, Math.Pow(2, Math.Min(_failures++, 6))));
                progress.SetError(ex.Message);
                logger.LogError(ex, "The ontology projection reader failed ({Error}); restarting in {Delay} s.", ex.Message, delay.TotalSeconds);
                await Task.Delay(delay, stoppingToken);
            }
        }
    }, stoppingToken);

    private async Task ConsumeAsync(CancellationToken ct)
    {
        var topics = Topics.ToDictionary(t => t, t => new TopicState(t), StringComparer.Ordinal);
        foreach (var topic in topics.Values)
            progress.Set(topic.Name, position: null, pending: null, rebuilding: false, caughtUp: false);

        _topicError = null;
        using var consumer = new ConsumerBuilder<string?, byte[]?>(CreateConsumerConfig(options.Value))
            .SetLogHandler(_connection.OnLog)
            .SetErrorHandler((client, error) =>
            {
                _connection.OnError(client, error);
                if (IsTopicGone(error.Code))
                    Volatile.Write(ref _topicError, error);
            })
            .Build();
        // On the consumer's connection and login; its log and errors go to the consumer's handlers.
        var admin = new DependentAdminClientBuilder(consumer.Handle).Build();
        var nextLookup = DateTime.MinValue;
        var lookupDelay = TimeSpan.FromSeconds(1);
        ErrorCode? lastError = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow >= nextLookup && topics.Values.Any(t => !t.Assigned))
                {
                    await AssignAsync(consumer, admin, topics.Values.Where(t => !t.Assigned).ToList(), ct);
                    _connection.Reachable();
                    // A missing topic is looked for again after 1, 2, 4 ... 60 s.
                    nextLookup = DateTime.UtcNow + lookupDelay;
                    lookupDelay = TimeSpan.FromSeconds(Math.Min(MaxRestartDelay.TotalSeconds, lookupDelay.TotalSeconds * 2));
                }

                ConsumeResult<string?, byte[]?>? first;
                try
                {
                    first = consumer.Consume(TimeSpan.FromSeconds(1));
                }
                catch (ConsumeException ex) when (!ex.Error.IsFatal)
                {
                    lastError = OnConsumeError(ex, topics.Keys, lastError);
                    continue;
                }
                // A deleted topic reaches only the error handler, once the client gives up waiting for it
                // (topic.metadata.propagation.max.ms).
                if (Interlocked.Exchange(ref _topicError, null) is { } gone)
                    throw new RestartException($"An assigned topic is gone ({gone.Reason}).");
                lastError = null;
                if (first is null)
                {
                    // Commit markers and aborted messages consumed after the last batch move the position too.
                    foreach (var topic in topics.Values.Where(t => t.Assigned && !t.AtEnd))
                    {
                        if (FetchedEnd(consumer, topic.Name) is { } end)
                            await AtEndAsync(consumer, topic, end, ct);
                    }
                    continue;
                }

                _connection.Reachable();
                if (!first.IsPartitionEOF)
                {
                    var (batch, eof, error) = ReadBatch(consumer, first);
                    var read = await ApplyAsync(consumer, topics, batch, ct);
                    // The client reports an error once: the one fetched behind the batch counts now.
                    if (error is not null)
                    {
                        if (error.Error.IsFatal)
                            ExceptionDispatchInfo.Throw(error);
                        lastError = OnConsumeError(error, topics.Keys, lastError);
                        continue;
                    }
                    // The end event comes only with the next, empty fetch answer; the fetched end tells now.
                    foreach (var topic in read.Where(t => t.Name != eof?.Topic))
                    {
                        if (FetchedEnd(consumer, topic.Name) is { } end)
                            await AtEndAsync(consumer, topic, end, ct);
                    }
                    first = eof;
                }
                if (first is not null)
                    await AtEndAsync(consumer, topics[first.Topic], first.Offset.Value, ct);
            }
        }
        finally
        {
            admin.Dispose();
            consumer.Close();
        }
    }

    /// <summary>
    /// Restarts the reader for a read position outside its partition or a topic that is gone; logs any
    /// other error, once in a row, and returns its code.
    /// </summary>
    private ErrorCode OnConsumeError(ConsumeException ex, IEnumerable<string> topics, ErrorCode? lastError)
    {
        if (ex.Error.Code is ErrorCode.Local_AutoOffsetReset or ErrorCode.OffsetOutOfRange or ErrorCode.Local_LogTruncation)
            throw new RestartException($"A read position is outside its partition ({ex.Error.Reason}).", ex);
        if (IsTopicGone(ex.Error.Code))
            throw new RestartException($"An assigned topic is gone ({ex.Error.Reason}).", ex);
        if (lastError != ex.Error.Code)
            logger.LogWarning("Reading {Topics}: {Reason}.", string.Join(", ", topics), ex.Error.Reason);
        return ex.Error.Code;
    }

    /// <summary>
    /// <paramref name="first"/> and what is fetched after it, without waiting, up to
    /// <see cref="MaxBatchSize"/> messages or <see cref="MaxBatchBytes"/>; and the end of a partition or
    /// an error if one was read, which ends the batch.
    /// </summary>
    internal static (List<ConsumeResult<string?, byte[]?>> Batch, ConsumeResult<string?, byte[]?>? Eof, ConsumeException? Error) ReadBatch(
        IConsumer<string?, byte[]?> consumer, ConsumeResult<string?, byte[]?> first)
    {
        var batch = new List<ConsumeResult<string?, byte[]?>> { first };
        long bytes = first.Message.Value?.Length ?? 0;
        while (batch.Count < MaxBatchSize && bytes < MaxBatchBytes)
        {
            ConsumeResult<string?, byte[]?>? next;
            try
            {
                next = consumer.Consume(TimeSpan.Zero);
            }
            catch (ConsumeException ex)
            {
                return (batch, null, ex);
            }
            if (next is null)
                break;
            if (next.IsPartitionEOF)
                return (batch, next, null);
            batch.Add(next);
            bytes += next.Message.Value?.Length ?? 0;
        }
        return (batch, null, null);
    }

    /// <summary>Applies a batch, which may span several topics, in one transaction; returns its topics.</summary>
    private async Task<List<TopicState>> ApplyAsync(IConsumer<string?, byte[]?> consumer,
        Dictionary<string, TopicState> topics, List<ConsumeResult<string?, byte[]?>> batch, CancellationToken ct)
    {
        var read = batch.Select(r => r.Topic).Distinct(StringComparer.Ordinal).Select(t => topics[t]).ToList();
        var timer = Stopwatch.StartNew();
        var parts = batch.GroupBy(r => r.Topic, StringComparer.Ordinal).Select(g =>
        {
            var topic = topics[g.Key];
            var messages = g.Select(Decode).OfType<OntologyMessage>().ToList();
            return (Topic: topic, Batch: new TopicBatch(topic.Name, topic.Next, g.Last().Offset.Value + 1, topic.Generation, topic.Rebuilding, messages));
        }).ToList();
        var decoded = timer.Elapsed;
        // Read past the end: not caught up until the saved position reaches the end again.
        foreach (var (topic, _) in parts)
            Report(consumer, topic, caughtUp: false);

        var timings = new BatchTimings();
        await using (var scope = scopes.CreateAsyncScope())
            await Projector(scope).ApplyAsync(parts.Select(p => p.Batch).ToList(), timings, ct);
        LogBatch(batch, timer.Elapsed, decoded, timings);

        foreach (var (topic, part) in parts)
        {
            (topic.Next, topic.Read, topic.AtEnd) = (part.Next, true, false);
            StoreForMonitoring(consumer, topic.Name, topic.Next);
            Report(consumer, topic, caughtUp: false);
        }
        Saved();
        return read;
    }

    /// <summary>
    /// The end of the topic if the reader has consumed up to the high watermark of the last fetch answer
    /// (with <c>read_committed</c> reachable only without an open transaction); otherwise null.
    /// </summary>
    private static long? FetchedEnd(IConsumer<string?, byte[]?> consumer, string topic)
    {
        var partition = new TopicPartition(topic, 0);
        var high = consumer.GetWatermarkOffsets(partition).High;
        var position = consumer.Position(partition);
        return !high.IsSpecial && !position.IsSpecial && position.Value == high.Value ? high.Value : null;
    }

    /// <summary>
    /// The end of the committed data of a topic. A rebuild that has read a message ends. One that has
    /// read nothing keeps the rows, if there are any, and reads on: an empty topic never deletes rows.
    /// Caught up once the end is the saved position and the handlers are told.
    /// </summary>
    private async Task AtEndAsync(IConsumer<string?, byte[]?> consumer, TopicState topic, long end, CancellationToken ct)
    {
        // The end event of an end the reader has taken already.
        if (topic.AtEnd && topic.Next == end)
            return;
        topic.AtEnd = true;

        await using var scope = scopes.CreateAsyncScope();
        var projector = Projector(scope);
        if (topic.Rebuilding)
        {
            if (!topic.Read && await projector.HasRowsAsync(topic.Name, ct))
            {
                logger.LogWarning("{Topic} holds no message; the projection keeps its ontologies until it does.", topic.Name);
                progress.Set(topic.Name, topic.Next, pending: 0, rebuilding: true, caughtUp: false);
                return;
            }
            await projector.FinishRebuildAsync(topic.Name, topic.Next, topic.Generation, end, ct);
            (topic.Rebuilding, topic.Next) = (false, end);
            logger.LogInformation("Rebuilt the ontology projection from {Topic}.", topic.Name);
        }
        else if (topic.Next != end)
        {
            // Only commit markers and aborted messages lie between.
            await projector.SavePositionAsync(topic.Name, topic.Next, topic.Generation, end, ct);
            topic.Next = end;
        }
        await projector.CaughtUpAsync(topic.Name, ct);
        StoreForMonitoring(consumer, topic.Name, end);
        Report(consumer, topic, caughtUp: true);
        Saved();
    }

    /// <summary>
    /// Assigns the topics that exist, each at its stored position, or at its start with a rebuild begun
    /// in the database. A topic that does not exist is looked for again later. The only place the reader
    /// compares a topic id.
    /// </summary>
    private async Task AssignAsync(IConsumer<string?, byte[]?> consumer, IAdminClient admin, List<TopicState> waiting, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var projector = Projector(scope);
        var assign = new List<TopicPartitionOffset>();
        var atEnd = new List<TopicState>();
        foreach (var topic in waiting)
        {
            var description = await DescribeAsync(admin, topic.Name);
            var checkpoint = await projector.ReadCheckpointAsync(topic.Name, ct);
            if (description is null)
            {
                // Nothing to read: caught up while there are no rows, otherwise keeping them like an empty topic.
                var held = await projector.HasRowsAsync(topic.Name, ct);
                progress.Set(topic.Name, checkpoint?.NextOffset ?? 0, pending: 0, rebuilding: held, caughtUp: !held);
                continue;
            }
            if (description.Partitions.Count != OntologyTopics.Partitions)
                logger.LogError("{Topic} has {Count} partitions; the reader reads partition 0 only.", topic.Name, description.Partitions.Count);

            var partition = new TopicPartition(topic.Name, 0);
            var watermarks = consumer.QueryWatermarkOffsets(partition, BrokerTimeout);
            var (low, high) = (watermarks.Low.Value, watermarks.High.Value);
            var topicId = TopicIdOf(description);
            var reason = checkpoint is null ? "no position is stored"
                : checkpoint.TopicId != topicId ? $"the topic was recreated (id {topicId ?? "none"}, stored {checkpoint.TopicId ?? "none"})"
                : checkpoint.NextOffset < low || checkpoint.NextOffset > high ? $"the stored position {checkpoint.NextOffset} is outside the partition ({low} to {high})"
                : checkpoint.NextOffset < high && await ExpiredRetentionAsync(consumer, admin, partition, checkpoint.NextOffset) is { } retention
                    ? $"unread messages from {checkpoint.NextOffset} on are older than {DeleteRetention} ({retention}), so compaction may have removed tombstones among them"
                : null;

            if (reason is null)
            {
                // An interrupted rebuild resumes: it saved only what it applied. Unread messages older than
                // delete.retention.ms (above) start it over.
                (topic.Next, topic.Generation, topic.Rebuilding) = (checkpoint!.NextOffset, checkpoint.Generation, checkpoint.Rebuilding);
                topic.Read = checkpoint.NextOffset > low;
            }
            else
            {
                logger.Log(checkpoint is null ? LogLevel.Information : LogLevel.Warning,
                    "Rebuilding the ontology projection from {Topic}: {Reason}.", topic.Name, reason);
                topic.Generation = await projector.StartRebuildAsync(topic.Name, topicId, low, checkpoint, ct);
                (topic.Next, topic.Rebuilding, topic.Read) = (low, true, false);
            }
            (topic.Assigned, topic.AtEnd) = (true, false);
            assign.Add(new TopicPartitionOffset(partition, topic.Next));
            progress.Set(topic.Name, topic.Next, high - topic.Next, topic.Rebuilding, caughtUp: false);
            if (topic.Next == high)
                atEnd.Add(topic);
        }
        if (assign.Count > 0)
        {
            consumer.IncrementalAssign(assign);
            logger.LogInformation("Ontology projection reads {Positions}{Rebuilding}.", string.Join(", ", assign),
                waiting.Any(t => t.Assigned && t.Rebuilding) ? " (rebuilding)" : "");
        }
        // Nothing to read: the end event would come only when the broker gives up waiting for data.
        foreach (var topic in atEnd)
            await AtEndAsync(consumer, topic, topic.Next, ct);
    }

    /// <summary>
    /// The topic's <see cref="DeleteRetention"/> in ms if a message from <paramref name="next"/> on is
    /// older than it: compaction may have removed tombstones the reader has not read. Null if every such
    /// message is newer, or the setting cannot be read or reaches back before 1970.
    /// </summary>
    private async Task<long?> ExpiredRetentionAsync(IConsumer<string?, byte[]?> consumer, IAdminClient admin, TopicPartition partition, long next)
    {
        if (await DeleteRetentionAsync(admin, partition.Topic) is not { } retention)
            return null;
        var since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - retention;
        if (since <= 0)
            return null;
        // The first offset with a timestamp at or after since; End if every message is older.
        var first = consumer.OffsetsForTimes([new TopicPartitionTimestamp(partition, new Timestamp(since, TimestampType.CreateTime))], BrokerTimeout).Single().Offset;
        return first.IsSpecial || next < first.Value ? retention : null;
    }

    /// <summary>The topic's <see cref="DeleteRetention"/> in ms; null (logged) if it cannot be read.</summary>
    private async Task<long?> DeleteRetentionAsync(IAdminClient admin, string topic)
    {
        try
        {
            var described = await admin.DescribeConfigsAsync(
                [new ConfigResource { Type = ResourceType.Topic, Name = topic }], new DescribeConfigsOptions { RequestTimeout = BrokerTimeout });
            if (described.Single().Entries.TryGetValue(DeleteRetention, out var entry)
                && long.TryParse(entry.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var retention))
                return retention;
            logger.LogWarning("{Topic} reports no {Setting}; the reader cannot tell whether compaction removed tombstones it has not read.", topic, DeleteRetention);
        }
        catch (KafkaException ex)
        {
            logger.LogWarning("Reading {Setting} of {Topic} failed ({Reason}); the reader cannot tell whether compaction removed tombstones it has not read.",
                DeleteRetention, topic, ex.Message);
        }
        return null;
    }

    /// <summary>Where the time of a batch went, with the messages and tombstones per topic.</summary>
    private void LogBatch(List<ConsumeResult<string?, byte[]?>> batch, TimeSpan total, TimeSpan decode, BatchTimings timings)
    {
        if (!logger.IsEnabled(LogLevel.Information))
            return;
        var topics = batch.GroupBy(r => r.Topic, StringComparer.Ordinal).Select(g =>
            $"{g.Key} {g.Count()} ({g.Count(r => r.Message.Value is null)} tombstones) in {Ms(timings.Writes.GetValueOrDefault(g.Key))} ms");
        logger.LogInformation(
            "Ontology projection applied {Count} messages in {Elapsed} ms: decode {Decode} ms, write {Write} ms, handlers {Handlers} ms, commit {Commit} ms; written {Topics}.",
            batch.Count, Ms(total), Ms(decode), Ms(timings.Write), Ms(timings.Handlers), Ms(timings.Commit), string.Join(", ", topics));
    }

    private static long Ms(TimeSpan span) => (long)span.TotalMilliseconds;

    /// <summary>The message as an ontology change, or null (logged) for one to skip; never throws.</summary>
    private OntologyMessage? Decode(ConsumeResult<string?, byte[]?> result)
    {
        var message = result.Message;
        var eventType = message.Headers?.TryGetLastBytes(OntologyEventHeaders.Type, out var type) == true && type is not null
            ? Encoding.UTF8.GetString(type)
            : null;
        try
        {
            if (OntologyEventJson.Read(message.Key, eventType, message.Value) is { } ontologyEvent)
            {
                var decoded = OntologyMessage.From(ontologyEvent);
                if (decoded.Rows is { RepeatedRelations.Count: > 0 } rows)
                {
                    logger.LogWarning("{TopicPartitionOffset}: ontology {OntologyId} lists several relations for {Predicates}; the first of each counts.",
                        result.TopicPartitionOffset, decoded.OntologyId, string.Join(", ", rows.RepeatedRelations));
                }
                return decoded;
            }
            logger.LogDebug(SkipMessage, result.TopicPartitionOffset, eventType ?? "no ce_type", message.Key, "not a type or key of this contract version");
        }
        catch (Exception ex)
        {
            logger.LogError(SkipMessage, result.TopicPartitionOffset, eventType ?? "no ce_type", message.Key, ex.Message);
        }
        return null;
    }

    private void Report(IConsumer<string?, byte[]?> consumer, TopicState topic, bool caughtUp) =>
        progress.Set(topic.Name, topic.Next, Pending(consumer, topic.Name, topic.Next), topic.Rebuilding, caughtUp);

    /// <summary>The reader saved: it works again.</summary>
    private void Saved()
    {
        _failures = 0;
        progress.SetError(null);
    }

    private static OntologyProjector<TDbContext> Projector(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<OntologyProjector<TDbContext>>();

    /// <summary>Stores the read position; the client commits it to the consumer group, for monitoring only.</summary>
    private static void StoreForMonitoring(IConsumer<string?, byte[]?> consumer, string topic, long next)
    {
        try
        {
            consumer.StoreOffset(new TopicPartitionOffset(topic, 0, next));
        }
        catch (KafkaException)
        {
            // The database position is what counts.
        }
    }

    /// <summary>The client's cached end of the partition minus <paramref name="position"/>; null while it knows no end.</summary>
    private static long? Pending(IConsumer<string?, byte[]?> consumer, string topic, long position) =>
        consumer.GetWatermarkOffsets(new TopicPartition(topic, 0)).High is { IsSpecial: false } high ? high.Value - position : null;

    /// <summary>The description of a topic, or null if it does not exist.</summary>
    private static async Task<TopicDescription?> DescribeAsync(IAdminClient admin, string topic)
    {
        try
        {
            var result = await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([topic]), new DescribeTopicsOptions { RequestTimeout = BrokerTimeout });
            return result.TopicDescriptions.Single();
        }
        catch (DescribeTopicsException ex) when (ex.Results.TopicDescriptions.All(d => d.Error.Code == ErrorCode.UnknownTopicOrPart))
        {
            return null;
        }
    }

    /// <summary>The topic id; null if the topic does not exist or the id is all-zero (a broker without topic ids).</summary>
    private static string? TopicIdOf(TopicDescription? description) =>
        description?.TopicId is { } id && (id.MostSignificantBits != 0 || id.LeastSignificantBits != 0) ? id.ToString() : null;

    private static bool IsTopicGone(ErrorCode code) =>
        code is ErrorCode.UnknownTopicOrPart or ErrorCode.UnknownTopicId or ErrorCode.Local_UnknownPartition or ErrorCode.Local_UnknownTopic;
}
