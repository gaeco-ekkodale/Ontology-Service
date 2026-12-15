// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Projection.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Gaeco.Ontology.Contracts;
using static Gaeco.Ontology.Projection.Tests.TestEvents;

namespace Gaeco.Ontology.Projection.Tests;

public sealed class OntologyCatalogTests(Containers containers) : IAsyncLifetime
{
    private const string RooftopUnit = "ext:RooftopUnit";
    private const string Machine = "ext:Machine";
    private const string Serves = "ext:serves";
    private const string Undeclared = "ext:undeclared";

    private DbProjection _projection = null!;

    public async ValueTask InitializeAsync() => _projection = await DbProjection.CreateAsync(containers);

    public async ValueTask DisposeAsync()
    {
        if (_projection is not null)
            await _projection.DisposeAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A second ontology that extends Brick's hierarchy (a subclass and a second parent of AHU),
    /// declares <c>brick:feeds</c> once more, differently, and has a relation whose predicate it
    /// does not declare.
    /// </summary>
    private static OntologyUpserted Extension() => Upsert(O2, "Extension",
        [
            Class(RooftopUnit, "Rooftop unit", Ahu),
            Class(Ahu, "Air handling unit", Machine),
            Class(Machine, "Machine"),
        ],
        [Predicate(Feeds, "versorgt"), Predicate(Serves, "serves")],
        [
            Relation([Equipment], Feeds, [Room]),
            Relation([Ahu], Serves, [Room]),
            Relation([RooftopUnit], Undeclared, [Point]),
        ]);

    [Fact]
    public async Task GetOntologiesAsync_OrderedOrdinallyByNameThenId()
    {
        // "brick" sorts after "Extension" ordinally (lower case after upper case); two share a name.
        await _projection.ApplyAsync(Extension(), Brick(O3, "brick"), Brick(O1, "Extension"));

        var ontologies = await _projection.CatalogAsync(c => c.GetOntologiesAsync(Ct));

        Assert.Equal([(O1, "Extension"), (O2, "Extension"), (O3, "brick")], ontologies.Select(o => (o.OntologyId, o.Name)));
        var rows = await _projection.RowsAsync<ProjectedOntology>();
        Assert.All(ontologies, o => Assert.Equal(rows.Single(r => r.OntologyId == o.OntologyId).UpdatedAt, o.UpdatedAt));
    }

    [Fact]
    public async Task GetVersionAsync_ChangesWithEveryChangeOfTheProjectionOnly()
    {
        async Task<OntologyProjectionVersion> Version() => await _projection.CatalogAsync(c => c.GetVersionAsync(Ct));
        Assert.Equal(new OntologyProjectionVersion(0, null), await Version());

        await _projection.ApplyAsync(Brick(), Extension());
        var first = await Version();
        Assert.Equal(2, first.OntologyCount);
        Assert.Equal((await _projection.RowsAsync<ProjectedOntology>()).Max(o => o.UpdatedAt), first.UpdatedAt);

        // Identical content changes nothing, not even the time.
        await _projection.ApplyAsync(Brick());
        Assert.Equal(first, await Version());

        await _projection.ApplyAsync(Brick(name: "Brick 1.4"));
        var second = await Version();
        Assert.Equal(2, second.OntologyCount);
        Assert.True(second.UpdatedAt > first.UpdatedAt);

        await _projection.ApplyAsync(Delete(O2));
        Assert.Equal(new OntologyProjectionVersion(1, second.UpdatedAt), await Version());
    }

    [Fact]
    public async Task FindClassAsync_DeclaredInTwoOntologies_MergesLabelSuperClassesAndOntologies()
    {
        // Applied in reverse: the label comes from the smallest ontology id, not the first event.
        await _projection.ApplyAsync(Extension(), Brick());

        var ahu = await _projection.CatalogAsync(c => c.FindClassAsync(Ahu, Ct));
        var machine = await _projection.CatalogAsync(c => c.FindClassAsync(Machine, Ct));

        Assert.NotNull(ahu);
        Assert.Equal((Ahu, "AHU"), (ahu.Uri, ahu.Label));
        Assert.Equal([HvacEquipment, Machine], ahu.SubClassOf);
        Assert.Equal([O1, O2], ahu.OntologyIds);
        Assert.NotNull(machine);
        Assert.Equal("Machine", machine.Label);
        Assert.Empty(machine.SubClassOf);
        Assert.Equal([O2], machine.OntologyIds);
        Assert.Null(await _projection.CatalogAsync(c => c.FindClassAsync("brick:Unknown", Ct)));
    }

    [Fact]
    public async Task FindClassAsync_FirstOntologyWithoutLabel_TakesTheNextLabel()
    {
        await _projection.ApplyAsync(Upsert(O1, "A", [Class(Ahu, null)]), Upsert(O2, "B", [Class(Ahu, "AHU")]));

        Assert.Equal("AHU", (await _projection.CatalogAsync(c => c.FindClassAsync(Ahu, Ct)))!.Label);
    }

    [Fact]
    public async Task GetClassHierarchyAsync_HierarchyAcrossOntologies_WalksSuperAndSubClassesNearestFirst()
    {
        await _projection.ApplyAsync(Brick(), Extension());

        var hierarchy = await HierarchyAsync();

        // AHU's superclasses come from both ontologies, Equipment only through Brick's HVAC_Equipment.
        Assert.Equal([Ahu, HvacEquipment, Machine, Equipment], hierarchy.GetSuperClasses(RooftopUnit));
        Assert.Empty(hierarchy.GetSuperClasses(Equipment));
        Assert.Empty(hierarchy.GetSuperClasses("brick:Unknown"));
        Assert.Equal([HvacEquipment, Ahu, RooftopUnit], hierarchy.GetSubClasses(Equipment));
        Assert.Equal([Ahu, RooftopUnit], hierarchy.GetSubClasses(Machine));
        Assert.Empty(hierarchy.GetSubClasses(RooftopUnit));
    }

    [Fact]
    public async Task GetClassHierarchyAsync_Cycles_TerminateWithoutTheClassItself()
    {
        // A → B → C → A, C → E, and D its own superclass.
        await _projection.ApplyAsync(Upsert(O1, "Cyclic",
            [Class("A", null, "B"), Class("B", null, "C"), Class("C", null, "A", "E"), Class("D", null, "D"), Class("E", null)]));
        // The same edge in a second ontology counts once.
        await _projection.ApplyAsync(Upsert(O2, "Repeated", [Class("A", null, "B")]));

        var hierarchy = await HierarchyAsync();

        Assert.Equal(["B", "C", "E"], hierarchy.GetSuperClasses("A"));
        Assert.Equal(["C", "B"], hierarchy.GetSubClasses("A"));
        Assert.Equal(["C", "B", "A"], hierarchy.GetSubClasses("E"));
        Assert.Empty(hierarchy.GetSuperClasses("D"));
        Assert.Empty(hierarchy.GetSubClasses("D"));
    }

    [Fact]
    public async Task GetClassHierarchyAsync_AfterTheOntologyWasReplaced_ForgetsDroppedEdges()
    {
        await _projection.ApplyAsync(Brick(), Extension());

        await _projection.ApplyAsync(Upsert(O2, "Extension", [Class(RooftopUnit, "Rooftop unit", Ahu)]));

        Assert.Equal([Ahu, HvacEquipment, Equipment], (await HierarchyAsync()).GetSuperClasses(RooftopUnit));

        await _projection.ApplyAsync(Delete(O2));

        Assert.Empty((await HierarchyAsync()).GetSuperClasses(RooftopUnit));
    }

    [Fact]
    public async Task GetPredicatesAsync_TwoOntologies_ReturnsEveryDeclaredPredicateOncePerOntology()
    {
        await _projection.ApplyAsync(Brick(), Extension());

        var predicates = await _projection.CatalogAsync(c => c.GetPredicatesAsync(Ct));

        // brick:controls has no relations, ext:undeclared only relations.
        Assert.Equal(
            [
                new OntologyPredicate(Controls, "controls", O1),
                new OntologyPredicate(Feeds, "feeds", O1),
                new OntologyPredicate(Feeds, "versorgt", O2),
                new OntologyPredicate(HasLocation, "has location", O1),
                new OntologyPredicate(HasPoint, "has point", O1),
                new OntologyPredicate(IsPointOf, "is point of", O1),
                new OntologyPredicate(Serves, "serves", O2),
            ],
            predicates);
    }

    [Fact]
    public async Task GetRelationsOfClassesAsync_EveryClass_ReturnsOneRecordPerOntologyAndPredicate()
    {
        await _projection.ApplyAsync(Brick(), Extension());

        var relations = await _projection.CatalogAsync(c => c.GetRelationsOfClassesAsync(
            [Equipment, HvacEquipment, Ahu, Location, Room, Point, Sensor, TemperatureSensor, RooftopUnit, Machine], Ct));

        Assert.Equal(
            [(Feeds, O1), (Feeds, O2), (HasLocation, O1), (HasPoint, O1), (IsPointOf, O1), (Serves, O2), (Undeclared, O2)],
            relations.Select(r => (r.PropertyUri, r.OntologyId)));
        Assert.Equal(Json(new OntologyRelation([Equipment], Feeds, "feeds", [Equipment, Location], O1)), Json(relations[0]));
        Assert.Equal(Json(new OntologyRelation([Equipment], Feeds, "versorgt", [Room], O2)), Json(relations[1]));
        Assert.Equal([Equipment, Point], relations[2].Subjects);
        // A predicate the ontology does not declare still has its relation, without a label.
        Assert.Equal(Json(new OntologyRelation([RooftopUnit], Undeclared, null, [Point], O2)), Json(relations[6]));
    }

    [Fact]
    public async Task GetRelationsOfClassesAsync_ClassAmongSubjectsOrObjects_ReturnsExactMatchesOnly()
    {
        await _projection.ApplyAsync(Brick(), Extension());

        var ofLocation = await _projection.CatalogAsync(c => c.GetRelationsOfClassesAsync([Location], Ct));
        // Room is a Location, but only the relations listing Room itself match.
        var ofRoom = await _projection.CatalogAsync(c => c.GetRelationsOfClassesAsync([Room], Ct));
        var ofPoint = await _projection.CatalogAsync(c => c.GetRelationsOfClassesAsync([Point], Ct));

        Assert.Equal([(Feeds, O1), (HasLocation, O1), (HasPoint, O1), (IsPointOf, O1)], ofLocation.Select(r => (r.PropertyUri, r.OntologyId)));
        Assert.Equal([(Feeds, O2), (Serves, O2)], ofRoom.Select(r => (r.PropertyUri, r.OntologyId)));
        Assert.Equal([(HasLocation, O1), (HasPoint, O1), (IsPointOf, O1), (Undeclared, O2)], ofPoint.Select(r => (r.PropertyUri, r.OntologyId)));
        // The records carry all subjects and objects, not only the matching one.
        Assert.Equal([Equipment, Location], ofLocation[0].Objects);
        Assert.Empty(await _projection.CatalogAsync(c => c.GetRelationsOfClassesAsync(["brick:Unknown"], Ct)));
    }

    [Fact]
    public async Task RelationSuggestions_ClassWithSuperClasses_FindsRelationsAndExpandsObjectsWithSubClasses()
    {
        // The InstanceService case: which relations can an AHU have, and to which classes?
        await _projection.ApplyAsync(Brick(), Extension());

        var (relations, hierarchy) = await _projection.CatalogAsync(async c =>
        {
            var hierarchy = await c.GetClassHierarchyAsync(Ct);
            var relations = await c.GetRelationsOfClassesAsync([Ahu, .. hierarchy.GetSuperClasses(Ahu)], Ct);
            return (relations, hierarchy);
        });
        var classAndSupers = hierarchy.GetSuperClasses(Ahu).Prepend(Ahu).ToHashSet();
        var asSubject = relations
            .Where(r => r.Subjects.Any(classAndSupers.Contains))
            .ToDictionary(
                r => (r.PropertyUri, r.OntologyId),
                r => r.Objects.SelectMany(o => hierarchy.GetSubClasses(o).Prepend(o)).Order(StringComparer.Ordinal).ToArray());

        Assert.Equal(
            [(Feeds, O1), (Feeds, O2), (HasLocation, O1), (HasPoint, O1), (IsPointOf, O1), (Serves, O2)],
            relations.Select(r => (r.PropertyUri, r.OntologyId)));
        Assert.Equal([Ahu, Equipment, HvacEquipment, Location, Room, RooftopUnit], asSubject[(Feeds, O1)]);
        Assert.Equal([Room], asSubject[(Serves, O2)]);
        Assert.Equal([Point, Sensor, TemperatureSensor], asSubject[(HasPoint, O1)]);
        // isPointOf only has AHU's superclass Equipment among its objects.
        Assert.False(asSubject.ContainsKey((IsPointOf, O1)));
    }

    [Fact]
    public async Task GetRelationsOfClassesAsync_NoClasses_ReturnsEmpty()
    {
        await _projection.ApplyAsync(Brick());

        Assert.Empty(await _projection.CatalogAsync(c => c.GetRelationsOfClassesAsync([], Ct)));
    }

    [Fact]
    public async Task GetPredicatesBetweenAsync_SubjectAndObjectClass_MatchesOneRelationExactly()
    {
        await _projection.ApplyAsync(Brick(), Extension());

        async Task<IReadOnlyList<OntologyPredicate>> Between(string subject, string @object) =>
            await _projection.CatalogAsync(c => c.GetPredicatesBetweenAsync(subject, @object, Ct));

        Assert.Equal([new OntologyPredicate(Feeds, "feeds", O1), new OntologyPredicate(HasLocation, "has location", O1)], await Between(Equipment, Location));
        Assert.Equal([new OntologyPredicate(HasPoint, "has point", O1)], await Between(Location, Point));
        Assert.Equal([HasLocation, IsPointOf], (await Between(Point, Location)).Select(p => p.Uri));
        Assert.Equal([new OntologyPredicate(Feeds, "versorgt", O2)], await Between(Equipment, Room));
        // No hierarchy: AHU is Equipment, but only ext:serves lists AHU itself.
        Assert.Equal([new OntologyPredicate(Serves, "serves", O2)], await Between(Ahu, Room));
        Assert.Equal([new OntologyPredicate(Undeclared, null, O2)], await Between(RooftopUnit, Point));
        Assert.Empty(await Between(Room, Ahu));
        // Subject and object of different relations do not combine.
        Assert.Empty(await Between(Point, Point));
    }

    [Fact]
    public async Task GetPredicatesAsync_LabelRecipe_TakesTheSmallestOntologyIdWithALabel()
    {
        await _projection.ApplyAsync(
            Upsert(O2, "Second", [], [Predicate("p1", "one from 2"), Predicate("p2", "two from 2")]),
            Upsert(O1, "First", [], [Predicate("p1", null), Predicate("p2", "two"), Predicate("p3", null)]));

        // As the README shows it: ordered by IRI, then ontology id, so the first labelled one wins.
        var labels = (await _projection.CatalogAsync(c => c.GetPredicatesAsync(Ct)))
            .Where(p => p.Label is not null)
            .DistinctBy(p => p.Uri)
            .ToDictionary(p => p.Uri, p => p.Label!);

        Assert.Equal(new Dictionary<string, string> { ["p1"] = "one from 2", ["p2"] = "two" }, labels);
    }

    [Fact]
    public async Task OntologyQueries_Entities_AreUntrackedAndReadOnly()
    {
        await _projection.ApplyAsync(Brick());

        await using var scope = _projection.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<IOntologyQueries>();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
        db.HandledEvents.Add(new HandledEvent { Hook = "Note", OntologyId = O1 });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        var joined = await (
            from handled in db.HandledEvents
            join ontology in queries.Ontologies on handled.OntologyId equals ontology.OntologyId
            where handled.Hook == "Note"
            select ontology.Name).ToListAsync(Ct);
        var labelsOfSubjects = await queries.RelationClasses
            .Where(s => s.PropertyUri == HasPoint && s.Role == OntologyRelationRole.Subject)
            .Join(queries.Classes, s => new { s.OntologyId, Uri = s.ClassUri }, c => new { c.OntologyId, c.Uri }, (s, c) => c.Label)
            .ToListAsync(Ct);

        Assert.Equal(["Brick"], joined);
        Assert.Equal(["Equipment", "Location"], labelsOfSubjects.Order());
        Assert.Single(await queries.Ontologies.ToListAsync(Ct));
        Assert.Equal(5, await queries.SubClassOf.CountAsync(Ct));
        Assert.Equal(5, await queries.Predicates.CountAsync(Ct));
        Assert.Equal(6, await queries.RelationClasses.CountAsync(r => r.Role == OntologyRelationRole.Object, Ct));
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.False(typeof(ProjectedOntologyClass).GetProperty(nameof(ProjectedOntologyClass.Label))!.SetMethod!.IsPublic);
    }

    private Task<OntologyClassHierarchy> HierarchyAsync() => _projection.CatalogAsync(c => c.GetClassHierarchyAsync(Ct));
}
