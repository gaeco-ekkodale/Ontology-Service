// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Diagnostics.CodeAnalysis;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Validation;
using Gaeco.Ontology.Domain.Models;

namespace Gaeco.Ontology.Api.Endpoints.Ontologies;

/// <summary>
/// Error responses shaped like the ones the former MVC controller (<c>[ApiController]</c>) produced,
/// so clients keep receiving the same bodies.
/// </summary>
internal static class OntologyResults
{
    /// <summary>The tag under which all ontology operations are grouped in the OpenAPI document.</summary>
    public const string Tag = "ontology";

    /// <summary>404 with an RFC 9110 problem details body.</summary>
    public static IResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    /// <summary>
    /// 400 with a problem details body: the reason in <c>detail</c>, and with its code in <c>issues</c>.
    /// </summary>
    public static IResult Rejected(string? error, IReadOnlyList<OntologyIssue> issues) => TypedResults.Problem(
        statusCode: StatusCodes.Status400BadRequest,
        title: "The ontology cannot be stored.",
        detail: error,
        extensions: new Dictionary<string, object?> { ["issues"] = issues });

    /// <summary>
    /// 409 with a problem details body for a <see cref="OntologyOperationResult.Conflict"/>: the ontology
    /// belongs to another owner, named in <c>owner</c> (<see cref="OntologyIssueCodes.OwnerConflict"/>),
    /// or another ontology is stored under the IRI of the file (<see cref="OntologyIssueCodes.IriTaken"/>);
    /// the reason in <c>detail</c> and with its code in <c>issues</c>.
    /// </summary>
    public static IResult Conflict(OntologyOperationResult result) => result.Owner is null
        ? TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Another ontology is stored under the IRI.",
            detail: result.Error,
            extensions: new Dictionary<string, object?> { ["issues"] = result.Issues })
        : TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The ontology belongs to another owner.",
            detail: result.Error,
            extensions: new Dictionary<string, object?> { ["owner"] = result.Owner, ["issues"] = result.Issues });

    /// <summary>
    /// The owner a request names (<see cref="OntologyOwner.Of"/>), or a 400 validation problem when it
    /// is longer than <see cref="OntologyOwner.MaxLength"/>.
    /// </summary>
    public static bool TryGetOwner(string? requested, out string owner, [NotNullWhen(false)] out IResult? invalid)
    {
        owner = OntologyOwner.Of(requested);
        invalid = owner.Length > OntologyOwner.MaxLength
            ? TypedResults.ValidationProblem(new Dictionary<string, string[]>
                { ["owner"] = [$"The owner is at most {OntologyOwner.MaxLength} characters."] })
            : null;
        return invalid is null;
    }

    /// <summary>400 with a validation problem details body for a missing required form field.</summary>
    public static IResult MissingField(string field) => TypedResults.ValidationProblem(
        new Dictionary<string, string[]> { [field] = [$"The {field} field is required."] });
}
