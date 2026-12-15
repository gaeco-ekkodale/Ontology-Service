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
/// Replaces the file of an existing ontology. The ontology id is preserved.
/// </summary>
public class UpdateOntologyEndpoint : Endpoint<UpdateOntologyRequest, OntologyDto>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "UpdateOntology";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateOntologyEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public UpdateOntologyEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Put("/Ontology/{id:guid}");
        Policies(AdminPolicy.Name);
        AllowFileUploads();
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict));
        Summary(s =>
        {
            s.Summary = "Replaces an ontology file";
            s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
            s.Description = "Overwrites the file of an existing ontology and notifies downstream services. The form field " +
                "owner names the package the ontology belongs to; without it, the admin. The ontology must belong to that " +
                "owner (or be archived from it), and no other ontology may be stored under the IRI of the file. " +
                "Unchanged content publishes nothing.";
            s.Responses[StatusCodes.Status200OK] = "The ontology file was replaced.";
            s.Responses[StatusCodes.Status400BadRequest] = "The file is missing or invalid, or the owner is too long; the reason is listed in issues.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the given id.";
            s.Responses[StatusCodes.Status409Conflict] = "The ontology belongs to another owner, named in owner (OwnerConflict), or " +
                "another ontology is stored under the IRI of the file (IriTaken).";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(UpdateOntologyRequest req, CancellationToken ct)
    {
        if (req.File is null)
        {
            await Send.ResultAsync(OntologyResults.MissingField("file"));
            return;
        }

        if (!OntologyResults.TryGetOwner(req.Owner, out var owner, out var invalid))
        {
            await Send.ResultAsync(invalid);
            return;
        }

        var result = await _ontologyService.ReplaceFileAsync(req.Id, req.File, owner, ct);
        if (result.NotFound)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }
        if (result.Conflict)
        {
            await Send.ResultAsync(OntologyResults.Conflict(result));
            return;
        }
        if (!result.Success)
        {
            await Send.ResultAsync(OntologyResults.Rejected(result.Error, result.Issues));
            return;
        }

        await Send.OkAsync(OntologyDto.FromEntity(result.Ontology!), ct);
    }
}
