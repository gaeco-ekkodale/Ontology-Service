// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using Amazon.S3.Util;
using Gaeco.Ontology.Domain.Models;
using Gaeco.Ontology.Domain.Repositories;

namespace Gaeco.Ontology.Infrastructure.Repositories;

/// <summary>
/// Implements <see cref="IOntologyStorageRepository"/> for storing ontology files in the S3-compatible object storage.
/// </summary>
public class OntologyStorageRepository : IOntologyStorageRepository
{
    private readonly IAmazonS3 _s3Client;

    /// <summary>
    /// Initializes a new instance of the <see cref="OntologyStorageRepository"/> class.
    /// </summary>
    /// <param name="s3Client">The S3 client for interacting with the object storage.</param>
    public OntologyStorageRepository(IAmazonS3 s3Client)
    {
        _s3Client = s3Client;
    }

    /// <inheritdoc />
    public async Task<StoredObject> UploadAsync(string bucketName, string objectKey, Stream fileStream, string contentType, long? objectSize = null)
    {
        try
        {
            await EnsureBucketExistsAsync(bucketName);

            // A seekable stream (ASP.NET Core buffers an uploaded form file) goes up in one streamed PUT.
            // A non-seekable one is uploaded in parts, so only one part is in memory at a time.
            var etag = fileStream.CanSeek
                ? await PutAsync(bucketName, objectKey, fileStream, contentType)
                : await UploadInPartsAsync(bucketName, objectKey, fileStream, contentType, objectSize);

            if (string.IsNullOrEmpty(etag))
            {
                throw new Exception("Fehler beim Hochladen der Datei: ETag is null or empty.");
            }

            return new StoredObject(objectKey, etag.Trim('"'));
        }
        catch (Exception e) when (e is AmazonServiceException or AmazonClientException)
        {
            throw new Exception($"Fehler beim Hochladen der Datei: {e.Message}", e);
        }
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string bucketName, string objectKey)
    {
        try
        {
            // S3 answers a delete of a missing key with success, so missing objects are ignored.
            await _s3Client.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = bucketName,
                Key = objectKey
            });
        }
        catch (Exception e) when (e is AmazonServiceException or AmazonClientException)
        {
            throw new Exception($"Fehler beim Löschen der Datei: {e.Message}", e);
        }
    }

    /// <inheritdoc />
    public async Task<Stream> GetAsync(string bucketName, string objectKey)
    {
        try
        {
            var response = await _s3Client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = bucketName,
                Key = objectKey
            });

            // Streamed straight from the object storage; disposing it releases the HTTP response.
            return response.ResponseStream;
        }
        catch (Exception e) when (e is AmazonServiceException or AmazonClientException)
        {
            throw new Exception($"Fehler beim Laden der Datei: {e.Message}", e);
        }
    }

    private async Task EnsureBucketExistsAsync(string bucketName)
    {
        if (await AmazonS3Util.DoesS3BucketExistV2Async(_s3Client, bucketName))
            return;

        try
        {
            await _s3Client.PutBucketAsync(new PutBucketRequest { BucketName = bucketName });
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.Conflict
            || e.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
            // Created concurrently by another request.
        }
    }

    private async Task<string> PutAsync(string bucketName, string objectKey, Stream fileStream, string contentType)
    {
        var response = await _s3Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucketName,
            Key = objectKey,
            InputStream = fileStream,
            ContentType = contentType,
            // The caller owns the stream (e.g. the uploaded form file).
            AutoCloseStream = false
        });

        return response.ETag;
    }

    private async Task<string> UploadInPartsAsync(string bucketName, string objectKey, Stream fileStream, string contentType, long? objectSize)
    {
        var request = new TransferUtilityUploadRequest
        {
            BucketName = bucketName,
            Key = objectKey,
            InputStream = fileStream,
            ContentType = contentType,
            AutoCloseStream = false
        };

        if (objectSize.HasValue)
            request.Headers.ContentLength = objectSize.Value;

        using var transferUtility = new TransferUtility(_s3Client);
        var response = await transferUtility.UploadWithResponseAsync(request);
        return response.ETag;
    }
}
