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
using VDS.RDF;
using VDS.RDF.Ontology;
using VDS.RDF.Parsing;
using VDS.RDF.Parsing.Handlers;

namespace Gaeco.Ontology.Api.Services;

/// <summary>
/// Reads an ontology file (Turtle or RDF/XML) into an <see cref="OntologyUpserted"/>, following the
/// rules documented on <see cref="OntologyClassContent"/>, <see cref="OntologyPredicateContent"/>
/// and <see cref="OntologyRelationContent"/>.
/// </summary>
/// <remarks>
/// The parser streams the triples into a collector that keeps only what the rules use
/// (<c>rdf:type</c>, <c>rdfs:label</c>, <c>rdfs:subClassOf</c>, <c>rdfs:domain</c>,
/// <c>rdfs:range</c>); no graph is built, and nothing of the file stays in memory after the read.
/// Everything is ordered ordinally, so the same file always
/// gives the same event. IRIs are the absolute form dotNetRdf parses them into; blank nodes are
/// ignored throughout.
/// </remarks>
public static class OntologyReader
{
    // Ranges that are datatypes, not classes; relations never point to them.
    private static readonly HashSet<string> Datatypes =
    [
        NamespaceMapper.RDFS + "Literal", RdfSpecsHelper.RdfLangString, NamespaceMapper.RDF + "PlainLiteral",
        NamespaceMapper.RDF + "HTML", RdfSpecsHelper.RdfXmlLiteral,
    ];

    /// <summary>Parses an ontology file and reads its classes, predicates and relations.</summary>
    /// <param name="content">The file content. A UTF-8 byte order mark is skipped; the stream is left open.</param>
    /// <param name="format">The file format, <see cref="OntologyValidator.FormatTurtle"/> or <see cref="OntologyValidator.FormatRdf"/>.</param>
    /// <returns>The event with the content; <c>OntologyId</c> and <c>Name</c> are left empty for the caller.</returns>
    /// <exception cref="RdfException">The content is not valid in the given format.</exception>
    /// <exception cref="System.Xml.XmlException">The RDF/XML content is not well-formed XML.</exception>
    public static OntologyUpserted Read(Stream content, string format) => Read(content, format, out _);

    /// <summary>
    /// Parses an ontology file as <see cref="Read(Stream, string)"/> does, and also gives the IRI the
    /// file declares itself under (the subject typed <c>owl:Ontology</c>, the first by value among
    /// several); <c>null</c> when it declares none.
    /// </summary>
    /// <param name="content">The file content; the stream is left open.</param>
    /// <param name="format">The file format.</param>
    /// <param name="ontologyIri">The IRI of the ontology, if the file declares one.</param>
    public static OntologyUpserted Read(Stream content, string format, out string? ontologyIri)
    {
        IRdfReader parser = format switch
        {
            OntologyValidator.FormatTurtle => new TurtleParser(),
            OntologyValidator.FormatRdf => new RdfXmlParser(),
            _ => throw new ArgumentException($"Unsupported ontology format '{format}'.", nameof(format)),
        };

        var triples = new TripleCollector();
        using (var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true))
        {
            // IRIs cached for this parse only: the default factory (UriFactory.Root) keeps every IRI of
            // every file read for the life of the process.
            parser.Load(triples, reader, new CachingUriFactory(null));
        }
        ontologyIri = triples.OntologyIri();
        return triples.ToEvent();
    }

    private const string OwlOntology = NamespaceMapper.OWL + "Ontology";

    private static bool IsDatatype(string iri) =>
        iri.StartsWith(NamespaceMapper.XMLSCHEMA, StringComparison.Ordinal) || Datatypes.Contains(iri);

    private static bool IsEnglish(string language) =>
        language.Equals("en", StringComparison.OrdinalIgnoreCase)
        || language.StartsWith("en-", StringComparison.OrdinalIgnoreCase);

    /// <summary>The triples the rules use, by subject IRI; IRI objects only, except for labels.</summary>
    private sealed class TripleCollector : BaseRdfHandler
    {
        private readonly Dictionary<string, HashSet<string>> _types = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ILiteralNode>> _labels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _superClasses = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _domains = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _ranges = new(StringComparer.Ordinal);
        private readonly HashSet<string> _subClassOfIris = new(StringComparer.Ordinal);

        public override bool AcceptsAll => true;

        protected override bool HandleTripleInternal(Triple t)
        {
            if (t.Predicate is not IUriNode predicate)
                return true;
            var subject = (t.Subject as IUriNode)?.Uri.AbsoluteUri;
            var @object = (t.Object as IUriNode)?.Uri.AbsoluteUri;

            switch (predicate.Uri.AbsoluteUri)
            {
                // Both sides are classes, also next to a blank node (a restriction, an anonymous class).
                case OntologyHelper.PropertySubClassOf:
                    if (subject is not null)
                        _subClassOfIris.Add(subject);
                    if (@object is not null)
                        _subClassOfIris.Add(@object);
                    if (subject is not null && @object is not null)
                        Add(_superClasses, subject, @object);
                    break;
                case OntologyHelper.PropertyType when subject is not null && @object is not null:
                    Add(_types, subject, @object);
                    break;
                case OntologyHelper.PropertyDomain when subject is not null && @object is not null:
                    Add(_domains, subject, @object);
                    break;
                case OntologyHelper.PropertyRange when subject is not null && @object is not null:
                    Add(_ranges, subject, @object);
                    break;
                case OntologyHelper.PropertyLabel when subject is not null && t.Object is ILiteralNode label:
                    if (!_labels.TryGetValue(subject, out var labels))
                        _labels[subject] = labels = [];
                    labels.Add(label);
                    break;
            }
            return true;
        }

        protected override bool HandleQuadInternal(Triple t, IRefNode graph) => HandleTripleInternal(t);

        public OntologyUpserted ToEvent()
        {
            var classes = new HashSet<string>(_subClassOfIris, StringComparer.Ordinal);
            classes.UnionWith(SubjectsOfType(OntologyHelper.OwlClass, OntologyHelper.RdfsClass));

            // rdf:Property counts unless the property is typed as a datatype or annotation property.
            var notPredicates = SubjectsOfType(OntologyHelper.OwlDatatypeProperty, OntologyHelper.OwlAnnotationProperty)
                .ToHashSet(StringComparer.Ordinal);
            var predicates = SubjectsOfType(OntologyHelper.OwlObjectProperty)
                .Concat(SubjectsOfType(OntologyHelper.RdfProperty).Where(p => !notPredicates.Contains(p)))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();

            return new OntologyUpserted
            {
                Classes = classes
                    .Order(StringComparer.Ordinal)
                    .Select(c => new OntologyClassContent { Uri = c, Label = ChooseLabel(c), SubClassOf = Ordered(_superClasses, c) })
                    .ToList(),
                Predicates = predicates
                    .Select(p => new OntologyPredicateContent { Uri = p, Label = ChooseLabel(p) })
                    .ToList(),
                Relations = predicates
                    .Select(p => (Uri: p, Subjects: Ordered(_domains, p), Objects: Ordered(_ranges, p)?.Where(o => !IsDatatype(o)).ToList()))
                    .Where(r => r.Subjects is not null && r.Objects is { Count: > 0 })
                    .Select(r => new OntologyRelationContent { Subjects = r.Subjects!, PredicateUri = r.Uri, Objects = r.Objects! })
                    .ToList(),
            };
        }

        public string? OntologyIri() => SubjectsOfType(OwlOntology).Order(StringComparer.Ordinal).FirstOrDefault();

        private static void Add(Dictionary<string, HashSet<string>> map, string subject, string @object)
        {
            if (!map.TryGetValue(subject, out var objects))
                map[subject] = objects = new HashSet<string>(StringComparer.Ordinal);
            objects.Add(@object);
        }

        private IEnumerable<string> SubjectsOfType(params string[] types) =>
            _types.Where(t => types.Any(t.Value.Contains)).Select(t => t.Key);

        /// <summary>The objects of <paramref name="subject"/>, ordered; <c>null</c> if there are none.</summary>
        private static List<string>? Ordered(Dictionary<string, HashSet<string>> map, string subject) =>
            map.TryGetValue(subject, out var objects) ? objects.Order(StringComparer.Ordinal).ToList() : null;

        /// <summary>An English label, else one without language tag, else any; the first by value among several.</summary>
        private string? ChooseLabel(string subject)
        {
            if (!_labels.TryGetValue(subject, out var labels))
                return null;

            var candidates = labels.Where(l => IsEnglish(l.Language)).ToList();
            if (candidates.Count == 0)
                candidates = labels.Where(l => string.IsNullOrEmpty(l.Language)).ToList();
            if (candidates.Count == 0)
                candidates = labels;

            return candidates.Select(l => l.Value).Min(StringComparer.Ordinal);
        }
    }
}
