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
/// Uploads an ontology (Turtle or RDF): it replaces the ontology stored under its IRI, or is created
/// with an identifier generated server-side.
/// </summary>
public class UploadOntologyEndpoint : Endpoint<UploadOntologyRequest, OntologyDto>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "UploadOntology";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="UploadOntologyEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public UploadOntologyEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Post("/Ontology");
        Policies(AdminPolicy.Name);
        AllowFileUploads();
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces<OntologyDto>(StatusCodes.Status200OK, "application/json")
            .Produces<OntologyDto>(StatusCodes.Status201Created, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict));
        Summary(s =>
        {
            s.Summary = "Uploads an ontology";
            s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
            s.Description = "Uploads an ontology turtle- or rdf-file and stores it. It replaces the ontology stored under " +
                "the IRI the file declares (a file without IRI: the one of the same owner and file name, 200); otherwise " +
                "it is created with a new id (201). The form field owner names the package the ontology belongs to; " +
                "without it, it belongs to the admin. Only its owner replaces an ontology; a package also takes back an " +
                "ontology archived from it. Unchanged content publishes nothing.";
            s.Responses[StatusCodes.Status200OK] = "The ontology stored under the IRI was replaced.";
            s.Responses[StatusCodes.Status201Created] = "The ontology was created.";
            s.Responses[StatusCodes.Status400BadRequest] = "The file is missing or invalid, or the owner is too long; the reason is listed in issues.";
            s.Responses[StatusCodes.Status409Conflict] = "The ontology stored under the IRI belongs to another owner, named in owner " +
                "(OwnerConflict), or a concurrent upload stored the IRI first (IriTaken).";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(UploadOntologyRequest req, CancellationToken ct)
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

        var result = await _ontologyService.UploadAsync(req.File, owner, ct);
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

        var dto = OntologyDto.FromEntity(result.Ontology!);
        if (!result.Created)
        {
            await Send.OkAsync(dto, ct);
            return;
        }

        await Send.CreatedAtAsync(GetOntologyEndpoint.Name, new { id = dto.Id }, dto, generateAbsoluteUrl: true, cancellation: ct);
    }
}
