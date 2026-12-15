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
/// Checks an ontology file as an upload would, without storing or publishing anything.
/// </summary>
public class CheckOntologyEndpoint : Endpoint<CheckOntologyRequest, OntologyCheckDto>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "CheckOntology";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="CheckOntologyEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public CheckOntologyEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Post("/Ontology/check");
        Policies(AdminPolicy.Name);
        AllowFileUploads();
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces<OntologyCheckDto>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound));
        Summary(s =>
        {
            s.Summary = "Checks an ontology before it is uploaded";
            s.Responses[StatusCodes.Status403Forbidden] = "The caller is not an admin.";
            s.Description = "Reads an ontology turtle- or rdf-file as the upload does and tells what it declares, and which " +
                "ontology it replaces: the one given in replaces (as the replace does), else the one an upload replaces. " +
                "Nothing is stored or published. A file that cannot be uploaded is answered with 200 and its issues; an " +
                "ontology of another owner than the form field owner (none: the admin) is the issue OwnerConflict, and " +
                "replacing an ontology with a file whose IRI another ontology holds the issue IriTaken.";
            s.Responses[StatusCodes.Status200OK] = "The outcome of the check.";
            s.Responses[StatusCodes.Status400BadRequest] = "The file is missing, or the owner is too long.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the id given in replaces.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(CheckOntologyRequest req, CancellationToken ct)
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

        var check = await _ontologyService.CheckAsync(req.File, req.Replaces, owner, ct);
        if (check is null)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }

        await Send.OkAsync(check, ct);
    }
}
