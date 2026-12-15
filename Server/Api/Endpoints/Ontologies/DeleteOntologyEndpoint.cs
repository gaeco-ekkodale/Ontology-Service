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
using Gaeco.Ontology.Api.Services;

namespace Gaeco.Ontology.Api.Endpoints.Ontologies;

/// <summary>
/// Deletes an ontology, its file, and notifies downstream services.
/// </summary>
public class DeleteOntologyEndpoint : Endpoint<OntologyIdRequest>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "DeleteOntology";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeleteOntologyEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public DeleteOntologyEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Delete("/Ontology/{id:guid}");
        Policies(AdminPolicy.Name);
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound));
        Summary(s =>
        {
            s.Summary = "Deletes an ontology";
            s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
            s.Description = "Deletes the ontology metadata and file and notifies downstream services.";
            s.Responses[StatusCodes.Status204NoContent] = "The ontology was deleted.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the given id.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(OntologyIdRequest req, CancellationToken ct)
    {
        var deleted = await _ontologyService.DeleteAsync(req.Id, ct);
        if (!deleted)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }

        await Send.NoContentAsync(ct);
    }
}
