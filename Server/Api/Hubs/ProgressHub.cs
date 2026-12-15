// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Microsoft.AspNetCore.SignalR;
using Gaeco.Ontology.Api.Services.Publishing;

namespace Gaeco.Ontology.Api.Hubs;

/// <summary>
/// Tells the clients how far the service is with publishing the ontologies as events, so that they
/// can show that an upload is still going out.
/// </summary>
/// <remarks>
/// Unauthenticated, like the graph hub of the instance service: a browser cannot put headers on a
/// web socket handshake, and the messages carry nothing but counts and ontology IDs. Names and
/// content come from the authenticated API.
/// </remarks>
public class ProgressHub(OntologyPublicationProgress progress) : Hub
{
    /// <summary>Client method invoked with the <see cref="DTOs.PublicationProgressDto"/> of every stream.</summary>
    public const string ProgressChangedEvent = "ProgressChanged";

    /// <summary>Sends the current state to a new client, which otherwise waits for the next change.</summary>
    public override async Task OnConnectedAsync()
    {
        await Clients.Caller.SendAsync(ProgressChangedEvent, progress.Snapshot());
        await base.OnConnectedAsync();
    }
}
