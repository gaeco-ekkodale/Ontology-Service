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
using Gaeco.Ontology.Contracts;
using Gaeco.Ontology.Api.DTOs;
using Gaeco.Ontology.Api.Services.Publishing;
using Gaeco.Ontology.Api.Validation;
using Gaeco.Ontology.Domain.Repositories;

namespace Gaeco.Ontology.Api.Services;

// Inside the namespace: otherwise the namespace Gaeco.Ontology hides the type Ontology.
using Gaeco.Ontology.Domain.Models;

/// <summary>
/// The result of an ontology create or update operation.
/// </summary>
public class OntologyOperationResult
{
    /// <summary>Gets a value indicating whether the operation succeeded.</summary>
    public bool Success { get; init; }

    /// <summary>Gets a value indicating whether the target ontology was not found.</summary>
    public bool NotFound { get; init; }

    /// <summary>Gets a value indicating whether the operation created a new ontology rather than replacing one.</summary>
    public bool Created { get; init; }

    /// <summary>
    /// Gets a value indicating whether the ontology belongs to another owner, or another ontology is
    /// stored under the IRI of the file (<see cref="OntologyIssueCodes.IriTaken"/>); nothing was stored.
    /// </summary>
    public bool Conflict { get; init; }

    /// <summary>Gets the owner of the ontology when it belongs to another owner; <c>null</c> otherwise.</summary>
    public string? Owner { get; init; }

    /// <summary>Gets the error message when the operation failed validation.</summary>
    public string? Error { get; init; }

    /// <summary>Gets the reasons the operation failed, one by one; empty on success.</summary>
    public IReadOnlyList<OntologyIssue> Issues { get; init; } = [];

    /// <summary>Gets the resulting ontology metadata on success.</summary>
    public Ontology? Ontology { get; init; }

    /// <summary>Creates a successful result wrapping the given ontology.</summary>
    public static OntologyOperationResult Ok(Ontology ontology, bool created = false) =>
        new() { Success = true, Created = created, Ontology = ontology };

    /// <summary>Creates a result for an ontology another owner holds.</summary>
    public static OntologyOperationResult OwnedByOther(OntologyIssue issue, string owner) =>
        new() { Success = false, Conflict = true, Owner = owner, Error = issue.Message, Issues = [issue] };

    /// <summary>Creates a result for a file whose IRI another ontology holds.</summary>
    public static OntologyOperationResult Taken(OntologyIssue issue) =>
        new() { Success = false, Conflict = true, Error = issue.Message, Issues = [issue] };

    /// <summary>Creates a validation-failure result with the given message.</summary>
    public static OntologyOperationResult Invalid(OntologyIssue issue) => new() { Success = false, Error = issue.Message, Issues = [issue] };

    /// <summary>Creates a validation-failure result for a reason with the given code.</summary>
    public static OntologyOperationResult Invalid(string code, string error) => Invalid(new OntologyIssue(code, error));

    /// <summary>Creates a not-found result.</summary>
    public static OntologyOperationResult MissingOntology() => new() { Success = false, NotFound = true };
}

/// <summary>
/// The downloadable content of an ontology file together with its metadata.
/// </summary>
/// <param name="Content">The file content stream.</param>
/// <param name="ContentType">The content type of the file.</param>
/// <param name="FileName">The original file name.</param>
/// <param name="Length">The size of the file in bytes, if known.</param>
public record OntologyFileResult(Stream Content, string ContentType, string FileName, long? Length = null);

/// <summary>
/// Orchestrates ontology lifecycle operations: reading and validating the uploaded file, storing it in
/// object storage and persisting its metadata. After a change it wakes the publication up
/// (<see cref="OntologyPublicationSignal"/>), which publishes the Gaeco.Ontology.Contracts events from what is
/// stored.
/// </summary>
public class OntologyAppService
{
    private readonly IOntologyStorageRepository _storage;
    private readonly IOntologyMetadataRepository _metadata;
    private readonly OntologyPublicationSignal _publication;
    private readonly ILogger<OntologyAppService> _logger;
    private readonly string _bucket;

    public OntologyAppService(
        IOntologyStorageRepository storage,
        IOntologyMetadataRepository metadata,
        OntologyPublicationSignal publication,
        IConfiguration configuration,
        ILogger<OntologyAppService> logger)
    {
        _storage = storage;
        _metadata = metadata;
        _publication = publication;
        _logger = logger;
        _bucket = configuration["S3:OntologyBucket"] ?? "ontology";
    }

    /// <summary>
    /// Returns metadata for all stored ontologies.
    /// </summary>
    public Task<List<Ontology>> GetAllAsync(CancellationToken ct = default) => _metadata.GetAllAsync(ct);

    /// <summary>
    /// Returns metadata for a single ontology, or <c>null</c> if it does not exist.
    /// </summary>
    public Task<Ontology?> GetByIdAsync(Guid id, CancellationToken ct = default) => _metadata.GetByIdAsync(id, ct);

    /// <summary>
    /// Downloads the raw ontology file together with its content type and file name.
    /// </summary>
    /// <returns>The file result, or <c>null</c> if the ontology does not exist.</returns>
    public async Task<OntologyFileResult?> GetFileAsync(Guid id, CancellationToken ct = default)
    {
        var ontology = await _metadata.GetByIdAsync(id, ct);
        if (ontology is null) return null;

        var content = await _storage.GetAsync(ontology.Bucket, ontology.ObjectKey);
        return new OntologyFileResult(content, ontology.ContentType, ontology.FileName, ontology.Size);
    }

    /// <summary>
    /// Validates and stores an uploaded ontology: uploads the file to object storage and persists its
    /// metadata; the publication then sends its <see cref="OntologyUpserted"/> if its content changed.
    /// The file replaces the ontology stored under its IRI (for a file without IRI: the one of the same
    /// owner and file name); otherwise a new ontology with a server-generated GUID is created.
    /// </summary>
    /// <param name="file">The uploaded ontology file.</param>
    /// <param name="owner">The owner (<see cref="OntologyOwner.Of"/>); an ontology of another owner is not changed.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The operation result.</returns>
    public async Task<OntologyOperationResult> UploadAsync(IFormFile file, string owner, CancellationToken ct = default)
    {
        if (file == null || file.Length == 0)
            return OntologyOperationResult.Invalid(OntologyIssueCodes.Empty, "File is null or empty.");

        if (!OntologyValidator.TryGetFormat(file.FileName, out var format, out var contentType))
            return OntologyOperationResult.Invalid(OntologyIssueCodes.UnsupportedFormat, "File is not a turtle or rdf file.");

        // The id only names the event; its size, which the check measures, is the same for every GUID.
        var id = Guid.NewGuid();
        var name = Path.GetFileNameWithoutExtension(file.FileName);
        if (!TryValidate(file, format, id, name, out var content, out var iri, out var issue))
            return OntologyOperationResult.Invalid(issue);

        var stored = await _metadata.GetAllAsync(ct);
        if (UploadTarget(stored, iri, owner, file.FileName) is { } existing)
        {
            if (!OntologyOwner.MayChange(existing, owner))
                return OntologyOperationResult.OwnedByOther(OwnerConflict(existing, owner), existing.Owner);
            return await StoreAsync(existing, file, format, contentType, content, iri, owner, ct);
        }

        var objectKey = BuildObjectKey(format, id);

        await using var uploadStream = file.OpenReadStream();
        var response = await _storage.UploadAsync(_bucket, objectKey, uploadStream, contentType, file.Length);

        var ontology = new Ontology(id, name, file.FileName, format, contentType,
            _bucket, objectKey, response.Etag, file.Length, DateTimeOffset.UtcNow);
        Declare(ontology, content, iri);
        ontology.OwnedBy(owner);

        _metadata.Add(ontology);

        // File is already in storage; only the metadata commit remains.
        bool committed;
        try
        {
            committed = await TryCommitAsync(ct);
        }
        catch (OntologyIriTakenException)
        {
            // A concurrent upload stored the IRI first.
            await SafeRemoveAsync(_bucket, objectKey);
            return OntologyOperationResult.Taken(IriTaken(iri));
        }
        if (!committed)
        {
            // Commit failed; attempt to clean up the orphaned storage object.
            // If this cleanup also fails, the object is orphaned with no metadata.
            await SafeRemoveAsync(_bucket, objectKey);
            return OntologyOperationResult.Invalid(OntologyIssueCodes.NotStored, "Failed to persist ontology metadata.");
        }

        _publication.Notify();
        return OntologyOperationResult.Ok(ontology, created: true);
    }

    /// <summary>
    /// Replaces the file of an existing ontology. The metadata identity (<see cref="Ontology.Id"/> and
    /// creation timestamp) is preserved while file-related fields are updated; the publication then
    /// sends an <see cref="OntologyUpserted"/> with the new content.
    /// </summary>
    /// <param name="id">The identifier of the ontology to update.</param>
    /// <param name="file">The new ontology file.</param>
    /// <param name="owner">
    /// The owner (<see cref="OntologyOwner.Of"/>). It must be allowed to change the ontology; no other
    /// ontology may be stored under the IRI of the file (<see cref="OntologyIssueCodes.IriTaken"/>).
    /// </param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The operation result.</returns>
    public async Task<OntologyOperationResult> ReplaceFileAsync(Guid id, IFormFile file, string owner, CancellationToken ct = default)
    {
        var ontology = await _metadata.GetByIdAsync(id, ct);
        if (ontology is null)
            return OntologyOperationResult.MissingOntology();
        if (!OntologyOwner.MayChange(ontology, owner))
            return OntologyOperationResult.OwnedByOther(OwnerConflict(ontology, owner), ontology.Owner);

        if (file == null || file.Length == 0)
            return OntologyOperationResult.Invalid(OntologyIssueCodes.Empty, "File is null or empty.");

        if (!OntologyValidator.TryGetFormat(file.FileName, out var format, out var contentType))
            return OntologyOperationResult.Invalid(OntologyIssueCodes.UnsupportedFormat, "File is not a turtle or rdf file.");

        var name = Path.GetFileNameWithoutExtension(file.FileName);
        if (!TryValidate(file, format, id, name, out var content, out var iri, out var issue))
            return OntologyOperationResult.Invalid(issue);

        if (IriHolder(await _metadata.GetAllAsync(ct), iri, id) is { } holder)
            return OntologyOperationResult.Taken(IriTaken(holder));

        return await StoreAsync(ontology, file, format, contentType, content, iri, owner, ct);
    }

    /// <summary>
    /// Stores a validated file as the new version of <paramref name="ontology"/>: the file goes to
    /// object storage under a new key, the metadata is committed, the previous file removed and the
    /// publication woken up.
    /// </summary>
    private async Task<OntologyOperationResult> StoreAsync(Ontology ontology, IFormFile file, string format, string contentType,
        OntologyUpserted? content, string? iri, string owner, CancellationToken ct)
    {
        var id = ontology.Id;
        var name = Path.GetFileNameWithoutExtension(file.FileName);
        var previousBucket = ontology.Bucket;
        var previousKey = ontology.ObjectKey;
        var newObjectKey = BuildObjectKey(format, id);

        await using var uploadStream = file.OpenReadStream();
        var response = await _storage.UploadAsync(_bucket, newObjectKey, uploadStream, contentType, file.Length);

        ontology.ReplaceFile(name, file.FileName, format, contentType,
            newObjectKey, response.Etag, file.Length, DateTimeOffset.UtcNow);
        Declare(ontology, content, iri);
        ontology.OwnedBy(owner);

        // New file is already in storage; only the metadata commit remains.
        // SaveChangesAsync should return >= 1 since ReplaceFile always modifies UpdatedAt.
        // However, in edge cases where EF detects no change, it may return 0 without throwing.
        // For Replace, we only treat an exception as failure; assume success if no exception.
        try
        {
            await _metadata.SaveChangesAsync(ct);
        }
        catch (OntologyIriTakenException)
        {
            // Another ontology stored the IRI in the meantime; the previous version stays.
            await SafeRemoveAsync(_bucket, newObjectKey);
            return OntologyOperationResult.Taken(IriTaken(iri));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist ontology metadata for replacement");
            // The previous version is untouched under its own key; only the new upload is discarded.
            await SafeRemoveAsync(_bucket, newObjectKey);
            return OntologyOperationResult.Invalid(OntologyIssueCodes.NotStored, "Failed to persist ontology metadata.");
        }

        // Only now, with the new version committed, is the previous one superseded.
        await SafeRemoveAsync(previousBucket, previousKey);

        _publication.Notify();
        return OntologyOperationResult.Ok(ontology);
    }

    /// <summary>
    /// Deletes an ontology: removes its metadata and the underlying file from object storage; the
    /// publication then sends an <see cref="OntologyDeleted"/>.
    /// </summary>
    /// <param name="id">The identifier of the ontology to delete.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns><c>true</c> if the ontology existed and was deleted; otherwise <c>false</c>.</returns>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var ontology = await _metadata.GetByIdAsync(id, ct);
        if (ontology is null)
            return false;

        _metadata.Remove(ontology);

        await _metadata.SaveChangesAsync(ct);
        _publication.Notify();

        // The metadata is committed; remove the file as a best-effort cleanup.
        await SafeRemoveAsync(ontology.Bucket, ontology.ObjectKey);

        return true;
    }

    /// <summary>
    /// Works out what uploading the file would do, without storing or publishing anything: whether it
    /// can be uploaded and why not, which ontology it replaces, and what it declares.
    /// </summary>
    /// <param name="file">The ontology file.</param>
    /// <param name="replaces">The ontology it is to replace (<see cref="ReplaceFileAsync"/>); none for an upload (<see cref="UploadAsync"/>).</param>
    /// <param name="owner">
    /// The owner; an ontology it may not change is reported as <see cref="OntologyIssueCodes.OwnerConflict"/>.
    /// Replacing with a file whose IRI another ontology holds is reported as <see cref="OntologyIssueCodes.IriTaken"/>.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The outcome, or <c>null</c> if <paramref name="replaces"/> names no ontology.</returns>
    public async Task<OntologyCheckDto?> CheckAsync(IFormFile file, Guid? replaces, string owner, CancellationToken ct = default)
    {
        var replaced = replaces is { } id ? await _metadata.GetByIdAsync(id, ct) : null;
        if (replaces is not null && replaced is null)
            return null;
        if (file == null || file.Length == 0)
            return new OntologyCheckDto { Updates = replaced?.Name, Issues = [new OntologyIssue(OntologyIssueCodes.Empty, "File is null or empty.")] };
        if (!OntologyValidator.TryGetFormat(file.FileName, out var format, out _))
            return new OntologyCheckDto { Updates = replaced?.Name, Issues = [new OntologyIssue(OntologyIssueCodes.UnsupportedFormat, "File is not a turtle or rdf file.")] };

        OntologyUpserted? content;
        string? iri;
        OntologyIssue? issue;
        await using (var stream = file.OpenReadStream())
            OntologyValidator.TryRead(stream, format, replaces ?? Guid.Empty, Path.GetFileNameWithoutExtension(file.FileName),
                out content, out iri, out _, out issue);

        // The ontology the upload or the replace would change, and which other one holds the IRI.
        var stored = await _metadata.GetAllAsync(ct);
        var target = replaces is null ? UploadTarget(stored, iri, owner, file.FileName) : replaced;
        var holder = replaced is not null ? IriHolder(stored, iri, replaced.Id) : null;
        List<OntologyIssue> issues = [];
        if (issue is not null)
            issues.Add(issue);
        if (target is not null && !OntologyOwner.MayChange(target, owner))
            issues.Add(OwnerConflict(target, owner));
        if (holder is not null)
            issues.Add(IriTaken(holder));

        var classes = content?.Classes ?? [];
        var relations = content?.Relations ?? [];
        return new OntologyCheckDto
        {
            Issues = issues,
            Updates = target?.Name,
            ClassCount = classes.Count,
            PredicateCount = content?.Predicates?.Count ?? 0,
            RelationCount = relations.Count,
            ClassUris = ClassUrisOf(content),
            Iri = iri,
        };
    }

    /// <summary>
    /// The class URIs the stored file of an ontology names, as classes or at the ends of its
    /// relations, distinct and sorted; <c>null</c> if the ontology does not exist.
    /// </summary>
    /// <param name="id">The ontology.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<IReadOnlyList<string>?> GetClassUrisAsync(Guid id, CancellationToken ct = default)
    {
        var ontology = await _metadata.GetByIdAsync(id, ct);
        if (ontology is null)
            return null;

        await using var stream = await _storage.GetAsync(ontology.Bucket, ontology.ObjectKey);
        OntologyValidator.TryRead(stream, ontology.Format, id, ontology.Name, out var content, out _, out _);
        return ClassUrisOf(content);
    }

    /// <summary>
    /// Hands the ontology to the admin (<see cref="Ontology.Archive"/>). Its file and its event stay;
    /// nothing is sent, as the owner is not part of the event.
    /// </summary>
    /// <returns>The ontology, or <c>null</c> if it does not exist.</returns>
    public async Task<Ontology?> ArchiveAsync(Guid id, CancellationToken ct = default)
    {
        var ontology = await _metadata.GetByIdAsync(id, ct);
        if (ontology is null)
            return null;

        ontology.Archive(DateTimeOffset.UtcNow);
        await _metadata.SaveChangesAsync(ct);
        return ontology;
    }

    /// <summary>
    /// The stored ontology an upload of the file replaces: the one stored under its IRI (an IRI names
    /// one ontology); for a file without IRI the oldest of <paramref name="owner"/> with the same file
    /// name. <c>null</c> when the upload adds an ontology.
    /// </summary>
    private static Ontology? UploadTarget(IEnumerable<Ontology> stored, string? iri, string owner, string fileName) =>
        string.IsNullOrEmpty(iri)
            ? stored.Where(o => string.IsNullOrEmpty(o.Iri) && o.FileName == fileName && OntologyOwner.MayChange(o, owner))
                .OrderBy(o => o.CreatedAt)
                .FirstOrDefault()
            : stored.FirstOrDefault(o => o.Iri == iri);

    /// <summary>Another ontology than <paramref name="id"/> stored under the IRI, whatever its owner.</summary>
    private static Ontology? IriHolder(IEnumerable<Ontology> stored, string? iri, Guid id) =>
        string.IsNullOrEmpty(iri) ? null : stored.FirstOrDefault(o => o.Id != id && o.Iri == iri);

    private static OntologyIssue IriTaken(Ontology holder) =>
        new(OntologyIssueCodes.IriTaken,
            $"Ontology '{holder.Name}' ({holder.Id}) is stored under the IRI {holder.Iri}; an IRI names one ontology.");

    private static OntologyIssue IriTaken(string? iri) =>
        new(OntologyIssueCodes.IriTaken, $"Another ontology is stored under the IRI {iri}; an IRI names one ontology.");

    private static OntologyIssue OwnerConflict(Ontology ontology, string owner) =>
        new(OntologyIssueCodes.OwnerConflict,
            $"Ontology '{ontology.Name}' ({ontology.Id}{(string.IsNullOrEmpty(ontology.Iri) ? "" : $", {ontology.Iri}")}) belongs to " +
            $"{OntologyOwner.Describe(ontology.Owner)}; {OntologyOwner.Describe(owner)} cannot change it.");

    /// <summary>Records what an ontology file declares on the ontology.</summary>
    /// <param name="ontology">The ontology the file is stored for.</param>
    /// <param name="content">What the file declares, as read.</param>
    /// <param name="iri">The IRI the file declares the ontology under, if one.</param>
    private static void Declare(Ontology ontology, OntologyUpserted? content, string? iri) => ontology.Declares(
        content?.Classes?.Count ?? 0, content?.Predicates?.Count ?? 0, content?.Relations?.Count ?? 0, iri);

    private static List<string> ClassUrisOf(OntologyUpserted? content) =>
        [.. (content?.Classes ?? []).Select(c => c.Uri)
            .Concat((content?.Relations ?? []).SelectMany(r => r.Subjects.Concat(r.Objects)))
            .Where(uri => uri.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// What deleting the ontology would take out of the data model: what its stored file declares.
    /// <c>null</c> if the ontology does not exist.
    /// </summary>
    /// <param name="id">The ontology.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<OntologyRemovalDto?> GetRemovalAsync(Guid id, CancellationToken ct = default)
    {
        var ontology = await _metadata.GetByIdAsync(id, ct);
        if (ontology is null)
            return null;

        await using var stream = await _storage.GetAsync(ontology.Bucket, ontology.ObjectKey);
        OntologyValidator.TryRead(stream, ontology.Format, id, ontology.Name, out var content, out _, out _);
        return new OntologyRemovalDto
        {
            ClassCount = content?.Classes?.Count ?? 0,
            PredicateCount = content?.Predicates?.Count ?? 0,
            RelationCount = content?.Relations?.Count ?? 0,
        };
    }

    /// <summary>
    /// A new key for every upload, never overwritten: the row switches to a new file only when its
    /// metadata commits, so a failed replace leaves the previous version in place. The previous
    /// version is removed after the commit.
    /// </summary>
    private static string BuildObjectKey(string format, Guid id) => $"{format}/{id}/{Guid.NewGuid():N}.{format}";

    /// <summary>Reads the uploaded file once and checks that its <see cref="OntologyUpserted"/> can be published.</summary>
    private static bool TryValidate(IFormFile file, string format, Guid id, string name,
        out OntologyUpserted? content, out string? iri, [NotNullWhen(false)] out OntologyIssue? issue)
    {
        using var stream = file.OpenReadStream();
        return OntologyValidator.TryRead(stream, format, id, name, out content, out iri, out _, out issue);
    }

    private async Task<bool> TryCommitAsync(CancellationToken ct)
    {
        var saved = await _metadata.SaveChangesAsync(ct);
        return saved > 0;
    }

    private async Task SafeRemoveAsync(string bucket, string objectKey)
    {
        try
        {
            await _storage.RemoveAsync(bucket, objectKey);
        }
        catch (Exception ex)
        {
            // WARNING: This is a best-effort cleanup that silently fails. If called as compensating action
            // after a metadata commit failure (Create/Replace), a failure here leaves an orphaned object in
            // storage with no metadata. Orphans must be discovered and cleaned manually.
            _logger.LogError(ex, "Failed to remove orphaned ontology object {ObjectKey} from bucket {Bucket}. " +
                "This object may still have metadata, or may be abandoned with no tracking. " +
                "Check the metadata DB.",
                objectKey, bucket);
        }
    }
}
