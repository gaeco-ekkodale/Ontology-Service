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
using System.Text;
using System.Xml;
using Gaeco.Ontology.Contracts;
using Gaeco.Ontology.Api.Services;
using VDS.RDF;

namespace Gaeco.Ontology.Api.Validation;

/// <summary>
/// Provides validation and format detection for uploaded ontology files (Turtle / RDF-XML).
/// </summary>
public static class OntologyValidator
{
    /// <summary>The Turtle file format identifier.</summary>
    public const string FormatTurtle = "ttl";

    /// <summary>The RDF-XML file format identifier.</summary>
    public const string FormatRdf = "rdf";

    /// <summary>The content type used for Turtle files.</summary>
    public const string ContentTypeTurtle = "text/turtle";

    /// <summary>The content type used for RDF-XML files.</summary>
    public const string ContentTypeRdf = "application/rdf+xml";

    /// <summary>
    /// The longest IRI in UTF-8 bytes. An index entry of the ontology projections holds up to two IRIs,
    /// and PostgreSQL takes at most about 2.7 KB per entry.
    /// </summary>
    public const int MaxIriBytes = 1000;

    /// <summary>The room kept for the key and the headers: the topic's limit (broker default, about 1 MiB) counts the whole record.</summary>
    public const int KeyAndHeadersReserveBytes = 16 * 1024;

    /// <summary>The most an <see cref="OntologyUpserted"/> body may take: one message less the room for key and headers.</summary>
    public const int MaxBodyBytes = OntologyEventJson.MaxMessageBytes - KeyAndHeadersReserveBytes;

    /// <summary>
    /// Determines the ontology format from a file name based on its extension.
    /// </summary>
    /// <param name="fileName">The uploaded file name.</param>
    /// <param name="format">The detected format (<see cref="FormatTurtle"/> or <see cref="FormatRdf"/>).</param>
    /// <param name="contentType">The matching content type.</param>
    /// <returns><c>true</c> if the file is a supported Turtle or RDF file; otherwise <c>false</c>.</returns>
    public static bool TryGetFormat(string fileName, out string format, out string contentType)
    {
        if (fileName.EndsWith(".ttl", StringComparison.OrdinalIgnoreCase))
        {
            format = FormatTurtle;
            contentType = ContentTypeTurtle;
            return true;
        }
        if (fileName.EndsWith(".rdf", StringComparison.OrdinalIgnoreCase))
        {
            format = FormatRdf;
            contentType = ContentTypeRdf;
            return true;
        }

        format = string.Empty;
        contentType = string.Empty;
        return false;
    }

    /// <summary>
    /// Reads an uploaded ontology file into its serialized <see cref="OntologyUpserted"/>. The file is
    /// accepted when it parses in the given format, has at least one class or predicate, the readers
    /// can store it (no NUL character, no IRI over <see cref="MaxIriBytes"/>), and its event fits into
    /// one message with its key and headers (<see cref="MaxBodyBytes"/>).
    /// </summary>
    /// <param name="stream">The file content; left open.</param>
    /// <param name="format">The format (<see cref="FormatTurtle"/> or <see cref="FormatRdf"/>).</param>
    /// <param name="ontologyId">The id of the ontology.</param>
    /// <param name="name">The display name of the ontology.</param>
    /// <param name="payload">The event as UTF-8 JSON, the message body as sent, if accepted.</param>
    /// <param name="error">Why the file was rejected, if it was.</param>
    /// <returns><c>true</c> if the file is accepted; otherwise <c>false</c>.</returns>
    public static bool TryCreateUpserted(Stream stream, string format, Guid ontologyId, string name,
        [NotNullWhen(true)] out byte[]? payload, [NotNullWhen(false)] out string? error)
    {
        var accepted = TryRead(stream, format, ontologyId, name, out _, out payload, out var issue);
        error = issue?.Message;
        return accepted;
    }

    /// <summary>
    /// Reads an uploaded ontology file as <see cref="TryCreateUpserted"/> does, and also gives the
    /// content it read and the reason as an <see cref="OntologyIssue"/>.
    /// </summary>
    /// <param name="stream">The file content; left open.</param>
    /// <param name="format">The format (<see cref="FormatTurtle"/> or <see cref="FormatRdf"/>).</param>
    /// <param name="ontologyId">The id of the ontology.</param>
    /// <param name="name">The display name of the ontology.</param>
    /// <param name="content">The content read, if the file parsed.</param>
    /// <param name="payload">The event as UTF-8 JSON, the message body as sent, if accepted.</param>
    /// <param name="issue">Why the file was rejected, if it was.</param>
    /// <returns><c>true</c> if the file is accepted; otherwise <c>false</c>.</returns>
    public static bool TryRead(Stream stream, string format, Guid ontologyId, string name,
        out OntologyUpserted? content, [NotNullWhen(true)] out byte[]? payload, [NotNullWhen(false)] out OntologyIssue? issue) =>
        TryRead(stream, format, ontologyId, name, out content, out _, out payload, out issue);

    /// <summary>
    /// Reads an uploaded ontology file as the overload without <paramref name="ontologyIri"/> does,
    /// and also gives the IRI the file declares itself under (<see cref="OntologyReader.Read(Stream, string, out string?)"/>).
    /// </summary>
    /// <param name="stream">The file content; left open.</param>
    /// <param name="format">The format (<see cref="FormatTurtle"/> or <see cref="FormatRdf"/>).</param>
    /// <param name="ontologyId">The id of the ontology.</param>
    /// <param name="name">The display name of the ontology.</param>
    /// <param name="content">The content read, if the file parsed.</param>
    /// <param name="ontologyIri">The IRI of the ontology, if the file parsed and declares one.</param>
    /// <param name="payload">The event as UTF-8 JSON, the message body as sent, if accepted.</param>
    /// <param name="issue">Why the file was rejected, if it was.</param>
    /// <returns><c>true</c> if the file is accepted; otherwise <c>false</c>.</returns>
    public static bool TryRead(Stream stream, string format, Guid ontologyId, string name,
        out OntologyUpserted? content, out string? ontologyIri, [NotNullWhen(true)] out byte[]? payload,
        [NotNullWhen(false)] out OntologyIssue? issue)
    {
        payload = null;
        try
        {
            content = OntologyReader.Read(stream, format, out ontologyIri);
        }
        catch (Exception ex) when (ex is RdfException or XmlException)
        {
            content = null;
            ontologyIri = null;
            issue = new OntologyIssue(OntologyIssueCodes.Unreadable, "File is not a valid turtle or rdf file.");
            return false;
        }

        if (content.Classes!.Count == 0 && content.Predicates!.Count == 0)
        {
            issue = new OntologyIssue(OntologyIssueCodes.NoContent, "File contains no classes or predicates.");
            return false;
        }

        if (Unstorable(content, name) is { } unstorable)
        {
            issue = unstorable;
            return false;
        }

        var bytes = SerializeUpserted(content, ontologyId, name);
        if (bytes.Length > MaxBodyBytes)
        {
            issue = new OntologyIssue(OntologyIssueCodes.TooLarge,
                $"The ontology is too large: its content takes {Math.Ceiling(bytes.Length / 1024.0):0} KiB, " +
                $"the limit is {MaxBodyBytes / 1024} KiB.");
            return false;
        }

        payload = bytes;
        issue = null;
        return true;
    }

    /// <summary>
    /// The body of the <see cref="OntologyUpserted"/> of an ontology: its content as read from its
    /// file, with its id and name. The upload checks this body and the publication sends it, so both
    /// see the same bytes.
    /// </summary>
    /// <param name="content">The content read from the file (<see cref="OntologyReader.Read"/>).</param>
    /// <param name="ontologyId">The id of the ontology.</param>
    /// <param name="name">The display name of the ontology.</param>
    public static byte[] SerializeUpserted(OntologyUpserted content, Guid ontologyId, string name) =>
        OntologyEventJson.SerializeToUtf8Bytes(content with { OntologyId = ontologyId, Name = name });

    /// <summary>
    /// Why the readers could not store the content, or null: PostgreSQL text holds no NUL character,
    /// and its index entries no IRI over <see cref="MaxIriBytes"/>. A message they cannot store would
    /// stop every reader of the topic.
    /// </summary>
    private static OntologyIssue? Unstorable(OntologyUpserted content, string name)
    {
        var iris = content.Classes!.SelectMany(c => (c.SubClassOf ?? []).Prepend(c.Uri))
            .Concat(content.Predicates!.Select(p => p.Uri))
            .Concat((content.Relations ?? []).SelectMany(r => r.Subjects.Append(r.PredicateUri).Concat(r.Objects)))
            .ToList();
        if (iris.FirstOrDefault(iri => Encoding.UTF8.GetByteCount(iri) > MaxIriBytes) is { } tooLong)
        {
            return new OntologyIssue(OntologyIssueCodes.IriTooLong,
                $"An IRI is longer than {MaxIriBytes} bytes: {tooLong[..Math.Min(tooLong.Length, 80)]}…");
        }
        var texts = iris.Append(name)
            .Concat(content.Classes!.Select(c => c.Label))
            .Concat(content.Predicates!.Select(p => p.Label));
        if (texts.Any(text => text?.Contains('\0', StringComparison.Ordinal) == true))
            return new OntologyIssue(OntologyIssueCodes.NulCharacter, "File contains a NUL character (\\u0000), which cannot be stored.");
        return null;
    }
}
