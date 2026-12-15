// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using DotNet.Testcontainers.Builders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Services.Publishing;
using Gaeco.Ontology.Domain.Repositories;
using Gaeco.Ontology.Infrastructure.Repositories;
using Testcontainers.PostgreSql;

namespace Gaeco.Ontology.Infrastructure.Tests;

/// <summary>A PostgreSQL container with the service's migrated schema, shared by the tests of a class.</summary>
public class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string ConnectionString { get; private set; } = null!;

    /// <summary>Why the tests are skipped, or null.</summary>
    public string? SkipReason { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            // Memory is capped: other test runs share the host.
            _container = new PostgreSqlBuilder("postgres:18")
                .WithCreateParameterModifier(p => (p.HostConfig ??= new()).Memory = 512L * 1024 * 1024)
                .Build();
            await _container.StartAsync();
        }
        catch (DockerUnavailableException ex)
        {
            // Only a missing Docker skips; a container that fails to start fails the tests.
            SkipReason = $"Docker is not available: {ex.Message}";
            return;
        }
        ConnectionString = _container.GetConnectionString();

        await using var context = CreateContext();
        await context.Database.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
            await _container.DisposeAsync();
    }

    /// <summary>A fresh DbContext on the container, e.g. to read what a test left behind.</summary>
    public OntologyDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<OntologyDbContext>().UseNpgsql(ConnectionString).Options);

    /// <summary>
    /// Empties the ontologies, the publication state and the topic record unless
    /// <paramref name="keepData"/>, then builds the services with the real repositories, the ontology
    /// files in <paramref name="storage"/>.
    /// </summary>
    /// <param name="storage">The object storage.</param>
    /// <param name="configure">Adds or replaces services, e.g. a fake producer.</param>
    /// <param name="keepData">Whether to keep the data, as a restarted service does.</param>
    public async Task<ServiceProvider> CreateServicesAsync(InMemoryStorage storage, Action<IServiceCollection>? configure = null, bool keepData = false)
    {
        if (SkipReason is not null)
            Assert.Skip(SkipReason);
        if (!keepData)
        {
            await using var context = CreateContext();
            await context.Database.ExecuteSqlRawAsync("TRUNCATE ontology, ontology_publication, topic_position");
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddDbContext<OntologyDbContext>(o => o.UseNpgsql(ConnectionString));
        services.AddScoped<IOntologyMetadataRepository, OntologyMetadataRepository>();
        services.AddScoped<IOntologyPublicationRepository, OntologyPublicationRepository>();
        services.AddSingleton<IOntologyStorageRepository>(storage);
        services.AddSingleton<OntologyPublicationSignal>();
        services.AddSingleton<OntologyTopicCheck>();
        services.AddSingleton<OntologyPublicationProgress>();
        services.AddScoped<OntologyAppService>();
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
