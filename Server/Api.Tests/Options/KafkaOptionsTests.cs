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
using Gaeco.Ontology.Api.Options;

namespace Gaeco.Ontology.Api.Tests.Options;

public class KafkaOptionsTests
{
    private static KafkaOptions Kafka() => new() { Address = "broker:29092", TokenEndpoint = "http://keycloak/token" };

    private static KeycloakOptions Client() => new() { ClientId = "core-ontology", ClientSecret = "secret" };

    /// <summary>
    /// The broker takes the access token of the service's Keycloak client; the scope "kafka" adds the
    /// audience the broker requires.
    /// </summary>
    [Fact]
    public void ApplyLogin_LogsInWithTheKeycloakClient()
    {
        var config = new ConsumerConfig();

        Kafka().ApplyLogin(config, Client());

        Assert.Equal(SecurityProtocol.SaslPlaintext, config.SecurityProtocol);
        Assert.Equal(SaslMechanism.OAuthBearer, config.SaslMechanism);
        Assert.Equal(SaslOauthbearerMethod.Oidc, config.SaslOauthbearerMethod);
        Assert.Equal(("core-ontology", "secret", "http://keycloak/token", "kafka"),
            (config.SaslOauthbearerClientId, config.SaslOauthbearerClientSecret, config.SaslOauthbearerTokenEndpointUrl, config.SaslOauthbearerScope));
    }

    /// <summary>Without a client id (a test broker without login) nothing is added.</summary>
    [Fact]
    public void ApplyLogin_WithoutClientId_AddsNothing()
    {
        var config = new ConsumerConfig();

        Kafka().ApplyLogin(config, new KeycloakOptions());

        Assert.Null(config.SecurityProtocol);
    }

    /// <summary>The broker lets an app use only the consumer groups that start with its client id and a dot.</summary>
    [Fact]
    public void ConsumerGroup_StartsWithTheClientId()
    {
        Assert.Equal("core-ontology.topic-reader", KafkaOptions.ConsumerGroup(Client(), "topic-reader"));
    }

    /// <summary>The writer and the fixed transactional id follow the Keycloak client.</summary>
    [Fact]
    public void SourceAndTransactionalId_FollowTheClientId()
    {
        var other = new KeycloakOptions { ClientId = "app-other" };

        Assert.Equal(("app-other", "app-other.ontologies"), (KafkaOptions.Source(other), KafkaOptions.TransactionalId(other)));
        Assert.Equal(("core-ontology", "core-ontology.ontologies"),
            (KafkaOptions.Source(new KeycloakOptions()), KafkaOptions.TransactionalId(new KeycloakOptions())));
    }

    /// <summary>librdkafka's buffers are bounded: a few MB fetched and queued instead of up to 64 MB and 1 GB.</summary>
    [Fact]
    public void LimitBuffers_BoundsWhatLibrdkafkaHolds()
    {
        var producer = new ProducerConfig();
        var consumer = new ConsumerConfig();

        KafkaOptions.LimitBuffers(producer);
        KafkaOptions.LimitBuffers(consumer);

        Assert.Equal((16 * 1024, 10_000), (producer.QueueBufferingMaxKbytes, producer.QueueBufferingMaxMessages));
        Assert.Equal((4 * 1024 * 1024, 4 * 1024 * 1024, 4 * 1024), (consumer.FetchMaxBytes, consumer.MaxPartitionFetchBytes, consumer.QueuedMaxMessagesKbytes));
    }
}
