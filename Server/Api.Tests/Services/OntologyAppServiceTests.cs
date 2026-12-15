// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Services.Publishing;
using Gaeco.Ontology.Api.Validation;
using Gaeco.Ontology.Domain.Repositories;
using System.Text;
using Xunit;

namespace Gaeco.Ontology.Api.Tests.Services;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

public class OntologyAppServiceTests
{
    private const string ClassTurtle = """
        @prefix ex: <http://example.org/> .
        @prefix owl: <http://www.w3.org/2002/07/owl#> .
        ex:A a owl:Class .
        """;

    private readonly IOntologyStorageRepository _storage;
    private readonly IOntologyMetadataRepository _metadata;
    private readonly OntologyPublicationSignal _publication = new();
    private readonly IConfiguration _config;
    private readonly ILogger<OntologyAppService> _logger;
    private readonly OntologyAppService _service;

    public OntologyAppServiceTests()
    {
        _storage = Substitute.For<IOntologyStorageRepository>();
        _metadata = Substitute.For<IOntologyMetadataRepository>();
        _logger = Substitute.For<ILogger<OntologyAppService>>();

        _config = Substitute.For<IConfiguration>();
        _config["S3:OntologyBucket"].Returns("ontology");
        _metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<Ontology>());

        _service = new OntologyAppService(_storage, _metadata, _publication, _config, _logger);
    }

    [Fact]
    public async Task UploadAsync_WithValidTurtleFile_SuccessfullyUploadsAndPersistsMetadata()
    {
        var mockFile = CreateMockFormFile("ontology.ttl", ClassTurtle);

        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(new StoredObject("key", "etag123"));

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.NotNull(result.Ontology);
        Assert.Equal("ttl", result.Ontology!.Format);
        Assert.Equal("text/turtle", result.Ontology.ContentType);

        var id = result.Ontology.Id;
        Assert.True(IsVersionKey(result.Ontology.ObjectKey, "ttl", id));

        await _storage.Received(1).UploadAsync("ontology", result.Ontology.ObjectKey, Arg.Any<Stream>(), "text/turtle", Arg.Any<long?>());
        _metadata.Received(1).Add(Arg.Any<Ontology>());
        Assert.True(await PublicationRequestedAsync());
    }

    [Fact]
    public async Task UploadAsync_WithoutClassesOrPredicates_ReturnsValidationError()
    {
        var mockFile = CreateMockFormFile("ontology.ttl", "@prefix ex: <http://example.org/> . ex:s ex:p ex:o .");

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("File contains no classes or predicates.", result.Error);
        await _storage.DidNotReceive().UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>());
        Assert.False(await PublicationRequestedAsync());
    }

    [Fact]
    public async Task UploadAsync_WhenTheEventExceedsOneMessage_ReturnsValidationErrorWithTheSizes()
    {
        // About 6,000 classes with a 200 character label: well over 1 MiB as an event.
        var turtle = new StringBuilder("@prefix ex: <http://example.org/> .\n@prefix owl: <http://www.w3.org/2002/07/owl#> .\n");
        var label = new string('x', 200);
        for (var i = 0; i < 6000; i++)
            turtle.Append($"ex:C{i} a owl:Class ; <http://www.w3.org/2000/01/rdf-schema#label> \"{label}\" .\n");
        var mockFile = CreateMockFormFile("large.ttl", turtle.ToString());

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Matches(@"^The ontology is too large: its content takes \d+ KiB, the limit is 1008 KiB\.$", result.Error);
        await _storage.DidNotReceive().UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>());
        Assert.False(await PublicationRequestedAsync());
    }

    [Fact]
    public async Task UploadAsync_WithInvalidFileFormat_ReturnsValidationError()
    {
        var mockFile = CreateMockFormFile("ontology.txt", "invalid content");

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("not a turtle or rdf file", result.Error);
        await _storage.DidNotReceive().UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>());
    }

    [Fact]
    public async Task UploadAsync_WithNullFile_ReturnsValidationError()
    {
        var result = await _service.UploadAsync(null!, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("null or empty", result.Error);
    }

    [Fact]
    public async Task UploadAsync_WithEmptyFile_ReturnsValidationError()
    {
        var mockFile = CreateMockFormFile("ontology.ttl", "");

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("null or empty", result.Error);
    }

    [Fact]
    public async Task UploadAsync_WithInvalidTurtleContent_ReturnsValidationError()
    {
        var mockFile = CreateMockFormFile("ontology.ttl", "this is not valid turtle");

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("not a valid turtle or rdf file", result.Error);
    }

    [Fact]
    public async Task UploadAsync_WhenPersistenceFails_RollsBackStorageUpload()
    {
        var mockFile = CreateMockFormFile("ontology.ttl", ClassTurtle);

        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(new StoredObject("key", "etag123"));

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(0);

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Failed to persist", result.Error);

        var uploadedKey = (string)_storage.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IOntologyStorageRepository.UploadAsync))
            .GetArguments()[1]!;
        Assert.True(IsVersionKey(uploadedKey, "ttl", null));
        await _storage.Received(1).RemoveAsync(Arg.Any<string>(), Arg.Any<string>());
        await _storage.Received(1).RemoveAsync("ontology", uploadedKey);
    }

    [Fact]
    public async Task UploadAsync_WhenAConcurrentUploadStoredTheIri_ReturnsIriTakenAndRemovesTheFile()
    {
        var mockFile = CreateMockFormFile("ontology.ttl", ClassTurtle);
        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(new StoredObject("key", "etag123"));
        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new OntologyIriTakenException(new InvalidOperationException()));

        var result = await _service.UploadAsync(mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(result.Conflict);
        Assert.Null(result.Owner);
        Assert.Equal(OntologyIssueCodes.IriTaken, Assert.Single(result.Issues).Code);
        await _storage.Received(1).RemoveAsync("ontology", Arg.Any<string>());
    }

    [Fact]
    public async Task ReplaceFileAsync_WithValidFile_UpdatesMetadataAndRequestsAPublication()
    {
        var id = Guid.NewGuid();
        var previousKey = $"ttl/{id}/{Guid.NewGuid():N}.ttl";
        var existingOntology = new Ontology(id, "old", "old.ttl", "ttl", "text/turtle",
            "ontology", previousKey, "etag1", 100, DateTimeOffset.UtcNow);

        var newFileContent = """
            @prefix ex: <http://example.org/> .
            @prefix owl: <http://www.w3.org/2002/07/owl#> .
            ex:p a owl:ObjectProperty .
            """;
        var mockFile = CreateMockFormFile("new.ttl", newFileContent);

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(existingOntology);

        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(new StoredObject("key", "etag2"));

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await _service.ReplaceFileAsync(id, mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("new.ttl", result.Ontology!.FileName);
        Assert.Equal("etag2", result.Ontology.Etag);

        // A new version gets its own key, stored on the row so the download reads the current version.
        var newKey = result.Ontology.ObjectKey;
        Assert.NotEqual(previousKey, newKey);
        Assert.True(IsVersionKey(newKey, "ttl", id));
        await _storage.Received(1).UploadAsync("ontology", newKey, Arg.Any<Stream>(), "text/turtle", Arg.Any<long?>());
        Assert.True(await PublicationRequestedAsync());

        // The previous version goes only once the new one is committed.
        Received.InOrder(() =>
        {
            _metadata.SaveChangesAsync(Arg.Any<CancellationToken>());
            _storage.RemoveAsync("ontology", previousKey);
        });
        await _storage.Received(1).RemoveAsync(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task ReplaceFileAsync_WhenCommitFails_KeepsPreviousVersionAndDiscardsNewUpload()
    {
        var id = Guid.NewGuid();
        var previousKey = $"ttl/{id}/{Guid.NewGuid():N}.ttl";
        var existingOntology = new Ontology(id, "old", "old.ttl", "ttl", "text/turtle",
            "ontology", previousKey, "etag1", 100, DateTimeOffset.UtcNow);
        var mockFile = CreateMockFormFile("new.ttl", ClassTurtle);

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(existingOntology);

        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(new StoredObject("key", "etag2"));

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new InvalidOperationException("db down")));

        var result = await _service.ReplaceFileAsync(id, mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Failed to persist", result.Error);

        await _storage.DidNotReceive().RemoveAsync(Arg.Any<string>(), previousKey);
        await _storage.Received(1).RemoveAsync(Arg.Any<string>(), Arg.Any<string>());
        await _storage.Received(1).RemoveAsync("ontology",
            Arg.Is<string>(key => key != previousKey && IsVersionKey(key, "ttl", id)));
    }

    [Fact]
    public async Task ReplaceFileAsync_WithNonExistentId_ReturnsMissingOntology()
    {
        var id = Guid.NewGuid();
        var mockFile = CreateMockFormFile("new.ttl", ClassTurtle);

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns((Ontology?)null);

        var result = await _service.ReplaceFileAsync(id, mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.True(result.NotFound);
    }

    [Fact]
    public async Task ReplaceFileAsync_WhenFormatChanges_StoresUnderNewFormatAndRemovesOldFile()
    {
        var id = Guid.NewGuid();
        var previousKey = $"ttl/{id}/{Guid.NewGuid():N}.ttl";
        var existingOntology = new Ontology(id, "old", "old.ttl", "ttl", "text/turtle",
            "ontology", previousKey, "etag1", 100, DateTimeOffset.UtcNow);

        var newFileContent = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:owl="http://www.w3.org/2002/07/owl#">
              <owl:Class rdf:about="http://example.org/A"/>
            </rdf:RDF>
            """;
        var mockFile = CreateMockFormFile("new.rdf", newFileContent);

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(existingOntology);

        _storage.UploadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<long?>())
            .Returns(new StoredObject("key", "etag2"));

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await _service.ReplaceFileAsync(id, mockFile, OntologyOwner.Admin, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("rdf", result.Ontology!.Format);
        Assert.True(IsVersionKey(result.Ontology.ObjectKey, "rdf", id));

        await _storage.Received(1).RemoveAsync(Arg.Any<string>(), Arg.Any<string>());
        await _storage.Received(1).RemoveAsync("ontology", previousKey);
    }

    private static bool IsVersionKey(string key, string format, Guid? id) =>
        System.Text.RegularExpressions.Regex.IsMatch(key,
            $@"^{format}/{(id is null ? "[0-9a-f-]{36}" : id.ToString())}/[0-9a-f]{{32}}\.{format}$");

    [Fact]
    public async Task DeleteAsync_WithExistingOntology_RemovesMetadataAndRequestsAPublication()
    {
        var id = Guid.NewGuid();
        var ontology = new Ontology(id, "name", "name.ttl", "ttl", "text/turtle",
            "ontology", "ttl/id.ttl", "etag1", 100, DateTimeOffset.UtcNow);

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(ontology);

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(1);

        var result = await _service.DeleteAsync(id, TestContext.Current.CancellationToken);

        Assert.True(result);

        _metadata.Received(1).Remove(ontology);
        Assert.True(await PublicationRequestedAsync());
        await _storage.Received(1).RemoveAsync("ontology", "ttl/id.ttl");
    }

    [Fact]
    public async Task DeleteAsync_WithNonExistentId_ReturnsFalse()
    {
        var id = Guid.NewGuid();

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns((Ontology?)null);

        var result = await _service.DeleteAsync(id, TestContext.Current.CancellationToken);

        Assert.False(result);

        _metadata.DidNotReceive().Remove(Arg.Any<Ontology>());
    }

    [Fact]
    public async Task DeleteAsync_WhenStorageRemovalFails_LogsErrorButSucceeds()
    {
        var id = Guid.NewGuid();
        var ontology = new Ontology(id, "name", "name.ttl", "ttl", "text/turtle",
            "ontology", "ttl/id.ttl", "etag1", 100, DateTimeOffset.UtcNow);

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(ontology);

        _metadata.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(1);

        _storage
            .RemoveAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromException(new Exception("Storage error")));

        var result = await _service.DeleteAsync(id, TestContext.Current.CancellationToken);

        Assert.True(result);
        _logger.Received().Log(LogLevel.Error, Arg.Any<EventId>(), Arg.Any<object>(), Arg.Any<Exception>(), Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task GetByIdAsync_WithExistingOntology_ReturnsOntology()
    {
        var id = Guid.NewGuid();
        var ontology = new Ontology(id, "name", "name.ttl", "ttl", "text/turtle",
            "ontology", "ttl/id.ttl", "etag1", 100, DateTimeOffset.UtcNow);

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(ontology);

        var result = await _service.GetByIdAsync(id, TestContext.Current.CancellationToken);

        Assert.Equal(ontology, result);
    }

    [Fact]
    public async Task GetAllAsync_ReturnsAllOntologies()
    {
        var ontologies = new List<Ontology>
        {
            new(Guid.NewGuid(), "name1", "name1.ttl", "ttl", "text/turtle", "ontology", "ttl/id1.ttl", "etag1", 100, DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), "name2", "name2.rdf", "rdf", "application/rdf+xml", "ontology", "rdf/id2.rdf", "etag2", 200, DateTimeOffset.UtcNow)
        };

        _metadata.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(ontologies);

        var result = await _service.GetAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Equal(ontologies, result);
    }

    [Fact]
    public async Task GetFileAsync_WithExistingOntology_ReturnsFileContent()
    {
        var id = Guid.NewGuid();
        var ontology = new Ontology(id, "name", "name.ttl", "ttl", "text/turtle",
            "ontology", "ttl/id.ttl", "etag1", 100, DateTimeOffset.UtcNow);

        var fileContent = "file content here";
        var fileStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(fileContent));

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns(ontology);

        _storage.GetAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(fileStream);

        var result = await _service.GetFileAsync(id, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal("name.ttl", result!.FileName);
        Assert.Equal("text/turtle", result.ContentType);
    }

    [Fact]
    public async Task GetFileAsync_WithNonExistentOntology_ReturnsNull()
    {
        var id = Guid.NewGuid();

        _metadata.GetByIdAsync(id, Arg.Any<CancellationToken>())
            .Returns((Ontology?)null);

        var result = await _service.GetFileAsync(id, TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    /// <summary>Whether the service woke the publication up.</summary>
    private Task<bool> PublicationRequestedAsync() =>
        _publication.WaitAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);

    private static IFormFile CreateMockFormFile(string fileName, string content)
    {
        var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        var mock = Substitute.For<IFormFile>();

        mock.FileName.Returns(fileName);
        mock.Length.Returns(stream.Length);
        mock.OpenReadStream().Returns(stream);
        mock.ContentType.Returns("application/octet-stream");

        return mock;
    }
}
