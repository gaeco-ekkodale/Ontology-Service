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
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Gaeco.Ontology.Infrastructure.Repositories;

namespace Gaeco.Ontology.Infrastructure.Tests.Repositories;

public class OntologyStorageRepositoryTests
{
	private readonly IAmazonS3 _s3Client;
	private readonly OntologyStorageRepository _repo;

	public OntologyStorageRepositoryTests()
	{
		_s3Client = Substitute.For<IAmazonS3>();
		_repo = new OntologyStorageRepository(_s3Client);
	}

	[Fact]
	public async Task UploadAsync_WithExistingBucket_UploadsFile()
	{
		var bucketName = "ontology";
		var objectKey = "ttl/somefile.ttl";
		var contentType = "text/turtle";
		var fileContent = "@prefix ex: <http://example.org/> . ex:s ex:p ex:o .";

		using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(fileContent));

		BucketExists();
		_s3Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
			.Returns(new PutObjectResponse { ETag = "\"abc123\"", HttpStatusCode = HttpStatusCode.OK });

		var result = await _repo.UploadAsync(bucketName, objectKey, stream, contentType);

		Assert.Equal(objectKey, result.ObjectKey);
		Assert.Equal("abc123", result.Etag);

		await _s3Client.DidNotReceive().PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
		await _s3Client.Received(1).PutObjectAsync(
			Arg.Is<PutObjectRequest>(r => r.BucketName == bucketName && r.Key == objectKey
				&& r.ContentType == contentType && r.InputStream == stream && !r.AutoCloseStream),
			Arg.Any<CancellationToken>());
	}

	[Fact]
	public async Task UploadAsync_WithNonExistentBucket_CreatesBucketThenUploads()
	{
		var bucketName = "ontology";
		var objectKey = "ttl/somefile.ttl";

		using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("@prefix ex: <http://example.org/> . ex:s ex:p ex:o ."));

		BucketMissing();
		_s3Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
			.Returns(new PutObjectResponse { ETag = "\"abc123\"", HttpStatusCode = HttpStatusCode.OK });

		var result = await _repo.UploadAsync(bucketName, objectKey, stream, "text/turtle");

		Assert.Equal(objectKey, result.ObjectKey);

		await _s3Client.Received(1).PutBucketAsync(
			Arg.Is<PutBucketRequest>(r => r.BucketName == bucketName), Arg.Any<CancellationToken>());
		await _s3Client.Received(1).PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
	}

	[Fact]
	public async Task UploadAsync_WhenPutObjectReturnsNoEtag_ThrowsException()
	{
		using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("content"));

		BucketExists();
		_s3Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
			.Returns(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK });

		var ex = await Assert.ThrowsAsync<Exception>(() => _repo.UploadAsync("ontology", "ttl/somefile.ttl", stream, "text/turtle"));
		Assert.Contains("ETag is null or empty", ex.Message);
	}

	[Fact]
	public async Task UploadAsync_WhenS3ThrowsException_RethrowsAsException()
	{
		using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("content"));

		BucketExists();
		_s3Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(new AmazonS3Exception("Connection failed"));

		var ex = await Assert.ThrowsAsync<Exception>(() => _repo.UploadAsync("ontology", "ttl/somefile.ttl", stream, "text/turtle"));
		Assert.Contains("Fehler beim Hochladen", ex.Message);
	}

	[Fact]
	public async Task UploadAsync_WhenS3IsUnreachable_RethrowsAsException()
	{
		using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("content"));

		BucketExists();
		_s3Client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(new AmazonClientException("No connection"));

		var ex = await Assert.ThrowsAsync<Exception>(() => _repo.UploadAsync("ontology", "ttl/somefile.ttl", stream, "text/turtle"));
		Assert.Contains("Fehler beim Hochladen", ex.Message);
	}

	[Fact]
	public async Task RemoveAsync_WithValidBucketAndKey_RemovesObject()
	{
		var bucketName = "ontology";
		var objectKey = "ttl/somefile.ttl";

		_s3Client.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
			.Returns(new DeleteObjectResponse());

		await _repo.RemoveAsync(bucketName, objectKey);

		await _s3Client.Received(1).DeleteObjectAsync(
			Arg.Is<DeleteObjectRequest>(r => r.BucketName == bucketName && r.Key == objectKey),
			Arg.Any<CancellationToken>());
	}

	[Fact]
	public async Task RemoveAsync_WhenS3ThrowsException_RethrowsAsException()
	{
		_s3Client.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(new AmazonS3Exception("Access denied"));

		var ex = await Assert.ThrowsAsync<Exception>(() => _repo.RemoveAsync("ontology", "ttl/somefile.ttl"));
		Assert.Contains("Fehler beim Löschen", ex.Message);
	}

	[Fact]
	public async Task GetAsync_ReturnsResponseStreamWithoutBuffering()
	{
		var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("content"));
		_s3Client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
			.Returns(new GetObjectResponse { ResponseStream = content });

		var result = await _repo.GetAsync("ontology", "ttl/somefile.ttl");

		Assert.Same(content, result);
		await _s3Client.Received(1).GetObjectAsync(
			Arg.Is<GetObjectRequest>(r => r.BucketName == "ontology" && r.Key == "ttl/somefile.ttl"),
			Arg.Any<CancellationToken>());
	}

	[Fact]
	public async Task GetAsync_WhenObjectIsMissing_RethrowsAsException()
	{
		_s3Client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(new AmazonS3Exception("Not found") { ErrorCode = "NoSuchKey", StatusCode = HttpStatusCode.NotFound });

		var ex = await Assert.ThrowsAsync<Exception>(() => _repo.GetAsync("ontology", "ttl/somefile.ttl"));
		Assert.Contains("Fehler beim Laden", ex.Message);
	}

	// AmazonS3Util.DoesS3BucketExistV2Async probes the bucket; a NoSuchBucket error means it is missing.
	private void BucketExists()
	{
		_s3Client.GetBucketAclAsync(Arg.Any<GetBucketAclRequest>(), Arg.Any<CancellationToken>())
			.Returns(new GetBucketAclResponse());
		_s3Client.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
			.Returns(new HeadBucketResponse());
	}

	private void BucketMissing()
	{
		var noSuchBucket = new AmazonS3Exception("The specified bucket does not exist")
		{
			ErrorCode = "NoSuchBucket",
			StatusCode = HttpStatusCode.NotFound
		};
		_s3Client.GetBucketAclAsync(Arg.Any<GetBucketAclRequest>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(noSuchBucket);
		_s3Client.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(noSuchBucket);
	}
}
