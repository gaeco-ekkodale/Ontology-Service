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
using System.Text.Json;
using System.Xml;
using Gaeco.Ontology.Contracts;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Validation;
using VDS.RDF;
using Xunit;

namespace Gaeco.Ontology.Api.Tests.Services;

public class OntologyReaderTests
{
    private const string Prefixes = """
        @prefix ex: <http://example.org/> .
        @prefix rdf: <http://www.w3.org/1999/02/22-rdf-syntax-ns#> .
        @prefix rdfs: <http://www.w3.org/2000/01/rdf-schema#> .
        @prefix owl: <http://www.w3.org/2002/07/owl#> .
        @prefix xsd: <http://www.w3.org/2001/XMLSchema#> .

        """;

    private const string Ex = "http://example.org/";
    private const string Building = "http://example.org/building#";

    [Fact]
    public void Read_ListsDeclaredClassesAndBothSidesOfSubClassOf()
    {
        var content = ReadTurtle("""
            ex:Declared a owl:Class .
            ex:RdfsDeclared a rdfs:Class .
            ex:Child rdfs:subClassOf ex:Parent .
            ex:NotAClass ex:relatedTo ex:Declared .
            ex:Instance a ex:Declared .
            """);

        Assert.Equal(
            [Ex + "Child", Ex + "Declared", Ex + "Parent", Ex + "RdfsDeclared"],
            content.Classes!.Select(c => c.Uri));
        Assert.Empty(content.Predicates!);
        Assert.Empty(content.Relations!);
    }

    [Fact]
    public void Read_IgnoresBlankNodes()
    {
        var content = ReadTurtle("""
            [] a owl:Class .
            _:anonymous rdfs:subClassOf ex:Named .
            ex:Restricted rdfs:subClassOf [ a owl:Restriction ; owl:onProperty ex:p ; owl:someValuesFrom ex:Named ] .
            [] a owl:ObjectProperty ; rdfs:domain ex:Named ; rdfs:range ex:Named .
            """);

        Assert.Equal([Ex + "Named", Ex + "Restricted"], content.Classes!.Select(c => c.Uri));
        // The restriction is no superclass.
        Assert.Null(content.Classes!.Single(c => c.Uri == Ex + "Restricted").SubClassOf);
        Assert.Empty(content.Predicates!);
        Assert.Empty(content.Relations!);
    }

    [Fact]
    public void Read_SubClassOfIsTheDirectIriSuperclassesOrderedAndDistinct()
    {
        var content = ReadTurtle("""
            ex:Wall rdfs:subClassOf ex:Element, ex:Built, ex:Element .
            ex:Element rdfs:subClassOf ex:Product .
            """);

        var wall = content.Classes!.Single(c => c.Uri == Ex + "Wall");
        Assert.Equal([Ex + "Built", Ex + "Element"], wall.SubClassOf);
        Assert.Equal([Ex + "Product"], content.Classes!.Single(c => c.Uri == Ex + "Element").SubClassOf);
        Assert.Null(content.Classes!.Single(c => c.Uri == Ex + "Product").SubClassOf);
    }

    [Fact]
    public void Read_PredicatesAreObjectPropertiesAndPlainRdfProperties()
    {
        var content = ReadTurtle("""
            ex:object a owl:ObjectProperty .
            ex:objectAndDatatype a owl:DatatypeProperty, owl:ObjectProperty .
            ex:plain a rdf:Property ; rdfs:domain ex:A ; rdfs:range ex:B .
            ex:plainAndObject a rdf:Property, owl:ObjectProperty .
            ex:datatype a owl:DatatypeProperty ; rdfs:domain ex:A ; rdfs:range ex:B .
            ex:plainAndDatatype a rdf:Property, owl:DatatypeProperty ; rdfs:domain ex:A ; rdfs:range ex:B .
            ex:annotation a owl:AnnotationProperty .
            ex:plainAndAnnotation a rdf:Property, owl:AnnotationProperty .
            ex:undeclared rdfs:domain ex:A ; rdfs:range ex:B .
            """);

        Assert.Equal(
            [Ex + "object", Ex + "objectAndDatatype", Ex + "plain", Ex + "plainAndObject"],
            content.Predicates!.Select(p => p.Uri));
        Assert.Equal(Ex + "plain", Assert.Single(content.Relations!).PredicateUri);
    }

    [Fact]
    public void Read_DatatypeRangesAreNoObjects()
    {
        var content = ReadTurtle("""
            ex:mixed a rdf:Property ; rdfs:domain ex:A ;
                rdfs:range ex:B, xsd:string, rdfs:Literal, rdf:langString, rdf:PlainLiteral, rdf:HTML, rdf:XMLLiteral .
            ex:name a rdf:Property ; rdfs:domain ex:A ; rdfs:range xsd:string .
            ex:text a owl:ObjectProperty ; rdfs:domain ex:A ; rdfs:range rdfs:Literal, rdf:langString .
            """);

        // A relation without objects is not written; the predicate stays.
        Assert.Equal([Ex + "mixed", Ex + "name", Ex + "text"], content.Predicates!.Select(p => p.Uri));
        var relation = Assert.Single(content.Relations!);
        Assert.Equal(Ex + "mixed", relation.PredicateUri);
        Assert.Equal([Ex + "B"], relation.Objects);
    }

    [Fact]
    public void Read_PredicatesWithoutDomainOrRange_AreListedWithoutRelation()
    {
        var content = ReadTurtle("""
            ex:bare a owl:ObjectProperty .
            ex:onlyDomain a owl:ObjectProperty ; rdfs:domain ex:A .
            ex:onlyRange a owl:ObjectProperty ; rdfs:range ex:B .
            ex:full a owl:ObjectProperty ; rdfs:domain ex:A ; rdfs:range ex:B .
            """);

        Assert.Equal([Ex + "bare", Ex + "full", Ex + "onlyDomain", Ex + "onlyRange"], content.Predicates!.Select(p => p.Uri));
        Assert.All(content.Predicates!, p => Assert.Null(p.Label));
        var relation = Assert.Single(content.Relations!);
        Assert.Equal(Ex + "full", relation.PredicateUri);
        Assert.Equal([Ex + "A"], relation.Subjects);
        Assert.Equal([Ex + "B"], relation.Objects);
    }

    [Fact]
    public void Read_RelationSubjectsAndObjectsAreTheIriDomainsAndRangesOrderedWithoutClassExpressions()
    {
        var content = ReadTurtle("""
            ex:contains a owl:ObjectProperty ;
                rdfs:domain ex:Storey, ex:Building, [ a owl:Class ; owl:unionOf ( ex:Site ex:Zone ) ] ;
                rdfs:range ex:Space, ex:Element, ex:Space .
            ex:onlyUnion a owl:ObjectProperty ;
                rdfs:domain [ a owl:Class ; owl:unionOf ( ex:Site ex:Zone ) ] ;
                rdfs:range ex:Space .
            """);

        var relation = Assert.Single(content.Relations!);
        Assert.Equal(new OntologyRelationContent
        {
            Subjects = [Ex + "Building", Ex + "Storey"],
            PredicateUri = Ex + "contains",
            Objects = [Ex + "Element", Ex + "Space"],
        }, relation, JsonComparer<OntologyRelationContent>.Instance);
        Assert.Equal(2, content.Predicates!.Count);
    }

    [Theory]
    [InlineData("\"Wand\"@de, \"Wall\"@en, \"Mauer\"", "Wall")]
    [InlineData("\"Wand\"@de, \"Wall\"@en-GB", "Wall")]
    [InlineData("\"Wand\"@de, \"Wall\"@EN", "Wall")]
    [InlineData("\"wall\"@en, \"Wall\"@en", "Wall")]
    [InlineData("\"Wand\"@de, \"Mauer\"", "Mauer")]
    [InlineData("\"Mauer\"^^xsd:string, \"Wand\"@de", "Mauer")]
    [InlineData("\"Zwischenwand\", \"Mauer\"", "Mauer")]
    [InlineData("\"Wand\"@de, \"Muur\"@nl, \"Mur\"@fr", "Mur")]
    [InlineData("\"Wand\"@de, \"Éa\"@fr, \"Zz\"@fr", "Wand")]
    [InlineData("ex:notALiteral", null)]
    public void Read_LabelIsEnglishElseUntaggedElseTheFirstByValue(string labels, string? expected)
    {
        var content = ReadTurtle($"""
            ex:Wall a owl:Class ; rdfs:label {labels} .
            ex:wallOf a owl:ObjectProperty ; rdfs:label {labels} .
            """);

        Assert.Equal(expected, Assert.Single(content.Classes!).Label);
        Assert.Equal(expected, Assert.Single(content.Predicates!).Label);
    }

    [Fact]
    public void Read_WithoutLabel_HasNoLabel()
    {
        var content = ReadTurtle("ex:Wall a owl:Class .");

        Assert.Null(Assert.Single(content.Classes!).Label);
    }

    [Fact]
    public void Read_OrdersEverythingOrdinally()
    {
        var content = ReadTurtle("""
            ex:b a owl:Class ; rdfs:subClassOf ex:b2, ex:B2, ex:a2 .
            ex:B a owl:Class .
            ex:a a owl:Class .
            ex:q a owl:ObjectProperty ; rdfs:domain ex:b, ex:B, ex:a ; rdfs:range ex:b, ex:B, ex:a .
            ex:Q a owl:ObjectProperty ; rdfs:domain ex:a ; rdfs:range ex:a .
            ex:p a owl:ObjectProperty ; rdfs:domain ex:a ; rdfs:range ex:a .
            """);

        // Ordinal: upper case before lower case, unlike a culture-aware comparison.
        Assert.Equal(["B", "B2", "a", "a2", "b", "b2"], content.Classes!.Select(c => c.Uri[Ex.Length..]));
        Assert.Equal(["B2", "a2", "b2"], content.Classes!.Single(c => c.Uri == Ex + "b").SubClassOf!.Select(p => p[Ex.Length..]));
        Assert.Equal(["Q", "p", "q"], content.Predicates!.Select(p => p.Uri[Ex.Length..]));
        Assert.Equal(["Q", "p", "q"], content.Relations!.Select(r => r.PredicateUri[Ex.Length..]));
        var q = content.Relations!.Single(r => r.PredicateUri == Ex + "q");
        Assert.Equal(["B", "a", "b"], q.Subjects.Select(d => d[Ex.Length..]));
        Assert.Equal(["B", "a", "b"], q.Objects.Select(r => r[Ex.Length..]));
    }

    [Fact]
    public void Read_TheSameStatementsInAnotherOrder_GiveTheSameEvent()
    {
        var statements = new[]
        {
            "ex:Wall a owl:Class ; rdfs:label \"Wall\"@en, \"Wand\"@de .",
            "ex:Wall rdfs:subClassOf ex:Element .",
            "ex:Wall rdfs:subClassOf ex:Built .",
            "ex:Slab a owl:Class .",
            "ex:bounds a owl:ObjectProperty ; rdfs:domain ex:Wall, ex:Slab ; rdfs:range ex:Space .",
            "ex:touches a owl:ObjectProperty ; rdfs:label \"touches\" .",
        };

        var first = Serialize(ReadTurtle(string.Join('\n', statements)));
        var second = Serialize(ReadTurtle(string.Join('\n', statements.Reverse())));

        Assert.Equal(first, second);
        Assert.Equal(first, Serialize(ReadTurtle(string.Join('\n', statements))));
    }

    [Fact]
    public void Read_Ibpdi_ListsItsClassesPredicatesAndRelations()
    {
        var content = ReadFixture("IBPDI.ttl", OntologyValidator.FormatTurtle);

        Assert.Equal(134, content.Classes!.Count);
        Assert.Equal(290, content.Predicates!.Count);
        Assert.Equal(290, content.Relations!.Count);
        Assert.All(content.Relations!, r => Assert.Single(r.Subjects));
        Assert.All(content.Relations!, r => Assert.Single(r.Objects));
        Assert.All(content.Classes!, c => Assert.NotNull(c.Label));
        Assert.All(content.Predicates!, p => Assert.NotNull(p.Label));
        Assert.All(content.Classes!, c => Assert.Null(c.SubClassOf));
        // The ontology resource itself is no class.
        Assert.DoesNotContain(content.Classes!, c => c.Uri == "https://ibpdi.org/ontology/2.0/");

        Assert.Equal("https://ibpdi.org/ontology/2.0/AccessPanel", content.Classes![0].Uri);
        Assert.Equal("AccessPanel", content.Classes![0].Label);
        Assert.Equal("Address has Building",
            content.Predicates!.Single(p => p.Uri == "https://ibpdi.org/ontology/2.0/addressHasBuilding").Label);
        Assert.Equal(new OntologyRelationContent
        {
            Subjects = ["https://ibpdi.org/ontology/2.0/Address"],
            PredicateUri = "https://ibpdi.org/ontology/2.0/addressHasBuilding",
            Objects = ["https://ibpdi.org/ontology/2.0/Building"],
        }, content.Relations!.Single(r => r.PredicateUri.EndsWith("/addressHasBuilding")), JsonComparer<OntologyRelationContent>.Instance);
    }

    [Fact]
    public void Read_Gaeco_ListsItsLinkPredicate()
    {
        var content = ReadFixture("gaeco.ttl", OntologyValidator.FormatTurtle);

        Assert.Empty(content.Classes!);
        var predicate = Assert.Single(content.Predicates!);
        Assert.Equal("http://gaeco.example.org/links#BuildingHasIfcBuilding", predicate.Uri);
        Assert.Equal("building has ifc building", predicate.Label);
        Assert.Equal(new OntologyRelationContent
        {
            Subjects = ["https://ibpdi.org/ontology/2.0/Building"],
            PredicateUri = "http://gaeco.example.org/links#BuildingHasIfcBuilding",
            Objects = ["https://identifier.buildingsmart.org/uri/buildingsmart/ifc/4.3/class/IfcBuilding"],
        }, Assert.Single(content.Relations!), JsonComparer<OntologyRelationContent>.Instance);
    }

    [Fact]
    public void Read_RdfXml_FollowsTheSameRules()
    {
        var content = ReadFixture("building.rdf", OntologyValidator.FormatRdf);

        Assert.Equal(
            [Building + "Building", Building + "Room", Building + "Space", Building + "Storey"],
            content.Classes!.Select(c => c.Uri));
        Assert.Equal("Building", content.Classes![0].Label);
        Assert.Null(content.Classes![0].SubClassOf);
        Assert.Null(content.Classes![1].Label);
        Assert.Equal([Building + "Space"], content.Classes![1].SubClassOf);
        Assert.Equal("Storey", content.Classes![3].Label);

        // The datatype property "height" is no predicate.
        Assert.Equal([Building + "contains", Building + "isPartOf"], content.Predicates!.Select(p => p.Uri));
        Assert.Equal("contains", content.Predicates![0].Label);
        Assert.Equal(new OntologyRelationContent
        {
            Subjects = [Building + "Building"],
            PredicateUri = Building + "contains",
            Objects = [Building + "Room", Building + "Storey"],
        }, Assert.Single(content.Relations!), JsonComparer<OntologyRelationContent>.Instance);
    }

    [Fact]
    public void Read_GivesTheIriTheFileDeclaresItselfUnder()
    {
        var bytes = Encoding.UTF8.GetBytes(Prefixes + "<http://example.org/b> a owl:Ontology . <http://example.org/a> a owl:Ontology . ex:A a owl:Class .");

        OntologyReader.Read(new MemoryStream(bytes), OntologyValidator.FormatTurtle, out var iri);

        Assert.Equal("http://example.org/a", iri);
    }

    [Fact]
    public void Read_WithoutOntologyDeclaration_GivesNoIri()
    {
        OntologyReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(Prefixes + "ex:A a owl:Class .")), OntologyValidator.FormatTurtle, out var iri);

        Assert.Null(iri);
    }

    [Fact]
    public void Read_RdfXmlFixture_GivesItsIri()
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "building.rdf"));

        OntologyReader.Read(stream, OntologyValidator.FormatRdf, out var iri);

        Assert.Equal("http://example.org/building", iri);
    }

    [Fact]
    public void Read_SkipsAUtf8ByteOrderMark()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Prefixes + "ex:A a owl:Class .")).ToArray();

        var content = OntologyReader.Read(new MemoryStream(bytes), OntologyValidator.FormatTurtle);

        Assert.Equal(Ex + "A", Assert.Single(content.Classes!).Uri);
    }

    [Fact]
    public void Read_InvalidTurtle_Throws()
    {
        Assert.ThrowsAny<RdfException>(() => ReadTurtle("ex:A a owl:Class"));
    }

    [Fact]
    public void Read_InvalidRdfXml_Throws()
    {
        var ex = Record.Exception(() => OntologyReader.Read(
            new MemoryStream(Encoding.UTF8.GetBytes("<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><open>")),
            OntologyValidator.FormatRdf));

        Assert.True(ex is RdfException or XmlException, $"Unexpected {ex?.GetType()}");
    }

    [Fact]
    public void Read_UnknownFormat_Throws()
    {
        Assert.Throws<ArgumentException>(() => OntologyReader.Read(new MemoryStream(), "owl"));
    }

    [Fact]
    public void Read_KeepsNoIriOfTheFileAfterwards()
    {
        var iri = $"http://example.org/read-once-{Guid.NewGuid():N}#Thing";

        var content = ReadTurtle($"<{iri}> a owl:Class .");

        Assert.Equal([iri], content.Classes!.Select(c => c.Uri));
        // dotNetRdf's process-wide IRI cache would keep it for the life of the process.
        Assert.False(UriFactory.Root.TryGetUri(iri, out _));
    }

    private static OntologyUpserted ReadTurtle(string statements) =>
        OntologyReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(Prefixes + statements)), OntologyValidator.FormatTurtle);

    private static OntologyUpserted ReadFixture(string fileName, string format)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName));
        return OntologyReader.Read(stream, format);
    }

    private static string Serialize(OntologyUpserted content) => OntologyEventJson.Serialize(content);

    /// <summary>Compares records by their JSON form, including their lists.</summary>
    private sealed class JsonComparer<T> : IEqualityComparer<T>
    {
        public static readonly JsonComparer<T> Instance = new();

        public bool Equals(T? x, T? y) => JsonSerializer.Serialize(x, OntologyEventJson.Options) == JsonSerializer.Serialize(y, OntologyEventJson.Options);

        public int GetHashCode(T obj) => JsonSerializer.Serialize(obj, OntologyEventJson.Options).GetHashCode();
    }
}
