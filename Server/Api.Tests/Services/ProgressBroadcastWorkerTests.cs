// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Reflection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Gaeco.Ontology.Api.DTOs;
using Gaeco.Ontology.Api.Hubs;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Services.Publishing;

namespace Gaeco.Ontology.Api.Tests.Services;

public class ProgressBroadcastWorkerTests
{
    private readonly OntologyPublicationProgress _progress = new();
    private readonly IClientProxy _clients = Substitute.For<IClientProxy>();
    private readonly List<IReadOnlyList<PublicationProgressDto>> _sent = [];

    public ProgressBroadcastWorkerTests()
    {
        _clients.SendCoreAsync(ProgressHub.ProgressChangedEvent, Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (_sent)
                    _sent.Add((IReadOnlyList<PublicationProgressDto>)call.Arg<object?[]>()[0]!);
                return Task.CompletedTask;
            });
    }

    [Fact]
    public async Task ExecuteAsync_SendsWhenTheProgressReportsAChange()
    {
        await using var worker = await StartAsync();

        // Changed, but not reported: nothing is sent, nothing is compared on a timer.
        Unreported(() =>
        {
            _progress.BatchStarted(3);
            _progress.Sent("o-1");
        });
        await Task.Delay(ProgressBroadcastWorker.Interval * 3, TestContext.Current.CancellationToken);
        Assert.Empty(Sent());

        _progress.Unchanged();
        await WaitUntilAsync(() => Sent().Count == 1);
        await Task.Delay(ProgressBroadcastWorker.Interval * 3, TestContext.Current.CancellationToken);

        var sent = Assert.Single(Sent());
        Assert.Equal([new PublicationProgressDto("ontologies", 1, 1, "o-1", false)], sent);
    }

    [Fact]
    public async Task ExecuteAsync_ReportedWithoutVisibleChange_SendsNothing()
    {
        await using var worker = await StartAsync();

        // Nothing was failing or read back: reported, but the state is what was sent.
        _progress.BatchCompleted(failed: false);
        _progress.ReadBackEnded();
        await Task.Delay(ProgressBroadcastWorker.Interval * 2, TestContext.Current.CancellationToken);

        Assert.Empty(Sent());
    }

    [Fact]
    public async Task ExecuteAsync_ManyChanges_SendsAtMostOncePerInterval_AndTheLastState()
    {
        await using var worker = await StartAsync();

        _progress.BatchStarted(1000);
        var started = DateTime.UtcNow;
        for (var i = 0; i < 1000; i++)
        {
            _progress.Sent($"o-{i}");
            if (i % 100 == 0)
                await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        var elapsed = DateTime.UtcNow - started;
        await WaitUntilAsync(() => Sent().LastOrDefault()?[0].Applied == 1000);

        // The first change goes out at once, then at most one message per interval.
        Assert.True(Sent().Count <= 2 + (int)(elapsed / ProgressBroadcastWorker.Interval), $"{Sent().Count} messages in {elapsed}.");
        Assert.Equal(new PublicationProgressDto("ontologies", 0, 1000, "o-999", false), Sent()[^1][0]);
    }

    private async Task<RunningWorker> StartAsync()
    {
        var hub = Substitute.For<IHubContext<ProgressHub>>();
        hub.Clients.All.Returns(_clients);
        var worker = new ProgressBroadcastWorker(_progress, hub, NullLogger<ProgressBroadcastWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        return new RunningWorker(worker);
    }

    /// <summary>
    /// Changes the progress with its <see cref="OntologyPublicationProgress.Changed"/> handlers taken off,
    /// as there is no source that changes without reporting it.
    /// </summary>
    private void Unreported(Action change)
    {
        var handlers = typeof(OntologyPublicationProgress).GetField(nameof(OntologyPublicationProgress.Changed), BindingFlags.Instance | BindingFlags.NonPublic)!;
        var subscribed = handlers.GetValue(_progress);
        handlers.SetValue(_progress, null);
        try
        {
            change();
        }
        finally
        {
            handlers.SetValue(_progress, subscribed);
        }
    }

    private sealed class RunningWorker(ProgressBroadcastWorker worker) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await worker.StopAsync(CancellationToken.None);
    }

    private List<IReadOnlyList<PublicationProgressDto>> Sent()
    {
        lock (_sent)
            return [.. _sent];
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}
