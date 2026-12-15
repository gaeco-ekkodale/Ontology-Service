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
/// Returns the metadata of all uploaded ontologies.
/// </summary>
public class GetOntologiesEndpoint : EndpointWithoutRequest<IEnumerable<OntologyDto>>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "GetOntologies";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetOntologiesEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public GetOntologiesEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Get("/ontologies");
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .ProducesProblem(StatusCodes.Status400BadRequest));
        Summary(s =>
        {
            s.Summary = "Lists all ontologies";
            s.Description = "Returns metadata for all uploaded ontologies.";
            s.Responses[StatusCodes.Status200OK] = "Success.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(CancellationToken ct)
    {
        var ontologies = await _ontologyService.GetAllAsync(ct);
        await Send.OkAsync(ontologies.Select(OntologyDto.FromEntity).ToList(), ct);
    }
}
