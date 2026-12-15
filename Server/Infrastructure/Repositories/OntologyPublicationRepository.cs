// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Microsoft.EntityFrameworkCore;
using Gaeco.Ontology.Domain.Repositories;

namespace Gaeco.Ontology.Infrastructure.Repositories;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

/// <summary>The publication state in PostgreSQL.</summary>
public class OntologyPublicationRepository : IOntologyPublicationRepository
{
    /// <summary>The key of the PostgreSQL advisory lock of the publication ("ONPUBLSH").</summary>
    internal const long PublishingLockKey = 0x4F4E_5055_424C_5348;

    private readonly OntologyDbContext _context;

    /// <summary>Initializes a new instance of the <see cref="OntologyPublicationRepository"/> class.</summary>
    /// <param name="context">The database context.</param>
    public OntologyPublicationRepository(OntologyDbContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A session-level PostgreSQL advisory lock on a connection kept open until the result is disposed.
    /// The lock is held across several transactions; if the connection breaks, PostgreSQL releases it,
    /// and the next command of the holder fails.
    /// </remarks>
    public async Task<IAsyncDisposable?> TryLockPublishingAsync(CancellationToken ct = default)
    {
        await _context.Database.OpenConnectionAsync(ct);
        try
        {
            if (await _context.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock({PublishingLockKey}) AS \"Value\"").SingleAsync(ct))
                return new PublishingLock(_context);
        }
        catch
        {
            await _context.Database.CloseConnectionAsync();
            throw;
        }
        await _context.Database.CloseConnectionAsync();
        return null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Ontology>> GetOntologiesAsync(CancellationToken ct = default) =>
        await _context.Ontologies.AsNoTracking().ToListAsync(ct);

    /// <inheritdoc />
    public Task<Dictionary<Guid, OntologyPublication>> GetPublicationsAsync(CancellationToken ct = default) =>
        _context.OntologyPublications.ToDictionaryAsync(p => p.OntologyId, ct);

    /// <inheritdoc />
    public Task<TopicPosition?> GetPositionAsync(string topic, CancellationToken ct = default) =>
        _context.TopicPositions.SingleOrDefaultAsync(p => p.Topic == topic, ct);

    /// <inheritdoc />
    public void Add(OntologyPublication publication) => _context.OntologyPublications.Add(publication);

    /// <inheritdoc />
    public void Add(TopicPosition position) => _context.TopicPositions.Add(position);

    /// <inheritdoc />
    public void Remove(OntologyPublication publication) => _context.OntologyPublications.Remove(publication);

    /// <inheritdoc />
    public Task SaveChangesAsync(CancellationToken ct = default) => _context.SaveChangesAsync(ct);

    /// <summary>Releases the advisory lock and closes the connection that holds it.</summary>
    private sealed class PublishingLock(OntologyDbContext context) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({PublishingLockKey})");
            }
            finally
            {
                // If the unlock failed, a broken connection has lost the lock already; a pooled one loses it
                // with Npgsql's reset (DISCARD ALL) when it is used next.
                await context.Database.CloseConnectionAsync();
            }
        }
    }
}
