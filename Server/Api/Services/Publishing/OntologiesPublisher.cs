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
using Confluent.Kafka;
using Gaeco.Ontology.Contracts;
using Microsoft.Extensions.Options;
using Gaeco.Ontology.Api.Messaging;
using Gaeco.Ontology.Api.Options;
using Gaeco.Ontology.Api.Validation;
using Gaeco.Ontology.Domain.Repositories;

namespace Gaeco.Ontology.Api.Services.Publishing;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

/// <summary>
/// Brings the compacted Gaeco.Ontology.Contracts topic in line with the stored ontologies: an
/// <see cref="OntologyUpserted"/> per new or changed ontology and a tombstone per key the topic has
/// but the database does not, all of one cycle in one Kafka transaction.
/// </summary>
/// <remarks>
/// <para>
/// One cycle, under the publishing lock so that only one instance writes at a time (the fixed
/// <c>transactional.id</c> fences any other):
/// </para>
/// <list type="number">
/// <item>
/// Only if <see cref="OntologyTopicCheck.Due"/> (at start and after a failed cycle) or nothing is
/// recorded yet: initialize the producer if it is not yet, create the topic if it is missing, set its
/// settings back if they differ, and compare its id and end with the <see cref="TopicPosition"/>. If
/// they disagree (a new topic, a lost or foreign write, an aborted transaction, a restored database),
/// read the committed messages back and take the publication state from them (<see cref="TopicFold"/>).
/// </item>
/// <item>
/// Send what differs from the publication state, then commit and record the end of the topic. An
/// ontology whose file has the object key it was published from is unchanged and its file is not
/// read; after a read back every file is read once and only bodies whose hash differs are sent. A
/// cycle with nothing to send makes no broker call.
/// </item>
/// </list>
/// <para>
/// The messages of a transaction must get the offsets from the recorded end on: Kafka writes the
/// marker of the previous transaction before a new one of the same <c>transactional.id</c> can add the
/// partition. Any other offset (the topic was recreated or written by someone else, or the last
/// transaction was aborted) aborts the transaction; the cycle reads the topic back and sends again.
/// </para>
/// <para>
/// Errors of the transaction (the same in every gaeco writer):
/// </para>
/// <list type="bullet">
/// <item>A <see cref="KafkaRetriableException"/> from the commit: the commit is called again, up to
/// <see cref="MaxCommitAttempts"/> times; the transaction is not aborted, the commit may be under way.</item>
/// <item>A <see cref="KafkaTxnRequiresAbortException"/>: the transaction is aborted and the cycle
/// reads the topic back and sends again in a new transaction.</item>
/// <item>A fatal error (e.g. fenced), an abort that fails, or a commit that fails otherwise or keeps
/// failing: the outcome is unknown. The producer is disposed and created anew, nothing is recorded,
/// and the cycle fails, so the next one checks the topic.</item>
/// </list>
/// <para>
/// Any other error aborts the transaction, saves nothing and makes the next cycle check the topic.
/// The publication state is saved only after the commit returned. An ontology whose file cannot be
/// read is skipped with an error and tried again next cycle; it is not deleted either.
/// </para>
/// </remarks>
public class OntologiesPublisher
{
    /// <summary>The read backs one cycle does at most when the topic keeps changing under it.</summary>
    private const int MaxReadBacksPerCycle = 3;

    /// <summary>The calls of a commit that fails with a retriable error before its outcome counts as unknown.</summary>
    internal const int MaxCommitAttempts = 3;

    private readonly IOntologyPublicationRepository _publications;
    private readonly IOntologyStorageRepository _storage;
    private readonly IKafkaProducer _producer;
    private readonly ITopicAdmin _topics;
    private readonly ITopicReader _reader;
    private readonly OntologyTopicCheck _check;
    private readonly OntologyPublicationProgress _progress;
    private readonly string _source;
    private readonly TimeProvider _time;
    private readonly ILogger<OntologiesPublisher> _logger;

    /// <summary>Initializes a new instance of the <see cref="OntologiesPublisher"/> class.</summary>
    public OntologiesPublisher(
        IOntologyPublicationRepository publications,
        IOntologyStorageRepository storage,
        IKafkaProducer producer,
        ITopicAdmin topics,
        ITopicReader reader,
        OntologyTopicCheck check,
        OntologyPublicationProgress progress,
        IOptions<KeycloakOptions> client,
        TimeProvider time,
        ILogger<OntologiesPublisher> logger)
    {
        _publications = publications;
        _storage = storage;
        _producer = producer;
        _topics = topics;
        _reader = reader;
        _check = check;
        _progress = progress;
        _source = KafkaOptions.Source(client.Value);
        _time = time;
        _logger = logger;
    }

    /// <summary>Publishes what differs between the stored ontologies and the topic.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>False, with nothing done, if another publication holds the publishing lock.</returns>
    public async Task<bool> PublishAsync(CancellationToken ct = default)
    {
        await using var publishingLock = await _publications.TryLockPublishingAsync(ct);
        if (publishingLock is null)
        {
            _logger.LogDebug("Another publication is running; skipping this one.");
            return false;
        }

        try
        {
            var position = await _publications.GetPositionAsync(OntologyTopics.Ontologies, ct);
            var publications = await _publications.GetPublicationsAsync(ct);
            List<string> foreignKeys = [];
            if (_check.Due || position is null)
            {
                // Done at start unless that failed: aborts a transaction a crashed instance left open before the end is read.
                _producer.Initialize();
                var topic = await _topics.EnsureTopicAsync(OntologyTopics.Ontologies, ct);
                var reason = position is null ? "nothing is recorded of it yet" : position.Disagreement(topic.TopicId, topic.HighWatermark);
                if (reason is not null)
                    (position, foreignKeys) = await ReconcileAsync(position, topic, publications, reason, ct);
                _check.Due = false;
            }

            for (var readBacks = 0; ; )
            {
                try
                {
                    await SendChangesAsync(position!, publications, foreignKeys, ct);
                    return true;
                }
                catch (Exception ex) when (ex is TopicDivergedException or KafkaTxnRequiresAbortException)
                {
                    // The transaction was aborted: its records and marker moved the end of the topic.
                    if (++readBacks > MaxReadBacksPerCycle)
                        throw new InvalidOperationException($"Topic {OntologyTopics.Ontologies} could not be written in {readBacks} transactions: {ex.Message}.", ex);
                    var topic = await _topics.EnsureTopicAsync(OntologyTopics.Ontologies, ct);
                    (position, foreignKeys) = await ReconcileAsync(position, topic, publications, ex.Message, ct);
                }
            }
        }
        catch (Exception ex)
        {
            // Fenced or broken: only a new producer goes on; the outcome of its last transaction is unknown.
            if (ex is KafkaException { Error.IsFatal: true })
                _producer.Reset();
            _check.Due = true;
            throw;
        }
    }

    /// <summary>
    /// Reads the topic back and makes the publication state what it holds, together with the topic's
    /// id and end, in one database transaction. No publication keeps an object key, so the next diff
    /// reads every file once and compares real bodies.
    /// </summary>
    /// <returns>The record of the topic, and the keys with a value that are no ontology id.</returns>
    private async Task<(TopicPosition Position, List<string> ForeignKeys)> ReconcileAsync(
        TopicPosition? position, TopicState topic, Dictionary<Guid, OntologyPublication> publications, string reason, CancellationToken ct)
    {
        _logger.Log(position is null ? LogLevel.Information : LogLevel.Warning, "Reading {Topic} back: {Reason}.", OntologyTopics.Ontologies, reason);

        var fold = new TopicFold();
        _progress.ReadingBack(topic.HighWatermark);
        try
        {
            await _reader.ReadAsync(OntologyTopics.Ontologies, topic.HighWatermark, message =>
            {
                fold.Add(message);
                _progress.Read(message.Offset);
            }, ct);
        }
        finally
        {
            _progress.ReadBackEnded();
        }
        var (onTopic, foreignKeys) = fold.Complete();

        foreach (var (ontologyId, publication) in publications.Where(p => !onTopic.ContainsKey(p.Key)).ToList())
        {
            publications.Remove(ontologyId);
            _publications.Remove(publication);
        }
        foreach (var (ontologyId, hash) in onTopic)
        {
            if (!publications.TryGetValue(ontologyId, out var publication))
            {
                publication = new OntologyPublication(ontologyId);
                publications.Add(ontologyId, publication);
                _publications.Add(publication);
            }
            publication.Published(hash, objectKey: null);
        }
        if (position is null)
        {
            position = new TopicPosition(OntologyTopics.Ontologies);
            _publications.Add(position);
        }
        position.ReadBack(topic.TopicId, topic.HighWatermark);
        await _publications.SaveChangesAsync(CancellationToken.None);

        _logger.LogInformation("{Topic} has {Count} ontologies and {Foreign} other keys up to offset {End}.",
            OntologyTopics.Ontologies, onTopic.Count, foreignKeys.Count, topic.HighWatermark);
        return (position, foreignKeys);
    }

    /// <summary>
    /// Sends what differs from <paramref name="publications"/>, and a tombstone per foreign key, in one
    /// transaction, and records it once committed.
    /// </summary>
    /// <exception cref="TopicDivergedException">A message did not get the offset the record expects; the transaction was aborted.</exception>
    private async Task SendChangesAsync(
        TopicPosition position, Dictionary<Guid, OntologyPublication> publications, List<string> foreignKeys, CancellationToken ct)
    {
        var ontologies = await _publications.GetOntologiesAsync(ct);
        var stored = ontologies.Select(o => o.Id).ToHashSet();
        var changed = ontologies
            .Where(o => !publications.TryGetValue(o.Id, out var publication) || publication.ObjectKey != o.ObjectKey)
            .OrderBy(o => o.Id)
            .ToList();
        var deleted = publications.Keys.Where(id => !stored.Contains(id)).Order().ToList();
        _progress.BatchStarted(changed.Count + deleted.Count + foreignKeys.Count);

        // Applied once committed, so that an aborted transaction leaves the publication state as it was.
        var read = new List<(Guid OntologyId, string Hash, string ObjectKey)>();
        var inTransaction = false;
        var committing = false;
        var sent = 0;
        var failed = false;
        try
        {
            foreach (var ontology in changed)
            {
                var content = await TryReadAsync(ontology, ct);
                if (content is null)
                {
                    failed = true;
                    _progress.Failed(ontology.Id.ToString());
                    continue;
                }

                var body = OntologyValidator.SerializeUpserted(content, ontology.Id, ontology.Name);
                var hash = Hash(body);
                if (publications.TryGetValue(ontology.Id, out var publication) && publication.Hash == hash)
                {
                    // Unchanged, e.g. a file read again after a read back: only the object key is recorded.
                    _progress.Unchanged();
                }
                else
                {
                    await SendAsync(OntologyEventTypes.OntologyUpserted, OntologyEventKeys.Ontology(ontology.Id), body);
                }
                read.Add((ontology.Id, hash, ontology.ObjectKey));
            }

            foreach (var ontologyId in deleted)
                await SendAsync(OntologyEventTypes.OntologyDeleted, OntologyEventKeys.Ontology(ontologyId), null);

            foreach (var key in foreignKeys)
                await SendAsync(OntologyEventTypes.OntologyDeleted, key, null);

            if (inTransaction)
            {
                committing = true;
                Commit();
                inTransaction = false;
                position.Committed(sent);
                _logger.LogInformation("Published {Count} ontology events in one transaction.", sent);
            }
        }
        catch (Exception ex) when (inTransaction)
        {
            EndFailedTransaction(ex, committing);
            throw;
        }

        foreach (var (ontologyId, hash, objectKey) in read)
        {
            if (!publications.TryGetValue(ontologyId, out var publication))
            {
                publication = new OntologyPublication(ontologyId);
                publications.Add(ontologyId, publication);
                _publications.Add(publication);
            }
            publication.Published(hash, objectKey);
        }
        foreach (var ontologyId in deleted)
        {
            _publications.Remove(publications[ontologyId]);
            publications.Remove(ontologyId);
        }
        await _publications.SaveChangesAsync(CancellationToken.None);
        _progress.BatchCompleted(failed);

        async Task SendAsync(string eventType, string key, byte[]? value)
        {
            if (!inTransaction)
            {
                _producer.BeginTransaction();
                inTransaction = true;
            }
            var headers = OntologyEventHeaders.Create(eventType, _source, _time.GetUtcNow(), tombstone: value is null);
            var offset = await _producer.ProduceAsync(OntologyTopics.Ontologies, key, value, headers, ct);
            if (offset != position.NextOffset + sent)
                throw new TopicDivergedException(
                    $"the broker gave offset {offset} where {position.NextOffset + sent} was next: the topic changed without this service");
            sent++;
            _progress.Sent(key);
        }
    }

    /// <summary>Commits the open transaction, again after a retriable error, up to <see cref="MaxCommitAttempts"/> times.</summary>
    private void Commit()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _producer.CommitTransaction();
                return;
            }
            catch (KafkaRetriableException ex) when (attempt < MaxCommitAttempts)
            {
                _logger.LogWarning(ex, "Committing the transaction failed (attempt {Attempt} of {Max}); committing again.", attempt, MaxCommitAttempts);
            }
        }
    }

    /// <summary>
    /// Aborts the transaction <paramref name="error"/> ended, or disposes the producer when the commit
    /// had an unknown outcome or the abort fails.
    /// </summary>
    /// <exception cref="InvalidOperationException">The abort failed.</exception>
    private void EndFailedTransaction(Exception error, bool committing)
    {
        // Nothing to abort with a broken producer; PublishAsync disposes it.
        if (error is KafkaException { Error.IsFatal: true })
            return;
        if (committing && error is not KafkaTxnRequiresAbortException)
        {
            _logger.LogWarning("The outcome of the transaction is unknown ({Reason}); the producer is created anew and the next cycle checks the topic.", error.Message);
            _producer.Reset();
            return;
        }
        try
        {
            _producer.AbortTransaction();
        }
        catch (Exception abortError)
        {
            _producer.Reset();
            throw new InvalidOperationException($"Aborting the transaction failed after: {error.Message}", abortError);
        }
    }

    /// <summary>The content of a stored ontology, read from its file; null, logged, if the file cannot be read.</summary>
    private async Task<OntologyUpserted?> TryReadAsync(Ontology ontology, CancellationToken ct)
    {
        try
        {
            await using var stream = await _storage.GetAsync(ontology.Bucket, ontology.ObjectKey);
            return OntologyReader.Read(stream, ontology.Format);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Reading the file of ontology {OntologyId} ({ObjectKey}) failed; it is not published this time.",
                ontology.Id, ontology.ObjectKey);
            return null;
        }
    }

    /// <summary>The SHA-256 of a message value, as lower-case hex.</summary>
    internal static string Hash(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));

    /// <summary>The topic does not continue where the record says; the cycle reads it back.</summary>
    private sealed class TopicDivergedException(string reason) : Exception(reason);
}
