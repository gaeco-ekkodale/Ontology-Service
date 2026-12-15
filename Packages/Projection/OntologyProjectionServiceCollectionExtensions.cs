// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Confluent.Kafka;
using Gaeco.Ontology.Projection.Internal;
using Gaeco.Ontology.Projection.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Gaeco.Ontology.Contracts;

namespace Gaeco.Ontology.Projection;

/// <summary>Registers the ontology projection.</summary>
public static class OntologyProjectionServiceCollectionExtensions
{
    /// <summary>
    /// Keeps a projection of the gaeco ontologies in <typeparamref name="TDbContext"/>: the reader of
    /// <see cref="OntologyTopics.Ontologies"/> as a hosted service, <see cref="IOntologyCatalog"/> and
    /// <see cref="IOntologyQueries"/> (scoped) and <see cref="IOntologyProjectionProgress"/> (singleton).
    /// Tests add <see cref="IOntologyProjector"/> with
    /// <see cref="OntologyProjectorServiceCollectionExtensions.AddOntologyProjector{TDbContext}"/>. One
    /// projection per service, and one running reader per database.
    /// </summary>
    /// <typeparam name="TDbContext">The service's DbContext on PostgreSQL; it calls <see cref="OntologyProjectionModelBuilderExtensions.ApplyOntologyProjection"/>.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets <see cref="OntologyProjectionOptions.ConsumerGroup"/> and <see cref="OntologyProjectionOptions.BootstrapServers"/>.</param>
    /// <returns>The service collection, for chaining.</returns>
    /// <exception cref="ArgumentException">A required option is missing.</exception>
    /// <exception cref="InvalidOperationException">The projection is registered already.</exception>
    public static IServiceCollection AddOntologyProjection<TDbContext>(this IServiceCollection services, Action<OntologyProjectionOptions> configure)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new OntologyProjectionOptions();
        configure(options);
        if (string.IsNullOrWhiteSpace(options.ConsumerGroup))
            throw new ArgumentException($"{nameof(OntologyProjectionOptions.ConsumerGroup)} is required, e.g. \"app-my-service.ontology\".", nameof(configure));
        if (string.IsNullOrWhiteSpace(options.BootstrapServers))
            throw new ArgumentException($"{nameof(OntologyProjectionOptions.BootstrapServers)} is required: pass the Kafka address from the service's own Kafka settings.", nameof(configure));
        if (services.Any(d => d.ServiceType == typeof(IOptions<OntologyProjectionOptions>)))
            throw new InvalidOperationException($"{nameof(AddOntologyProjection)} was already called; a service keeps one ontology projection.");

        services.AddSingleton(Options.Create(options));
        services.AddScoped<OntologyProjector<TDbContext>>();
        services.AddScoped<IOntologyCatalog, OntologyCatalog<TDbContext>>();
        services.AddScoped<IOntologyQueries, OntologyQueries<TDbContext>>();
        services.AddSingleton<OntologyProjectionProgressTracker>();
        services.AddSingleton<IOntologyProjectionProgress>(provider => provider.GetRequiredService<OntologyProjectionProgressTracker>());
        services.AddHostedService<OntologyProjectionConsumer<TDbContext>>();
        return services;
    }

    /// <summary>
    /// Adds a scoped <see cref="IOntologyProjectionHandler"/>, called with what each batch changed inside
    /// its transaction. Handlers run in registration order.
    /// </summary>
    /// <typeparam name="THandler">The handler.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddOntologyProjectionHandler<THandler>(this IServiceCollection services)
        where THandler : class, IOntologyProjectionHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOntologyProjectionHandler, THandler>());
        return services;
    }
}

/// <summary>The settings of the ontology projection.</summary>
public sealed class OntologyProjectionOptions
{
    /// <summary>
    /// The Kafka consumer group and client id, e.g. <c>"app-my-service.ontology"</c>. The reader commits
    /// its position there for monitoring only; the checkpoint stores it as information.
    /// </summary>
    public string? ConsumerGroup { get; set; }

    /// <summary>The Kafka bootstrap servers, from the service's own Kafka settings.</summary>
    public string? BootstrapServers { get; set; }

    /// <summary>
    /// Optional: adds the service's settings to the reader's consumer, e.g. the login. The settings of
    /// the reading rules (bootstrap servers, group and client id, isolation level, offset reset, offset
    /// store, auto commit, partition EOF, fetch wait and backoff) are applied after it, so it cannot
    /// change them.
    /// </summary>
    public Action<ClientConfig>? ConfigureKafka { get; set; }
}
