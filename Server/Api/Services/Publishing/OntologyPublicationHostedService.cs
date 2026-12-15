// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Threading.Channels;
using Gaeco.Ontology.Api.Messaging;

namespace Gaeco.Ontology.Api.Services.Publishing;

/// <summary>
/// Wakes the publication up after an ontology changed, so its event goes out right away instead of at
/// the next periodic check.
/// </summary>
public sealed class OntologyPublicationSignal
{
    // One pending wake-up is enough: the publication handles everything that is behind.
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Requests a publication cycle.</summary>
    public void Notify() => _channel.Writer.TryWrite(true);

    /// <summary>Waits for a request or until <paramref name="timeout"/> has passed.</summary>
    /// <param name="timeout">The longest time to wait.</param>
    /// <param name="ct">A cancellation token to stop waiting.</param>
    /// <returns>True if a cycle was requested, false if the time passed.</returns>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await _channel.Reader.ReadAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The timeout passed: time for the periodic check.
            return false;
        }
    }
}

/// <summary>
/// Publishes the ontologies on the Gaeco.Ontology.Contracts topic: right after a change
/// (<see cref="OntologyPublicationSignal"/>) and every <see cref="Interval"/> for anything still behind,
/// e.g. after a failed send, an unreadable file or a restored broker. Each cycle is one
/// <see cref="OntologiesPublisher.PublishAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The transactional producer is initialized at start, before the first cycle and without the
/// publishing lock: that aborts a transaction a crashed instance left open, which
/// <c>read_committed</c> readers cannot read past. If it fails, the first cycle that sends or checks
/// the topic initializes it.
/// </para>
/// <para>
/// With several instances of the service, only one publishes at a time (the publishing lock); the
/// others retry after <see cref="LockedRetryDelay"/>, so that a change they saved is not left to the
/// next periodic cycle.
/// </para>
/// </remarks>
public class OntologyPublicationHostedService : BackgroundService
{
    /// <summary>The time between two checks for ontologies that are behind.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>The wait before trying again while another instance publishes.</summary>
    public static readonly TimeSpan LockedRetryDelay = TimeSpan.FromSeconds(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IKafkaProducer _producer;
    private readonly OntologyPublicationSignal _signal;
    private readonly OntologyPublicationProgress _progress;
    private readonly ILogger<OntologyPublicationHostedService> _logger;

    /// <summary>Initializes a new instance of the <see cref="OntologyPublicationHostedService"/> class.</summary>
    /// <param name="scopeFactory">The factory for creating service scopes.</param>
    /// <param name="producer">The transactional producer, initialized at start.</param>
    /// <param name="signal">The signal raised after a change.</param>
    /// <param name="progress">Shows a failed cycle.</param>
    /// <param name="logger">The logger.</param>
    public OntologyPublicationHostedService(
        IServiceScopeFactory scopeFactory,
        IKafkaProducer producer,
        OntologyPublicationSignal signal,
        OntologyPublicationProgress progress,
        ILogger<OntologyPublicationHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _producer = producer;
        _signal = signal;
        _progress = progress;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Ontology publication started");
        await InitializeProducerAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await RunCycleAsync(stoppingToken))
                {
                    await Task.Delay(LockedRetryDelay, stoppingToken);
                    continue;
                }
                await _signal.WaitAsync(Interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
        _logger.LogInformation("Ontology publication stopped");
    }

    /// <summary>Initializes the producer; on failure, the first cycle that needs it tries again.</summary>
    /// <param name="ct">A cancellation token to stop waiting.</param>
    private async Task InitializeProducerAsync(CancellationToken ct)
    {
        try
        {
            // Off the start-up path: InitTransactions blocks until the broker answers.
            await Task.Run(_producer.Initialize, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Initializing the transactional producer failed; the next cycle tries again.");
        }
    }

    /// <summary>One cycle of <see cref="OntologiesPublisher.PublishAsync"/>; failures are logged.</summary>
    /// <param name="ct">A cancellation token to stop the cycle.</param>
    /// <returns>False if another instance was publishing.</returns>
    public async Task<bool> RunCycleAsync(CancellationToken ct)
    {
        try
        {
            // A fresh scope per cycle: the change tracker never outlives one cycle.
            using var scope = _scopeFactory.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<OntologiesPublisher>().PublishAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _progress.Failed();
            _logger.LogError(ex, "Publishing the ontologies failed; trying again next cycle.");
            return true;
        }
    }
}
