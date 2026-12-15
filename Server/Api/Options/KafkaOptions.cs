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
using Confluent.Kafka;

namespace Gaeco.Ontology.Api.Options;

/// <summary>
/// Kafka configuration. Only the broker address and the token endpoint differ between environments, so
/// they are the only settings; the login is the service's Keycloak client (<see cref="KeycloakOptions"/>).
/// The topic this service publishes is its own contract and fixed in code (see
/// <see cref="Gaeco.Ontology.Contracts.OntologyTopics"/>), as are the producer settings.
/// </summary>
public class KafkaOptions
{
    /// <summary>
    /// The name of the configuration section for Kafka settings.
    /// </summary>
    public const string SectionName = "Kafka";

    /// <summary>
    /// Gets or sets the Kafka broker address.
    /// </summary>
    [Required]
    public required string Address { get; set; }

    /// <summary>The Keycloak token endpoint: <c>&lt;keycloak&gt;/realms/&lt;realm&gt;/protocol/openid-connect/token</c>.</summary>
    [Required]
    public string? TokenEndpoint { get; set; }

    /// <summary>The client id without a login, e.g. against a test broker.</summary>
    public const string DefaultClientId = "core-ontology";

    /// <summary>
    /// A consumer group of the service: the Keycloak client id, a dot and the name. The broker lets the
    /// service use only the consumer groups starting with its client id.
    /// </summary>
    public static string ConsumerGroup(KeycloakOptions client, string name) => $"{client.ClientId}.{name}";

    /// <summary>The writer in the <c>ce_source</c> header: the Keycloak client id.</summary>
    public static string Source(KeycloakOptions client) =>
        string.IsNullOrEmpty(client.ClientId) ? DefaultClientId : client.ClientId;

    /// <summary>
    /// The one fixed <c>transactional.id</c> of the ontology topic's producer, in the prefix the
    /// broker grants the client: <c>core-ontology.ontologies</c>.
    /// </summary>
    public static string TransactionalId(KeycloakOptions client) => $"{Source(client)}.ontologies";

    /// <summary>
    /// Adds the login to the broker: an access token of the service's Keycloak client with the scope
    /// "kafka". Without a client id nothing is added (e.g. a test broker without login).
    /// </summary>
    public void ApplyLogin(ClientConfig config, KeycloakOptions client)
    {
        if (string.IsNullOrEmpty(client.ClientId))
            return;

        config.SecurityProtocol = SecurityProtocol.SaslPlaintext;
        config.SaslMechanism = SaslMechanism.OAuthBearer;
        config.SaslOauthbearerMethod = SaslOauthbearerMethod.Oidc;
        config.SaslOauthbearerTokenEndpointUrl = TokenEndpoint;
        config.SaslOauthbearerClientId = client.ClientId;
        config.SaslOauthbearerClientSecret = client.ClientSecret;
        config.SaslOauthbearerScope = "kafka";
    }

    /// <summary>
    /// The most a producer queues before the broker has it, in KB; librdkafka allows 1 GB. Larger
    /// than the producer's <c>message.max.bytes</c> (10 MB), so the largest message still fits. The
    /// publication awaits every message, so the queue holds one at a time anyway.
    /// </summary>
    public const int QueueBufferingMaxKbytes = 16 * 1024;

    /// <summary>The most messages a producer queues; librdkafka allows 100,000.</summary>
    public const int QueueBufferingMaxMessages = 10_000;

    /// <summary>
    /// The most a consumer fetches at once, per partition and in all. A message larger than this
    /// still arrives whole: the broker sends the first batch of a fetch however large it is.
    /// </summary>
    public const int FetchMaxBytes = 4 * 1024 * 1024;

    /// <summary>The most a consumer keeps fetched ahead, in KB; librdkafka would prefetch up to 64 MB.</summary>
    public const int QueuedMaxMessagesKbytes = 4 * 1024;

    /// <summary>Bounds the memory librdkafka keeps for a producer: what waits to be sent.</summary>
    public static void LimitBuffers(ProducerConfig config)
    {
        config.QueueBufferingMaxKbytes = QueueBufferingMaxKbytes;
        config.QueueBufferingMaxMessages = QueueBufferingMaxMessages;
    }

    /// <summary>Bounds the memory librdkafka keeps for a consumer: what it fetches at once and ahead.</summary>
    public static void LimitBuffers(ConsumerConfig config)
    {
        config.MaxPartitionFetchBytes = FetchMaxBytes;
        config.FetchMaxBytes = FetchMaxBytes;
        config.QueuedMaxMessagesKbytes = QueuedMaxMessagesKbytes;
    }
}
