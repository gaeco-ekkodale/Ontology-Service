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
using Microsoft.Extensions.Configuration;
using Gaeco.Ontology.Api.Options;

namespace Gaeco.Ontology.Api.Tests.Options;

public class KeycloakOptionsTests
{
    private static KeycloakOptions Read(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var options = configuration.GetSection(KeycloakOptions.Keycloak).Get<KeycloakOptions>() ?? new KeycloakOptions();
        options.FallBackToVariables(configuration);
        return options;
    }

    private static List<ValidationResult> Validate(KeycloakOptions options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return results;
    }

    /// <summary>The AppOrchestrator sets the client as KEYCLOAK_CLIENT_ID and KEYCLOAK_CLIENT_SECRET.</summary>
    [Fact]
    public void TheClient_ComesFromTheAppOrchestratorsVariables()
    {
        var options = Read(new() { ["KEYCLOAK_CLIENT_ID"] = "core-ontology", ["KEYCLOAK_CLIENT_SECRET"] = "secret" });

        Assert.Equal(("core-ontology", "secret"), (options.ClientId, options.ClientSecret));
    }

    /// <summary><c>Keycloak:ClientId</c> and <c>Keycloak:ClientSecret</c> take precedence over the variables.</summary>
    [Fact]
    public void TheKeycloakSection_TakesPrecedence()
    {
        var options = Read(new()
        {
            ["KEYCLOAK_CLIENT_ID"] = "core-ontology",
            ["KEYCLOAK_CLIENT_SECRET"] = "secret",
            ["Keycloak:ClientId"] = "app-other",
            ["Keycloak:ClientSecret"] = "other-secret",
        });

        Assert.Equal(("app-other", "other-secret"), (options.ClientId, options.ClientSecret));
    }

    /// <summary>A missing client fails the start with the variables the AppOrchestrator sets.</summary>
    [Fact]
    public void Validation_NamesTheMissingVariables()
    {
        var results = Validate(Read(new() { ["Keycloak:ServerUrl"] = "http://keycloak", ["Keycloak:Realm"] = "gaeco" }));

        Assert.Contains(results, result => result.ErrorMessage!.StartsWith("KEYCLOAK_CLIENT_ID is not set") && result.ErrorMessage.Contains("AppOrchestrator"));
        Assert.Contains(results, result => result.ErrorMessage!.StartsWith("KEYCLOAK_CLIENT_SECRET is not set") && result.ErrorMessage.Contains("AppOrchestrator"));
    }

    [Fact]
    public void Validation_AcceptsACompleteClient()
    {
        var options = Read(new()
        {
            ["Keycloak:ServerUrl"] = "http://keycloak",
            ["Keycloak:Realm"] = "gaeco",
            ["Keycloak:AdminClientId"] = "core-platform-config",
            ["Keycloak:AdminRole"] = "admin",
            ["KEYCLOAK_CLIENT_ID"] = "core-ontology",
            ["KEYCLOAK_CLIENT_SECRET"] = "secret",
        });

        Assert.Empty(Validate(options));
    }
}
