// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Domain.Repositories;

namespace Gaeco.Ontology.Infrastructure.Tests;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

/// <summary>An object storage in memory.</summary>
public sealed class InMemoryStorage : IOntologyStorageRepository
{
    private int _etags;
    private int _reads;
    private Dictionary<string, byte[]>? _backup;

    /// <summary>The stored files by bucket/key.</summary>
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new();

    /// <summary>How many files were read.</summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>Copies the files, like a backup taken together with the database.</summary>
    public void BackUp() => _backup = new Dictionary<string, byte[]>(Objects);

    /// <summary>Puts the copied files back.</summary>
    public void Restore()
    {
        Objects.Clear();
        foreach (var (key, bytes) in _backup!)
            Objects[key] = bytes;
    }

    public async Task<StoredObject> UploadAsync(string bucketName, string objectKey, Stream fileStream, string contentType, long? objectSize = null)
    {
        using var copy = new MemoryStream();
        await fileStream.CopyToAsync(copy);
        Objects[$"{bucketName}/{objectKey}"] = copy.ToArray();
        return new StoredObject(objectKey, $"etag-{Interlocked.Increment(ref _etags)}");
    }

    public Task RemoveAsync(string bucketName, string objectKey)
    {
        Objects.TryRemove($"{bucketName}/{objectKey}", out _);
        return Task.CompletedTask;
    }

    public Task<Stream> GetAsync(string bucketName, string objectKey) =>
        Interlocked.Increment(ref _reads) > 0 && Objects.TryGetValue($"{bucketName}/{objectKey}", out var bytes)
            ? Task.FromResult<Stream>(new MemoryStream(bytes))
            : Task.FromException<Stream>(new InvalidOperationException($"No object {bucketName}/{objectKey}."));
}

/// <summary>Ontology files, and the service's operations on them as the endpoints call them.</summary>
public static class TestOntologies
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A Turtle file declaring one class per label, <c>ex:C0</c>, <c>ex:C1</c>, ...</summary>
    public static string Turtle(params string[] classLabels)
    {
        var turtle = new StringBuilder("""
            @prefix ex: <http://example.org/> .
            @prefix owl: <http://www.w3.org/2002/07/owl#> .
            @prefix rdfs: <http://www.w3.org/2000/01/rdf-schema#> .

            """);
        for (var i = 0; i < classLabels.Length; i++)
            turtle.Append($"ex:C{i} a owl:Class ; rdfs:label \"{classLabels[i].Replace("\"", "\\\"")}\" .\n");
        return turtle.ToString();
    }

    /// <summary>Uploads a new ontology; its name is the file name without extension.</summary>
    public static async Task<Guid> CreateAsync(IServiceProvider services, string name, params string[] classLabels)
    {
        await using var scope = services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<OntologyAppService>().UploadAsync(File(name, classLabels), OntologyOwner.Admin, Ct);
        Assert.True(result.Success, result.Error);
        return result.Ontology!.Id;
    }

    /// <summary>Replaces the file of an ontology.</summary>
    public static async Task ReplaceAsync(IServiceProvider services, Guid id, string name, params string[] classLabels)
    {
        await using var scope = services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<OntologyAppService>().ReplaceFileAsync(id, File(name, classLabels), OntologyOwner.Admin, Ct);
        Assert.True(result.Success, result.Error);
    }

    /// <summary>Deletes an ontology.</summary>
    public static async Task DeleteAsync(IServiceProvider services, Guid id)
    {
        await using var scope = services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<OntologyAppService>().DeleteAsync(id, Ct));
    }

    private static FormFile File(string name, string[] classLabels)
    {
        var bytes = Encoding.UTF8.GetBytes(Turtle(classLabels));
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", $"{name}.ttl");
    }
}
