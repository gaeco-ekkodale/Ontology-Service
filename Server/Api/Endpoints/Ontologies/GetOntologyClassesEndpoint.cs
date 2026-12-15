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
using Gaeco.Ontology.Api.Services;

namespace Gaeco.Ontology.Api.Endpoints.Ontologies;

/// <summary>
/// The class URIs an ontology names, to hold against the classifications of the guidelines.
/// </summary>
public class GetOntologyClassesEndpoint : Endpoint<OntologyIdRequest, IReadOnlyList<string>>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "GetOntologyClasses";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetOntologyClassesEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public GetOntologyClassesEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Get("/Ontology/{id:guid}/classes");
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .Produces<IReadOnlyList<string>>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status404NotFound));
        Summary(s =>
        {
            s.Summary = "Lists the class URIs an ontology names";
            s.Description = "Reads the stored file: the URIs of its classes and of the ends of its relations, distinct and sorted.";
            s.Responses[StatusCodes.Status200OK] = "Success.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the given id.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(OntologyIdRequest req, CancellationToken ct)
    {
        var classes = await _ontologyService.GetClassUrisAsync(req.Id, ct);
        if (classes is null)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }

        await Send.OkAsync(classes, ct);
    }
}
