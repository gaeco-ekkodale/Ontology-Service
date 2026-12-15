// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text.RegularExpressions;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace Gaeco.Ontology.Projection.Internal;

/// <summary>
/// The error and log handler of the Kafka clients of one reader: logs the state of the connection
/// rather than each event. librdkafka reports a lost broker for every attempt and every connection of
/// a client and reconnects by itself.
/// </summary>
/// <remarks>
/// Unreachable on <see cref="ErrorCode.Local_AllBrokersDown"/>: one warning. Reachable again on
/// <see cref="Reachable"/>, which the reader calls when the broker answered: one information. Fatal
/// errors are always logged; any other error once until its message changes or the broker is reached
/// again. Thread-safe: librdkafka calls the handlers on its own threads.
/// </remarks>
internal sealed partial class KafkaConnectionLog(ILogger logger, string client)
{
    /// <summary>The log facilities of connection attempts and of errors the error handler gets as well.</summary>
    private static readonly HashSet<string> ConnectionFacilities = new(StringComparer.Ordinal) { "FAIL", "ERROR", "OIDC" };

    private readonly Lock _lock = new();

    /// <summary>1 while the client has lost every broker.</summary>
    private int _unreachable;

    /// <summary>The last error logged, with numbers left out; null again once the broker is reached.</summary>
    private string? _lastError;

    /// <summary>The error handler (<c>SetErrorHandler</c>) of every client of the reader.</summary>
    public void OnError(IClient _, Error error)
    {
        if (error.IsFatal)
        {
            logger.LogError("Kafka client {Client} failed fatally: {Reason} ({Code}).", client, error.Reason, error.Code);
            return;
        }
        if (error.Code == ErrorCode.Local_AllBrokersDown)
        {
            if (Interlocked.Exchange(ref _unreachable, 1) == 0)
                logger.LogWarning("Kafka is unreachable for {Client}: {Reason}. librdkafka reconnects by itself; the next answer from the broker is logged.", client, error.Reason);
            else
                LogDebug(error);
            return;
        }
        if (IsReconnecting(error.Code))
        {
            LogDebug(error);
            return;
        }

        var key = $"{(int)error.Code}:{Numbers().Replace(error.Reason, "#")}";
        lock (_lock)
        {
            if (key == _lastError)
            {
                LogDebug(error);
                return;
            }
            _lastError = key;
        }
        logger.Log(IsDenied(error.Code) ? LogLevel.Error : LogLevel.Warning, "Kafka client {Client}: {Reason} ({Code}).", client, error.Reason, error.Code);
    }

    /// <summary>The log handler (<c>SetLogHandler</c>) of every client of the reader.</summary>
    public void OnLog(IClient _, LogMessage message)
    {
        var level = ConnectionFacilities.Contains(message.Facility) ? LogLevel.Debug : LevelOf(message.Level);
        if (logger.IsEnabled(level))
            logger.Log(level, "librdkafka {Client} {Facility}: {Message}", client, message.Facility, message.Message);
    }

    /// <summary>The broker answered a client of the reader: a message, the end of a partition or an admin request.</summary>
    public void Reachable()
    {
        if (Volatile.Read(ref _unreachable) == 0 || Interlocked.Exchange(ref _unreachable, 0) == 0)
            return;
        lock (_lock)
            _lastError = null;
        logger.LogInformation("{Client} reaches Kafka again.", client);
    }

    /// <summary>Errors of one connection or request, after which librdkafka connects again by itself.</summary>
    internal static bool IsReconnecting(ErrorCode code) =>
        code is ErrorCode.Local_Transport or ErrorCode.Local_Resolve or ErrorCode.Local_TimedOut
            or ErrorCode.NetworkException or ErrorCode.BrokerNotAvailable;

    /// <summary>The login failed or the broker's ACLs deny the client.</summary>
    internal static bool IsDenied(ErrorCode code) =>
        code is ErrorCode.Local_Authentication or ErrorCode.SaslAuthenticationFailed
            or ErrorCode.TopicAuthorizationFailed or ErrorCode.GroupAuthorizationFailed
            or ErrorCode.ClusterAuthorizationFailed or ErrorCode.TransactionalIdAuthorizationFailed;

    internal static LogLevel LevelOf(SyslogLevel level) => level switch
    {
        SyslogLevel.Emergency or SyslogLevel.Alert or SyslogLevel.Critical or SyslogLevel.Error => LogLevel.Error,
        SyslogLevel.Warning => LogLevel.Warning,
        SyslogLevel.Notice => LogLevel.Information,
        _ => LogLevel.Debug,
    };

    private void LogDebug(Error error)
    {
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Kafka client {Client}: {Reason} ({Code}).", client, error.Reason, error.Code);
    }

    /// <summary>Numbers in a reason, e.g. a duration or an address, which change from one attempt to the next.</summary>
    [GeneratedRegex("[0-9]+")]
    private static partial Regex Numbers();
}
