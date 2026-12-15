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
using Confluent.Kafka;
using Gaeco.Ontology.Projection.Internal;
using Xunit;
using Gaeco.Ontology.Contracts;

namespace Gaeco.Ontology.Projection.Tests;

/// <summary>What the reader takes into a batch from what the client has fetched already.</summary>
public sealed class OntologyProjectionReadBatchTests
{
    [Fact]
    public void ReadBatch_AnErrorBehindTheMessages_EndsTheBatchAndIsReturned()
    {
        var consumer = QueuedConsumer.Create(out var queue);
        var error = new ConsumeException(new ConsumeResult<byte[], byte[]>(), new Error(ErrorCode.Local_AutoOffsetReset));
        queue.Enqueue(Result(1));
        queue.Enqueue(error);
        queue.Enqueue(Result(2));

        var (batch, eof, read) = OntologyProjectionConsumer<SampleDbContext>.ReadBatch(consumer, Result(0));

        Assert.Equal([0L, 1L], batch.Select(r => r.Offset.Value));
        Assert.Null(eof);
        Assert.Same(error, read);
    }

    private static ConsumeResult<string?, byte[]?> Result(long offset) => new()
    {
        TopicPartitionOffset = new TopicPartitionOffset(OntologyTopics.Ontologies, 0, offset),
        Message = new Message<string?, byte[]?> { Key = "key", Value = [1] },
    };

    /// <summary>A consumer whose <c>Consume</c> hands out queued results and throws queued errors; no other member is used.</summary>
    public class QueuedConsumer : DispatchProxy
    {
        private readonly Queue<object> _queue = new();

        public static IConsumer<string?, byte[]?> Create(out Queue<object> queue)
        {
            var consumer = DispatchProxy.Create<IConsumer<string?, byte[]?>, QueuedConsumer>();
            queue = ((QueuedConsumer)(object)consumer)._queue;
            return consumer;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IConsumer<string, byte[]>.Consume))
                throw new NotSupportedException(targetMethod?.Name);
            if (!_queue.TryDequeue(out var next))
                return null;
            return next is ConsumeException ex ? throw ex : next;
        }
    }
}
