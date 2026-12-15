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
using Microsoft.Extensions.Options;
using Gaeco.Ontology.Infrastructure;

namespace Gaeco.Ontology.Api.Extensions;

/// <summary>
/// Extensions for data access related operations such as Entity Framework Core, Dapper, or other ORMs.
/// Configure your DbContexts, repository interfaces, and their implementations here.
/// </summary>
public static class DataAccessExtensions
{
    public static void AddPostgres(this IServiceCollection services)
    {
        services.AddDbContext<OntologyDbContext>((provider, builder) =>
        {
            var postgresOptions = provider.GetRequiredService<IOptions<PostgresOptions>>().Value;

            builder.UseNpgsql(
                $"Host={postgresOptions.Host};" +
                $"Port={postgresOptions.Port};" +
                $"Database={postgresOptions.Database};" +
                $"Username={postgresOptions.User};" +
                $"Password={postgresOptions.Password};" +
                // The .NET 10 (Ubuntu) runtime image has no libgssapi_krb5; without this Npgsql 10 tries GSS
                // encryption first and logs an error on every connection.
                "GSS Encryption Mode=Disable");
        }, ServiceLifetime.Scoped, ServiceLifetime.Scoped);
    }
}