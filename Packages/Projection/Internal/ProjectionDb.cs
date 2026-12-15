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
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>SQL through the service's DbContext, so that its logging, timeout and interceptors apply.</summary>
internal static class ProjectionDb
{
    /// <summary>
    /// Runs <paramref name="work"/> in a transaction of its own through the execution strategy, or in
    /// the DbContext's current one: a caller that opened a transaction keeps control over it.
    /// </summary>
    public static async Task<T> InTransactionAsync<T>(this DbContext db, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
            return await work(cancellationToken);

        // A failure rolls back the whole transaction; savepoints would only add round trips.
        var savepoints = db.Database.AutoSavepointsEnabled;
        db.Database.AutoSavepointsEnabled = false;
        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                try
                {
                    var result = await work(ct);
                    await transaction.CommitAsync(ct);
                    return result;
                }
                catch
                {
                    // What the failed attempt tracked was rolled back: a retry starts from the database.
                    db.ChangeTracker.Clear();
                    throw;
                }
            }, cancellationToken);
        }
        finally
        {
            db.Database.AutoSavepointsEnabled = savepoints;
        }
    }

    /// <inheritdoc cref="InTransactionAsync{T}"/>
    public static Task InTransactionAsync(this DbContext db, Func<CancellationToken, Task> work, CancellationToken cancellationToken) =>
        db.InTransactionAsync(async ct =>
        {
            await work(ct);
            return true;
        }, cancellationToken);

    /// <summary>The table of an entity, schema-qualified and quoted.</summary>
    /// <exception cref="InvalidOperationException">The entity is not mapped.</exception>
    public static string Table<T>(this DbContext db)
    {
        var entity = db.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} is not mapped; call {nameof(OntologyProjectionModelBuilderExtensions.ApplyOntologyProjection)} in OnModelCreating of {db.GetType().Name}.");
        return db.GetService<ISqlGenerationHelper>().DelimitIdentifier(entity.GetTableName()!, entity.GetSchema());
    }

    /// <summary>A parameter, <c>@name</c> in the SQL; arrays become PostgreSQL arrays.</summary>
    public static NpgsqlParameter Parameter(string name, object value) => new(name, value);

    /// <summary>A text parameter that may be null.</summary>
    public static NpgsqlParameter Text(string name, string? value) => new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };
}
