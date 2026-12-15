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
using Gaeco.Ontology.Api.DTOs;
using Gaeco.Ontology.Api.Services;

namespace Gaeco.Ontology.Api.Endpoints.Ontologies;

/// <summary>
/// Returns the metadata of a single ontology.
/// </summary>
public class GetOntologyEndpoint : Endpoint<OntologyIdRequest, OntologyDto>
{
    /// <summary>The endpoint (OpenAPI operation) name, also used to build the Location of a created ontology.</summary>
    public const string Name = "GetOntology";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetOntologyEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public GetOntologyEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Get("/Ontology/{id:guid}");
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound));
        Summary(s =>
        {
            s.Summary = "Gets a single ontology";
            s.Description = "Returns the metadata of the ontology with the given id.";
            s.Responses[StatusCodes.Status200OK] = "Success.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the given id.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(OntologyIdRequest req, CancellationToken ct)
    {
        var ontology = await _ontologyService.GetByIdAsync(req.Id, ct);
        if (ontology is null)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }

        await Send.OkAsync(OntologyDto.FromEntity(ontology), ct);
    }
}
