// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations;

namespace Gaeco.Ontology.Api.Options;

/// <summary>
/// Represents the configuration options for the S3-compatible object storage (SeaweedFS).
/// </summary>
public class S3Options
{
    /// <summary>
    /// The name of the configuration section for the object storage settings.
    /// </summary>
    public const string SectionName = "S3";

    /// <summary>
    /// Gets or sets the service URL of the object storage including the scheme, e.g. <c>http://gaeco-s3:8333</c>.
    /// </summary>
    [Required(ErrorMessage = "The {0} field is required.")]
    [Url(ErrorMessage = "Value for {0} must be an absolute URL including the scheme.")]
    public string Address { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the access key for authenticating with the object storage.
    /// </summary>
    [Required(ErrorMessage = "The {0} field is required.")]
    public string AccessKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the secret key for authenticating with the object storage.
    /// </summary>
    [Required(ErrorMessage = "The {0} field is required.")]
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the name of the bucket used for storing ontologies.
    /// </summary>
    public string OntologyBucket { get; set; } = "ontology";
}
