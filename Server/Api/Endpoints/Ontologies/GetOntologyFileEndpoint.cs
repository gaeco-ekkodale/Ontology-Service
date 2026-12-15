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
/// Downloads the raw ontology file.
/// </summary>
public class GetOntologyFileEndpoint : Endpoint<OntologyIdRequest>
{
    /// <summary>The endpoint (OpenAPI operation) name.</summary>
    public const string Name = "GetOntologyFile";

    private readonly OntologyAppService _ontologyService;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetOntologyFileEndpoint"/> class.
    /// </summary>
    /// <param name="ontologyService">The application service orchestrating ontology operations.</param>
    public GetOntologyFileEndpoint(OntologyAppService ontologyService)
    {
        _ontologyService = ontologyService;
    }

    /// <inheritdoc />
    public override void Configure()
    {
        Get("/Ontology/{id:guid}/file");
        Description(b => b
            .WithName(Name)
            .WithTags(OntologyResults.Tag)
            // Documented as a binary file, like the former FileResult.
            .Produces<IFormFile>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound));
        Summary(s =>
        {
            s.Summary = "Downloads the ontology file";
            s.Description = "Returns the raw stored ontology file (turtle or rdf).";
            s.Responses[StatusCodes.Status200OK] = "Success.";
            s.Responses[StatusCodes.Status404NotFound] = "No ontology exists with the given id.";
        });
    }

    /// <inheritdoc />
    public override async Task HandleAsync(OntologyIdRequest req, CancellationToken ct)
    {
        var file = await _ontologyService.GetFileAsync(req.Id, ct);
        if (file is null)
        {
            await Send.ResultAsync(OntologyResults.NotFound());
            return;
        }

        // Streamed from the object storage to the client; the stream is disposed once it is sent.
        await using var content = file.Content;
        await Send.StreamAsync(content, file.FileName, file.Length, file.ContentType, cancellation: ct);
    }
}
