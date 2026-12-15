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

namespace Gaeco.Ontology.Api.Options;

/// <summary>
/// Provides a class to manage connection information for keycloak.
/// </summary>
public class KeycloakOptions
{
    public const string Keycloak = "Keycloak";

    /// <summary>
    /// Keycloak server url.
    /// </summary>
    [Required]
    public string ServerUrl { get; set; }

    /// <summary>
    /// Realm used in the connection.
    /// </summary>
    [Required]
    public string Realm { get; set; }

    /// <summary>
    /// Url to the realm.
    /// </summary>
    [Required]
    public string RealmUrl => $"{ServerUrl}/realms/{Realm}";

    /// <summary>
    /// The realm client whose roles decide who is an admin: the client the PluginHost exchanges the
    /// token of the PlatformConfig client for (<c>core-platform-config</c>).
    /// </summary>
    [Required]
    public string AdminClientId { get; set; } = string.Empty;

    /// <summary>
    /// The client role of an admin; only admins upload, replace, check and delete ontologies.
    /// </summary>
    [Required]
    public string AdminRole { get; set; } = string.Empty;

    /// <summary>The variable with the service's client id, set by the AppOrchestrator per container.</summary>
    public const string ClientIdVariable = "KEYCLOAK_CLIENT_ID";

    /// <summary>The variable with the secret of the client in <see cref="ClientIdVariable"/>.</summary>
    public const string ClientSecretVariable = "KEYCLOAK_CLIENT_SECRET";

    /// <summary>
    /// The service's own client (<c>core-ontology</c>): the audience an access token must name in <c>aud</c>, and
    /// the login to Kafka. <c>Keycloak:ClientId</c>, else <see cref="ClientIdVariable"/>.
    /// </summary>
    [Required(ErrorMessage = $"{ClientIdVariable} is not set: the service's Keycloak client, which the AppOrchestrator sets.")]
    public string? ClientId { get; set; }

    /// <summary>The secret of <see cref="ClientId"/>: <c>Keycloak:ClientSecret</c>, else <see cref="ClientSecretVariable"/>.</summary>
    [Required(ErrorMessage = $"{ClientSecretVariable} is not set: the secret of the service's Keycloak client, which the AppOrchestrator sets.")]
    public string? ClientSecret { get; set; }

    /// <summary>Takes <see cref="ClientId"/> and <see cref="ClientSecret"/> from the AppOrchestrator's variables where they are not configured.</summary>
    public void FallBackToVariables(IConfiguration configuration)
    {
        if (string.IsNullOrEmpty(ClientId))
            ClientId = configuration[ClientIdVariable];
        if (string.IsNullOrEmpty(ClientSecret))
            ClientSecret = configuration[ClientSecretVariable];
    }
}