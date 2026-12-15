// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text;
using Gaeco.Ontology.Contracts;
using Gaeco.Ontology.Api.Validation;
using Xunit;

namespace Gaeco.Ontology.Api.Tests.Validation;

public class OntologyValidatorTests
{
    [Theory]
    [InlineData("ontology.ttl", OntologyValidator.FormatTurtle, OntologyValidator.ContentTypeTurtle)]
    [InlineData("ONTOLOGY.TTL", OntologyValidator.FormatTurtle, OntologyValidator.ContentTypeTurtle)]
    [InlineData("ontology.rdf", OntologyValidator.FormatRdf, OntologyValidator.ContentTypeRdf)]
    [InlineData("ONTOLOGY.RDF", OntologyValidator.FormatRdf, OntologyValidator.ContentTypeRdf)]
    public void TryGetFormat_WithValidExtension_ReturnsFormatAndContentType(
        string fileName, string expectedFormat, string expectedContentType)
    {
        var result = OntologyValidator.TryGetFormat(fileName, out var format, out var contentType);

        Assert.True(result);
        Assert.Equal(expectedFormat, format);
        Assert.Equal(expectedContentType, contentType);
    }

    [Theory]
    [InlineData("ontology.txt")]
    [InlineData("ontology.xml")]
    [InlineData("ontology")]
    [InlineData("ontology.")]
    [InlineData("")]
    public void TryGetFormat_WithInvalidExtension_ReturnsFalse(string fileName)
    {
        var result = OntologyValidator.TryGetFormat(fileName, out var format, out var contentType);

        Assert.False(result);
        Assert.Empty(format);
        Assert.Empty(contentType);
    }

    [Theory]
    [InlineData("path/to/ontology.ttl")]
    [InlineData(".hidden.rdf")]
    public void TryGetFormat_WithPathOrHiddenFile_RecognizesExtension(string fileName)
    {
        var result = OntologyValidator.TryGetFormat(fileName, out var format, out _);

        Assert.True(result);
        Assert.NotEmpty(format);
    }

    private static readonly Guid Id = Guid.Parse("8f0c2c55-0000-4000-8000-000000000001");

    [Fact]
    public void TryCreateUpserted_WithClassesInTurtle_ReturnsTheSerializedEvent()
    {
        var turtle = """
            @prefix ex: <http://example.org/> .
            @prefix rdfs: <http://www.w3.org/2000/01/rdf-schema#> .
            ex:B rdfs:subClassOf ex:A .
            """;

        var accepted = OntologyValidator.TryCreateUpserted(ToStream(turtle), OntologyValidator.FormatTurtle, Id, "walls", out var payload, out var error);

        Assert.True(accepted);
        Assert.Null(error);
        Assert.Equal(
            """{"OntologyId":"8f0c2c55-0000-4000-8000-000000000001","Name":"walls","Classes":[{"Uri":"http://example.org/A"},{"Uri":"http://example.org/B","SubClassOf":["http://example.org/A"]}],"Predicates":[],"Relations":[]}""",
            Encoding.UTF8.GetString(payload!));
    }

    [Fact]
    public void TryCreateUpserted_WithOnlyAPredicateInRdfXml_ReturnsTheSerializedEvent()
    {
        var rdf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <owl:ObjectProperty xmlns:owl="http://www.w3.org/2002/07/owl#" rdf:about="http://example.org/p"/>
            </rdf:RDF>
            """;

        var accepted = OntologyValidator.TryCreateUpserted(ToStream(rdf), OntologyValidator.FormatRdf, Id, "p", out var payload, out _);

        Assert.True(accepted);
        var upserted = OntologyEventJson.Deserialize<OntologyUpserted>(payload)!;
        Assert.Empty(upserted.Classes!);
        Assert.Equal("http://example.org/p", Assert.Single(upserted.Predicates!).Uri);
    }

    [Theory]
    [InlineData(OntologyValidator.FormatTurtle, "this is not valid turtle content @#$%")]
    [InlineData(OntologyValidator.FormatRdf, "this is not xml")]
    [InlineData(OntologyValidator.FormatRdf, "<?xml version=\"1.0\"?><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><unclosed></rdf:RDF>")]
    // Turtle is valid RDF, but not RDF/XML.
    [InlineData(OntologyValidator.FormatRdf, "@prefix owl: <http://www.w3.org/2002/07/owl#> . <http://example.org/A> a owl:Class .")]
    public void TryCreateUpserted_WithContentNotValidInTheFormat_ReturnsTheError(string format, string content)
    {
        var accepted = OntologyValidator.TryCreateUpserted(ToStream(content), format, Id, "name", out var payload, out var error);

        Assert.False(accepted);
        Assert.Null(payload);
        Assert.Equal("File is not a valid turtle or rdf file.", error);
    }

    [Theory]
    [InlineData(OntologyValidator.FormatTurtle, "@prefix ex: <http://example.org/> . ex:s ex:p ex:o .")]
    [InlineData(OntologyValidator.FormatTurtle, "# only a comment")]
    // Only object properties are predicates.
    [InlineData(OntologyValidator.FormatTurtle, "<http://example.org/p> a <http://www.w3.org/2002/07/owl#DatatypeProperty> .")]
    [InlineData(OntologyValidator.FormatRdf, "<?xml version=\"1.0\" encoding=\"UTF-8\"?><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"></rdf:RDF>")]
    public void TryCreateUpserted_WithoutClassesOrPredicates_ReturnsTheError(string format, string content)
    {
        var accepted = OntologyValidator.TryCreateUpserted(ToStream(content), format, Id, "name", out var payload, out var error);

        Assert.False(accepted);
        Assert.Null(payload);
        Assert.Equal("File contains no classes or predicates.", error);
    }

    [Fact]
    public void TryCreateUpserted_LeavesTheStreamOpen()
    {
        using var stream = ToStream("<http://example.org/A> a <http://www.w3.org/2002/07/owl#Class> .");

        OntologyValidator.TryCreateUpserted(stream, OntologyValidator.FormatTurtle, Id, "name", out _, out _);

        Assert.True(stream.CanRead);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void TryCreateUpserted_AtAndOverTheLimit_CountsTheUtf8BytesOfTheEvent(int overLimit, bool accepted)
    {
        // A label of two-byte characters sized so the event is exactly at the limit, or one byte over.
        // The limit is one message less 16 KiB for the key and the headers.
        Assert.Equal(OntologyEventJson.MaxMessageBytes - 16 * 1024, OntologyValidator.MaxBodyBytes);
        var empty = OntologyEventJson.SerializeToUtf8Bytes(Event(""));
        var room = OntologyValidator.MaxBodyBytes - empty.Length + overLimit;
        var label = new string('ü', room / 2) + new string('x', room % 2);
        Assert.Equal(OntologyValidator.MaxBodyBytes + overLimit, OntologyEventJson.SerializeToUtf8Bytes(Event(label)).Length);

        var result = OntologyValidator.TryCreateUpserted(
            ToStream($"<http://example.org/A> a <http://www.w3.org/2002/07/owl#Class> ; <http://www.w3.org/2000/01/rdf-schema#label> \"{label}\" ."),
            OntologyValidator.FormatTurtle, Id, "name", out var payload, out var error);

        Assert.Equal(accepted, result);
        if (accepted)
            Assert.Equal(OntologyValidator.MaxBodyBytes, payload!.Length);
        else
            Assert.Equal("The ontology is too large: its content takes 1009 KiB, the limit is 1008 KiB.", error);

        static OntologyUpserted Event(string label) => new()
        {
            OntologyId = Id,
            Name = "name",
            Classes = [new OntologyClassContent { Uri = "http://example.org/A", Label = label }],
            Predicates = [],
            Relations = [],
        };
    }

    [Fact]
    public void TryRead_WithANulCharacterInALabel_RefusesTheFile()
    {
        var turtle = "<http://example.org/A> a <http://www.w3.org/2002/07/owl#Class> ; <http://www.w3.org/2000/01/rdf-schema#label> \"A\\u0000B\" .";

        var accepted = OntologyValidator.TryRead(ToStream(turtle), OntologyValidator.FormatTurtle, Id, "name", out _, out var payload, out var issue);

        Assert.False(accepted);
        Assert.Null(payload);
        Assert.Equal(OntologyIssueCodes.NulCharacter, issue!.Code);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void TryRead_AtAndOverTheIriLimit_CountsItsUtf8Bytes(int overLimit, bool accepted)
    {
        const string prefix = "http://example.org/";
        var iri = prefix + new string('x', OntologyValidator.MaxIriBytes - prefix.Length + overLimit);

        var result = OntologyValidator.TryRead(ToStream($"<{iri}> a <http://www.w3.org/2002/07/owl#Class> ."),
            OntologyValidator.FormatTurtle, Id, "name", out _, out _, out var issue);

        Assert.Equal(accepted, result);
        if (!accepted)
            Assert.Equal(OntologyIssueCodes.IriTooLong, issue!.Code);
    }

    private static MemoryStream ToStream(string content) => new(Encoding.UTF8.GetBytes(content));
}
