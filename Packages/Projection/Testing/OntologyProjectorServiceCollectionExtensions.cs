// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Projection.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gaeco.Ontology.Projection.Testing;

/// <summary>Registers <see cref="IOntologyProjector"/> in a service's tests.</summary>
public static class OntologyProjectorServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="IOntologyProjector"/> (scoped) for the projection in <typeparamref name="TDbContext"/>.
    /// For tests only: a service does not register it.
    /// </summary>
    /// <typeparam name="TDbContext">The DbContext passed to <see cref="OntologyProjectionServiceCollectionExtensions.AddOntologyProjection{TDbContext}"/>.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The projection is not registered for <typeparamref name="TDbContext"/>.</exception>
    public static IServiceCollection AddOntologyProjector<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!services.Any(d => d.ServiceType == typeof(OntologyProjector<TDbContext>)))
        {
            throw new InvalidOperationException(
                $"Call {nameof(OntologyProjectionServiceCollectionExtensions.AddOntologyProjection)}<{typeof(TDbContext).Name}> first.");
        }
        services.TryAddScoped<IOntologyProjector>(provider => provider.GetRequiredService<OntologyProjector<TDbContext>>());
        return services;
    }
}
