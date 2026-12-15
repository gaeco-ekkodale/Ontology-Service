// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Collections.Concurrent;
using Confluent.Kafka;
using Gaeco.Ontology.Projection.Internal;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Gaeco.Ontology.Projection.Tests;

/// <summary>The connection state of the reader's Kafka clients is logged on change, not per event.</summary>
public sealed class KafkaConnectionLogTests
{
    private readonly LevelLog _log = new();
    private readonly KafkaConnectionLog _connection;

    public KafkaConnectionLogTests() => _connection = new KafkaConnectionLog(_log, "app-test.ontology");

    [Fact]
    public void AllBrokersDown_ManyTimes_WarnsOnce_RecoveryInformsOnce()
    {
        for (var i = 0; i < 100; i++)
        {
            _connection.OnError(null!, new Error(ErrorCode.Local_AllBrokersDown, "1/1 brokers are down", false));
            _connection.OnError(null!, new Error(ErrorCode.Local_Transport, $"Connect to ipv4#172.25.0.{i}:29092 failed: Connection refused (after {i}ms in state CONNECT)", false));
        }
        _connection.Reachable();
        _connection.Reachable();

        Assert.Equal([LogLevel.Warning, LogLevel.Information], _log.Above(LogLevel.Debug));
    }

    [Fact]
    public void Reachable_WithoutLoss_LogsNothing()
    {
        _connection.Reachable();
        _connection.OnError(null!, new Error(ErrorCode.Local_Transport, "Disconnected", false));

        Assert.Empty(_log.Above(LogLevel.Debug));
    }

    [Fact]
    public void SecondLoss_AfterRecovery_WarnsAgain()
    {
        _connection.OnError(null!, new Error(ErrorCode.Local_AllBrokersDown, "1/1 brokers are down", false));
        _connection.Reachable();
        _connection.OnError(null!, new Error(ErrorCode.Local_AllBrokersDown, "1/1 brokers are down", false));

        Assert.Equal([LogLevel.Warning, LogLevel.Information, LogLevel.Warning], _log.Above(LogLevel.Debug));
    }

    [Fact]
    public void Fatal_IsAlwaysLogged()
    {
        _connection.OnError(null!, new Error(ErrorCode.Local_Fatal, "fenced", true));
        _connection.OnError(null!, new Error(ErrorCode.Local_Fatal, "fenced", true));

        Assert.Equal([LogLevel.Error, LogLevel.Error], _log.Above(LogLevel.Debug));
    }

    [Fact]
    public void LoginError_LoggedOnceUntilItsMessageChanges_NumbersAside()
    {
        for (var ms = 1; ms <= 50; ms++)
            _connection.OnError(null!, new Error(ErrorCode.Local_Authentication, $"Failed to acquire SASL OAUTHBEARER token: Failed to connect to keycloak-server:8080 after {ms} ms", false));
        _connection.OnError(null!, new Error(ErrorCode.TopicAuthorizationFailed, "Broker: Topic authorization failed", false));
        _connection.OnError(null!, new Error(ErrorCode.TopicAuthorizationFailed, "Broker: Topic authorization failed", false));

        Assert.Equal([LogLevel.Error, LogLevel.Error], _log.Above(LogLevel.Debug));
    }

    [Fact]
    public void LoginError_LoggedAgain_AfterRecovery()
    {
        var denied = new Error(ErrorCode.Local_Authentication, "Failed to acquire SASL OAUTHBEARER token", false);
        _connection.OnError(null!, denied);
        _connection.OnError(null!, new Error(ErrorCode.Local_AllBrokersDown, "1/1 brokers are down", false));
        _connection.Reachable();
        _connection.OnError(null!, denied);

        Assert.Equal([LogLevel.Error, LogLevel.Warning, LogLevel.Information, LogLevel.Error], _log.Above(LogLevel.Debug));
    }

    [Fact]
    public void OtherError_IsAWarning_OnceInARow()
    {
        _connection.OnError(null!, new Error(ErrorCode.UnknownTopicOrPart, "Broker: Unknown topic or partition", false));
        _connection.OnError(null!, new Error(ErrorCode.UnknownTopicOrPart, "Broker: Unknown topic or partition", false));

        Assert.Equal([LogLevel.Warning], _log.Above(LogLevel.Debug));
    }

    [Fact]
    public void Log_ConnectionFacilities_AreDebug_OthersByLevel()
    {
        _connection.OnLog(null!, new LogMessage("rdkafka#consumer-1", SyslogLevel.Error, "FAIL", "Connect failed"));
        _connection.OnLog(null!, new LogMessage("rdkafka#consumer-1", SyslogLevel.Error, "ERROR", "1/1 brokers are down"));
        _connection.OnLog(null!, new LogMessage("rdkafka#consumer-1", SyslogLevel.Error, "OIDC", "Failed to retrieve OIDC token"));
        _connection.OnLog(null!, new LogMessage("rdkafka#consumer-1", SyslogLevel.Warning, "GETPID", "retrying"));
        _connection.OnLog(null!, new LogMessage("rdkafka#consumer-1", SyslogLevel.Notice, "CONFWARN", "unused property"));
        _connection.OnLog(null!, new LogMessage("rdkafka#consumer-1", SyslogLevel.Info, "STATE", "up"));

        Assert.Equal([LogLevel.Debug, LogLevel.Debug, LogLevel.Debug, LogLevel.Warning, LogLevel.Information, LogLevel.Debug], _log.Levels);
    }

    /// <summary>Keeps the level of every log message.</summary>
    private sealed class LevelLog : ILogger
    {
        private readonly ConcurrentQueue<LogLevel> _levels = new();

        public List<LogLevel> Levels => [.. _levels];

        public List<LogLevel> Above(LogLevel level) => [.. _levels.Where(l => l > level)];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _levels.Enqueue(logLevel);
    }
}
