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

namespace Gaeco.Ontology.Api.Endpoints.Ontologies;

/// <summary>
/// The multipart request of <see cref="UploadOntologyEndpoint"/>.
/// </summary>
public class UploadOntologyRequest
{
    /// <summary>
    /// The ontology turtle- or rdf-file to upload (form field <c>file</c>).
    /// </summary>
    [BindFrom("file")]
    public IFormFile? File { get; set; }

    /// <summary>
    /// The package the ontology belongs to (form field <c>owner</c>); none for the admin.
    /// </summary>
    [BindFrom("owner")]
    public string? Owner { get; set; }
}

/// <summary>
/// The multipart request of <see cref="CheckOntologyEndpoint"/>.
/// </summary>
public class CheckOntologyRequest
{
    /// <summary>
    /// The ontology turtle- or rdf-file to check (form field <c>file</c>).
    /// </summary>
    [BindFrom("file")]
    public IFormFile? File { get; set; }

    /// <summary>
    /// The ontology the file is to replace (query parameter <c>replaces</c>); none when it is to be added.
    /// </summary>
    [QueryParam]
    public Guid? Replaces { get; set; }

    /// <summary>
    /// The package the ontology is to belong to (form field <c>owner</c>); none for the admin.
    /// </summary>
    [BindFrom("owner")]
    public string? Owner { get; set; }
}

/// <summary>
/// A request addressing a single ontology by its identifier.
/// </summary>
public class OntologyIdRequest
{
    /// <summary>
    /// The identifier of the ontology.
    /// </summary>
    public Guid Id { get; set; }
}

/// <summary>
/// The multipart request of <see cref="UpdateOntologyEndpoint"/>.
/// </summary>
public class UpdateOntologyRequest
{
    /// <summary>
    /// The identifier of the ontology to update.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// The new ontology file (form field <c>file</c>).
    /// </summary>
    [BindFrom("file")]
    public IFormFile? File { get; set; }

    /// <summary>
    /// The package the ontology belongs to (form field <c>owner</c>); none for the admin.
    /// </summary>
    [BindFrom("owner")]
    public string? Owner { get; set; }
}
