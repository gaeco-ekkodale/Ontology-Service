// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Gaeco.Ontology.Domain.Models;

/// <summary>
/// What the publication knows of a topic it writes: its id and its end after the last transaction
/// this service committed or read back. The topic has one partition and this service is its only
/// writer, so any other end means the topic changed without it.
/// </summary>
[Table("topic_position")]
public class TopicPosition
{
    /// <summary>Gets the name of the topic.</summary>
    [Key]
    [MaxLength(249)]
    [Column("topic")]
    public string Topic { get; private set; } = string.Empty;

    /// <summary>Gets the Kafka topic id, or null if the broker has none.</summary>
    [MaxLength(64)]
    [Column("topic_id")]
    public string? TopicId { get; private set; }

    /// <summary>Gets the end of the topic (its high watermark) as last recorded.</summary>
    [Column("next_offset")]
    public long NextOffset { get; private set; }

    /// <summary>Initializes a new instance of the <see cref="TopicPosition"/> class.</summary>
    /// <param name="topic">The name of the topic.</param>
    public TopicPosition(string topic)
    {
        Topic = topic;
    }

    /// <summary>Why the topic as the broker has it disagrees with this record, or null if it agrees.</summary>
    /// <param name="topicId">The id of the topic now, or null if the broker has none.</param>
    /// <param name="highWatermark">The offset the next message will get.</param>
    public string? Disagreement(string? topicId, long highWatermark) =>
        topicId != TopicId ? $"the topic was recreated (id {topicId ?? "none"}, recorded {TopicId ?? "none"})"
        : highWatermark < NextOffset ? $"the topic ends at {highWatermark}, before the recorded {NextOffset}: it lost messages"
        : highWatermark > NextOffset ? $"the topic ends at {highWatermark}, after the recorded {NextOffset}: it has records this service did not commit"
        : null;

    /// <summary>Records the topic as it was read back: its id and its end.</summary>
    /// <param name="topicId">The id of the topic, or null if the broker has none.</param>
    /// <param name="highWatermark">The offset the next message will get.</param>
    public void ReadBack(string? topicId, long highWatermark)
    {
        TopicId = topicId;
        NextOffset = highWatermark;
    }

    /// <summary>Records a committed transaction of <paramref name="messages"/> messages from <see cref="NextOffset"/> on.</summary>
    /// <param name="messages">The number of messages.</param>
    public void Committed(int messages)
    {
        // The commit marker takes the offset after the last message.
        NextOffset += messages + 1;
    }

    /// <remarks>Required by Entity Framework Core for materialization.</remarks>
    private TopicPosition()
    {
    }
}
