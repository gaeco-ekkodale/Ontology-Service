// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using FastEndpoints;
using Gaeco.Ontology.Api.Authorization;
using Gaeco.Ontology.Api.DTOs;
using Gaeco.Ontology.Api.Services;

namespace Gaeco.Ontology.Api.Endpoints.Ontologies;

/// <summary>
/// Archives an ontology: it passes to the admin and stays published.
/// </summary>
public class ArchiveOntologyEndpoint : Endpoint<OntologyIdRequest, OntologyDto>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "ArchiveOntology";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveOntologyEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public ArchiveOntologyEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Post("/Ontology/{id:guid}/archive");
        Policies(AdminPolicy.Name);
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .Produces<OntologyDto>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound));
        Summary(s =>
        {
            s.Summary = "Archives an ontology";
            s.Description = "Hands the ontology of a package to the admin: owner becomes admin, archivedFrom the package " +
                "and archivedAt the time. The ontology stays published and nothing is sent. An ontology the admin owns " +
                "already stays as it is.";
            s.Responses[StatusCodes.Status200OK] = "The ontology as it is now.";
            s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the given id.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(OntologyIdRequest req, CancellationToken ct)
    {
        var ontology = await _ontologyService.ArchiveAsync(req.Id, ct);
        if (ontology is null)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }

        await Send.OkAsync(OntologyDto.FromEntity(ontology), ct);
    }
}
