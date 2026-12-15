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
/// Tells what deleting an ontology would take out of the data model, before it is deleted.
/// </summary>
public class GetOntologyRemovalEndpoint : Endpoint<OntologyIdRequest, OntologyRemovalDto>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "GetOntologyRemoval";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetOntologyRemovalEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public GetOntologyRemovalEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Get("/Ontology/{id:guid}/removal");
        Policies(AdminPolicy.Name);
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .Produces<OntologyRemovalDto>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound));
        Summary(s =>
        {
            s.Summary = "Tells what deleting an ontology takes out of the data model";
            s.Description = "Reads the stored file and counts the classes, predicates and relations it declares.";
            s.Responses[StatusCodes.Status200OK] = "Success.";
            s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the given id.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(OntologyIdRequest req, CancellationToken ct)
    {
        var removal = await _ontologyService.GetRemovalAsync(req.Id, ct);
        if (removal is null)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }

        await Send.OkAsync(removal, ct);
    }
}
