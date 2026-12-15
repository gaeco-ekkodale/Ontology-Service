// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Ontology.Api.DTOs;

/// <summary>
/// How far the service is with publishing one stream of events, as sent over the progress hub.
/// The same message as the consumers of the platform send, so that clients handle both alike.
/// </summary>
/// <param name="Source">The stream: <c>ontologies</c>.</param>
/// <param name="Pending">
/// Ontologies of the current batch not published yet; 0 when the topic is up to date. While
/// <paramref name="Rereading"/>, the messages of the topic not read back yet.
/// </param>
/// <param name="Applied">
/// Events sent since nothing was last pending. While <paramref name="Rereading"/>, the messages read
/// back so far.
/// </param>
/// <param name="SubjectId">The ontology of the event sent or failed last, or <c>null</c>.</param>
/// <param name="Retrying">True while publishing keeps failing and is retried.</param>
/// <param name="Rereading">
/// True while the service reads its topic back, because the topic disagrees with what the service
/// recorded of it or nothing is recorded yet.
/// </param>
public sealed record PublicationProgressDto(
    string Source, long Pending, long Applied, string? SubjectId, bool Retrying, bool Rereading = false);
