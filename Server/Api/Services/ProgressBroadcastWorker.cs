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
using Microsoft.AspNetCore.SignalR;
using Gaeco.Ontology.Api.Hubs;
using Gaeco.Ontology.Api.Services.Publishing;

namespace Gaeco.Ontology.Api.Services;

/// <summary>
/// Sends the <see cref="OntologyPublicationProgress"/> to all clients when it changed
/// (<see cref="OntologyPublicationProgress.Changed"/>), at most once per <see cref="Interval"/>.
/// </summary>
/// <remarks>
/// A change only wakes the worker; a batch changes the progress once per event, and the clients only
/// need to see the count move. After a message the worker waits the interval and then sends the
/// latest state if anything changed meanwhile.
/// </remarks>
public class ProgressBroadcastWorker(
    OntologyPublicationProgress progress,
    IHubContext<ProgressHub> hub,
    ILogger<ProgressBroadcastWorker> logger) : BackgroundService
{
    /// <summary>The shortest time between two messages.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // One pending wake-up is enough: the worker sends the latest state.
        var changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
        void OnChanged(object? sender, EventArgs e) => changed.Writer.TryWrite(true);

        var sent = progress.Snapshot();
        progress.Changed += OnChanged;
        try
        {
            while (true)
            {
                await changed.Reader.ReadAsync(stoppingToken);
                var current = progress.Snapshot();
                if (current.SequenceEqual(sent))
                    continue;
                try
                {
                    await hub.Clients.All.SendAsync(ProgressHub.ProgressChangedEvent, current, stoppingToken);
                    sent = current;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Sent with the next change, as the state still differs.
                    logger.LogError(ex, "Sending the publication progress failed.");
                }
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown.
        }
        finally
        {
            progress.Changed -= OnChanged;
        }
    }
}
