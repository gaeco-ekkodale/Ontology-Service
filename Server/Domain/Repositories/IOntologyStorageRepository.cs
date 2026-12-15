// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Domain.Models;

namespace Gaeco.Ontology.Domain.Repositories;

/// <summary>
/// Represents a repository for storing and retrieving ontology files in the S3-compatible object storage.
/// </summary>
public interface IOntologyStorageRepository
{
    /// <summary>
    /// Uploads (or overwrites) a file in the specified bucket under the given object key.
    /// The bucket is created if it does not yet exist. The content is streamed, never buffered as a whole.
    /// </summary>
    /// <param name="bucketName">The name of the bucket.</param>
    /// <param name="objectKey">The object key (path) within the bucket.</param>
    /// <param name="fileStream">The stream of the file to upload. Can be non-seekable; it is then uploaded in parts.</param>
    /// <param name="contentType">The content type of the file.</param>
    /// <param name="objectSize">Optional file size in bytes (e.g. IFormFile.Length), used for non-seekable streams whose length cannot be read from the stream.</param>
    /// <returns>The key and entity tag of the stored object.</returns>
    Task<StoredObject> UploadAsync(string bucketName, string objectKey, Stream fileStream, string contentType, long? objectSize = null);

    /// <summary>
    /// Removes a file from the specified bucket. Missing objects are ignored.
    /// </summary>
    /// <param name="bucketName">The name of the bucket.</param>
    /// <param name="objectKey">The object key (path) within the bucket.</param>
    Task RemoveAsync(string bucketName, string objectKey);

    /// <summary>
    /// Opens a file from the specified bucket for reading. The content is streamed from the object
    /// storage, not buffered; the caller owns the returned stream and must dispose it.
    /// </summary>
    /// <param name="bucketName">The name of the bucket.</param>
    /// <param name="objectKey">The object key (path) within the bucket.</param>
    /// <returns>A forward-only stream over the file content.</returns>
    Task<Stream> GetAsync(string bucketName, string objectKey);
}
