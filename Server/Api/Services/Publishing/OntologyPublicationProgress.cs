// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Api.DTOs;

namespace Gaeco.Ontology.Api.Services.Publishing;

/// <summary>
/// How far <see cref="OntologiesPublisher"/> got with the ontologies that differ from the topic, for
/// the progress hub.
/// </summary>
/// <remarks>
/// A batch counts the candidates at its start: the ontologies whose file changed since they were
/// published and the keys to delete. A candidate whose body turns out unchanged is no longer pending,
/// but not counted as sent.
/// </remarks>
public sealed class OntologyPublicationProgress
{
    /// <summary>The stream in <see cref="PublicationProgressDto.Source"/>.</summary>
    public const string Source = "ontologies";

    private readonly Lock _lock = new();
    private long _pending;
    private long _sent;
    private string? _ontologyId;
    private bool _retrying;
    // Reading the topic back: the messages read and where the read stops.
    private bool _readingBack;
    private long _read;
    private long _end;

    /// <summary>
    /// Raised after <see cref="Current"/> changed, on the thread that changed it: a handler returns at
    /// once and does not throw.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>The current state.</summary>
    public PublicationProgressDto Current
    {
        get
        {
            lock (_lock)
                return _readingBack
                    ? new(Source, Math.Max(0, _end - _read), _read, null, _retrying, Rereading: true)
                    : new(Source, _pending, _sent, _ontologyId, _retrying);
        }
    }

    /// <summary>The current state of every stream, as the progress hub sends it.</summary>
    public IReadOnlyList<PublicationProgressDto> Snapshot() => [Current];

    /// <summary>A batch starts.</summary>
    /// <param name="pending">The candidates of the batch.</param>
    public void BatchStarted(long pending)
    {
        lock (_lock)
        {
            // The count starts over once nothing was pending.
            if (_pending == 0 && pending > 0)
                _sent = 0;
            _pending = pending;
        }
        OnChanged();
    }

    /// <summary>An event was acknowledged.</summary>
    /// <param name="ontologyId">The key of the event.</param>
    public void Sent(string ontologyId)
    {
        lock (_lock)
        {
            _sent++;
            _pending = Math.Max(0, _pending - 1);
            _ontologyId = ontologyId;
        }
        OnChanged();
    }

    /// <summary>The topic is read back up to <paramref name="end"/>.</summary>
    /// <param name="end">The offset the read stops at.</param>
    public void ReadingBack(long end)
    {
        lock (_lock)
        {
            _readingBack = true;
            _read = 0;
            _end = end;
        }
        OnChanged();
    }

    /// <summary>The message at <paramref name="offset"/> was read back.</summary>
    /// <param name="offset">Its offset.</param>
    public void Read(long offset)
    {
        lock (_lock)
            _read = offset + 1;
        OnChanged();
    }

    /// <summary>Reading the topic back is over, done or failed.</summary>
    public void ReadBackEnded()
    {
        lock (_lock)
            _readingBack = false;
        OnChanged();
    }

    /// <summary>A candidate needed no event: its body is the one the topic holds.</summary>
    public void Unchanged()
    {
        lock (_lock)
            _pending = Math.Max(0, _pending - 1);
        OnChanged();
    }

    /// <summary>An ontology or the whole batch failed; the next cycle tries again.</summary>
    /// <param name="ontologyId">The ontology that failed, or <c>null</c> if the batch failed.</param>
    public void Failed(string? ontologyId = null)
    {
        lock (_lock)
        {
            _retrying = true;
            _ontologyId = ontologyId ?? _ontologyId;
        }
        OnChanged();
    }

    /// <summary>A batch is committed.</summary>
    /// <param name="failed">Whether an ontology of the batch failed; it stays pending.</param>
    public void BatchCompleted(bool failed)
    {
        lock (_lock)
            _retrying = failed;
        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
