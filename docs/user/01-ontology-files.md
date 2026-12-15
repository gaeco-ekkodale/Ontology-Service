# Ontology files

The guideline says what exists: the classifications and their properties. The ontology says how
they may be connected. The event router rejects a relation the ontologies do not allow, so **a
relation missing from every ontology cannot be created in gaeco**.

## The file

One file in Turtle (`.ttl`) or RDF/XML (`.rdf`). Classes, one per classification:

```turtle
@prefix rdfs: <http://www.w3.org/2000/01/rdf-schema#> .
@prefix owl:  <http://www.w3.org/2002/07/owl#> .
@prefix ibpdi: <https://ibpdi.org/ontology/2.0/> .

ibpdi:Floor a rdfs:Class ;
    rdfs:label "Floor" .
```

Relations as object properties with a domain and a range:

```turtle
ibpdi:componentHasFloor a owl:ObjectProperty ;
    rdfs:label "Component has Floor" ;
    rdfs:domain ibpdi:Component ;
    rdfs:range  ibpdi:Floor .
```

- A class is an IRI declared as `owl:Class` or `rdfs:Class`, or used with `rdfs:subClassOf`. Class
  IRIs must be the identifiers of guideline classifications; a class no guideline declares
  contributes nothing.
- A predicate is an `owl:ObjectProperty`, or an `rdf:Property` that is not also a datatype or
  annotation property. `rdfs:domain` is where the relation starts, `rdfs:range` where it points;
  ranges that are datatypes (`xsd:string`) are ignored. Relations are directional.
- `rdfs:label` is what the UI shows; write it as a readable phrase. An English label wins over one
  without language tag.
- Only `rdf:type`, `rdfs:label`, `rdfs:subClassOf`, `rdfs:domain` and `rdfs:range` are read. No
  inference: a class matches a relation only if it is listed itself.
- A file that declares an `owl:Ontology` IRI replaces the ontology stored under that IRI.

The ontologies gaeco ships (IBPDI, IFC 4.3 relations, Brick, gaeco links) are packages in the
[gaeco repository](https://github.com/gaeco-ekkodale/gaeco), e.g. `demodata/models/ibpdi/IBPDI.ttl`.
An app brings its own as a `*.ttl` in its package
([app-boilerplate](https://github.com/gaeco-ekkodale/app-boilerplate)).
