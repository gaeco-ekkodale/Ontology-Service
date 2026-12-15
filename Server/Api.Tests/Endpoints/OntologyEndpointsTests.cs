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
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FastEndpoints.Testing;
using Gaeco.Ontology.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Validation;
using Gaeco.Ontology.Infrastructure;

namespace Gaeco.Ontology.Api.Tests.Endpoints;

/// <summary>
/// Verifies the HTTP contract of the ontology endpoints (routes, verbs, status codes, JSON shape,
/// headers, auth) as the former MVC controller served it.
/// </summary>
public class OntologyEndpointsTests(OntologyApiFixture App) : TestBase<OntologyApiFixture>
{
    private const string Turtle = """
        @prefix ex: <http://example.org/> .
        @prefix owl: <http://www.w3.org/2002/07/owl#> .
        @prefix rdfs: <http://www.w3.org/2000/01/rdf-schema#> .
        ex:Wall a owl:Class ;
            rdfs:label "Wand"@de, "Wall \"outer\""@en .
        """;

    private const string RdfXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:owl="http://www.w3.org/2002/07/owl#">
          <owl:ObjectProperty rdf:about="http://example.org/contains"/>
        </rdf:RDF>
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upload_WithValidTurtle_Returns201WithLocationAndCamelCaseBody()
    {
        using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology", Turtle, "My Ontology.ttl");

        Assert.Equal(HttpStatusCode.Created, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        var root = json.RootElement;
        var id = root.GetProperty("id").GetGuid();
        Assert.Equal($"http://localhost/Ontology/{id}", rsp.Headers.Location?.ToString());
        Assert.Equal("My Ontology", root.GetProperty("name").GetString());
        Assert.Equal("My Ontology.ttl", root.GetProperty("fileName").GetString());
        Assert.Equal("ttl", root.GetProperty("format").GetString());
        Assert.Equal("text/turtle", root.GetProperty("contentType").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount(Turtle), root.GetProperty("size").GetInt64());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("etag").GetString()));
        Assert.True(root.TryGetProperty("createdAt", out _));
        Assert.True(root.TryGetProperty("updatedAt", out _));
        Assert.Equal(1, root.GetProperty("classCount").GetInt32());
        Assert.Equal(0, root.GetProperty("predicateCount").GetInt32());
        Assert.Equal(0, root.GetProperty("relationCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("iri").ValueKind);
        Assert.Equal("admin", root.GetProperty("owner").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("archivedFrom").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("archivedAt").ValueKind);
        Assert.Equal(16, root.EnumerateObject().Count());
    }

    [Fact]
    public async Task Upload_WithUnsupportedFile_Returns400ProblemWithTheIssue()
    {
        using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology", "invalid content", "ontology.txt");

        await AssertRejectedAsync(rsp, "UnsupportedFormat", "File is not a turtle or rdf file.");
    }

    [Fact]
    public async Task Upload_WithoutClassesOrPredicates_Returns400ProblemWithTheIssue()
    {
        using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology", "@prefix ex: <http://example.org/> . ex:s ex:p ex:o .", "empty.ttl");

        await AssertRejectedAsync(rsp, "NoContent", "File contains no classes or predicates.");
    }

    [Fact]
    public async Task Check_TellsWhatTheFileDeclaresAndStoresNothing()
    {
        const string turtle = """
            @prefix ex: <http://example.org/> .
            @prefix rdfs: <http://www.w3.org/2000/01/rdf-schema#> .
            @prefix owl: <http://www.w3.org/2002/07/owl#> .
            ex:Wall a owl:Class .
            ex:hasWindow a owl:ObjectProperty ; rdfs:domain ex:Wall ; rdfs:range ex:Window .
            """;

        using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology/check", turtle, "walls.ttl");

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        var root = json.RootElement;
        Assert.True(root.GetProperty("canPublish").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("updates").ValueKind);
        Assert.Equal(1, root.GetProperty("predicateCount").GetInt32());
        Assert.Equal(1, root.GetProperty("relationCount").GetInt32());
        Assert.Equal(
            ["http://example.org/Wall", "http://example.org/Window"],
            root.GetProperty("classUris").EnumerateArray().Select(uri => uri.GetString()));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("iri").ValueKind);

        using var list = await App.AuthenticatedClient.GetAsync("/ontologies", Ct);
        using var listed = JsonDocument.Parse(await list.Content.ReadAsStringAsync(Ct));
        Assert.DoesNotContain(listed.RootElement.EnumerateArray(), o => o.GetProperty("fileName").GetString() == "walls.ttl");
    }

    [Fact]
    public async Task Check_AndUpload_GiveTheIriTheFileDeclares()
    {
        const string turtle = """
            @prefix ex: <http://example.org/> .
            @prefix owl: <http://www.w3.org/2002/07/owl#> .
            <http://example.org/walls> a owl:Ontology .
            ex:Wall a owl:Class .
            """;

        using var check = await SendFileAsync(HttpMethod.Post, "/Ontology/check", turtle, "declared.ttl");
        using var checkJson = JsonDocument.Parse(await check.Content.ReadAsStringAsync(Ct));
        Assert.Equal("http://example.org/walls", checkJson.RootElement.GetProperty("iri").GetString());

        using var upload = await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "declared.ttl");
        using var uploadJson = JsonDocument.Parse(await upload.Content.ReadAsStringAsync(Ct));
        Assert.Equal("http://example.org/walls", uploadJson.RootElement.GetProperty("iri").GetString());
    }

    [Fact]
    public async Task Upload_OfAStoredIri_ReplacesItForItsOwnerAndIs409ForAnother()
    {
        var turtle = DeclaringTurtle("http://example.org/owned");
        using var created = await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "owned.ttl", owner: "pkg-a");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct));
        var id = createdJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("pkg-a", createdJson.RootElement.GetProperty("owner").GetString());

        using (var again = await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "renamed.ttl", owner: "pkg-a"))
        {
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            using var json = JsonDocument.Parse(await again.Content.ReadAsStringAsync(Ct));
            Assert.Equal(id, json.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("renamed", json.RootElement.GetProperty("name").GetString());
        }

        foreach (var owner in new[] { "pkg-b", null })
        {
            using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "other.ttl", owner);
            await AssertOwnerConflictAsync(rsp, "pkg-a");
        }

        using var scope = App.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<OntologyDbContext>().Ontologies
            .CountAsync(o => o.Iri == "http://example.org/owned", Ct));
    }

    [Fact]
    public async Task Upload_WithoutIri_ReplacesTheOneOfTheSameOwnerAndFileName()
    {
        using var first = await SendFileAsync(HttpMethod.Post, "/Ontology", Turtle, "no-iri-owned.ttl", owner: "pkg-c");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var again = await SendFileAsync(HttpMethod.Post, "/Ontology", Turtle, "no-iri-owned.ttl", owner: "pkg-c");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        using var other = await SendFileAsync(HttpMethod.Post, "/Ontology", Turtle, "no-iri-owned.ttl", owner: "pkg-d");
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
    }

    [Fact]
    public async Task Update_OfAnOntologyOfAnotherOwner_Returns409()
    {
        using var created = await SendFileAsync(HttpMethod.Post, "/Ontology", DeclaringTurtle("http://example.org/put"), "put.ttl", owner: "pkg-a");
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct));
        var id = json.RootElement.GetProperty("id").GetGuid();

        using var rsp = await SendFileAsync(HttpMethod.Put, $"/Ontology/{id}", Turtle, "put.ttl");

        await AssertOwnerConflictAsync(rsp, "pkg-a");
    }

    [Theory]
    [InlineData("pkg-a")]
    [InlineData(null)]
    public async Task Update_ToTheIriOfAnotherOntology_Returns409IriTakenForEveryOwner(string? holder)
    {
        var name = $"taken-{holder ?? "admin"}";
        var turtle = DeclaringTurtle($"http://example.org/{name}");
        (await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, $"{name}.ttl", owner: holder)).Dispose();
        var id = await UploadAsync($"{name}-admins.ttl");

        using (var check = await SendFileAsync(HttpMethod.Post, $"/Ontology/check?replaces={id}", turtle, $"{name}-admins.ttl"))
        {
            using var json = JsonDocument.Parse(await check.Content.ReadAsStringAsync(Ct));
            Assert.Equal("IriTaken", Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
        }

        using var rsp = await SendFileAsync(HttpMethod.Put, $"/Ontology/{id}", turtle, $"{name}-admins.ttl");

        Assert.Equal(HttpStatusCode.Conflict, rsp.StatusCode);
        using var body = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.False(body.RootElement.TryGetProperty("owner", out _));
        Assert.Equal("IriTaken", Assert.Single(body.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Archive_HandsTheOntologyToTheAdminAndItsPackageTakesItBack()
    {
        var turtle = DeclaringTurtle("http://example.org/archived");
        using var created = await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "archived.ttl", owner: "pkg-a");
        using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct));
        var id = createdJson.RootElement.GetProperty("id").GetGuid();

        using (var archived = await App.AuthenticatedClient.PostAsync($"/Ontology/{id}/archive", null, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
            using var json = JsonDocument.Parse(await archived.Content.ReadAsStringAsync(Ct));
            Assert.Equal("admin", json.RootElement.GetProperty("owner").GetString());
            Assert.Equal("pkg-a", json.RootElement.GetProperty("archivedFrom").GetString());
            Assert.NotEqual(JsonValueKind.Null, json.RootElement.GetProperty("archivedAt").ValueKind);
        }

        // Archiving again keeps where it came from; the published content stays.
        using (var again = await App.AuthenticatedClient.PostAsync($"/Ontology/{id}/archive", null, Ct))
        {
            using var json = JsonDocument.Parse(await again.Content.ReadAsStringAsync(Ct));
            Assert.Equal("pkg-a", json.RootElement.GetProperty("archivedFrom").GetString());
        }
        Assert.NotEmpty(await UpsertedBodyAsync(id));

        using (var other = await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "archived.ttl", owner: "pkg-b"))
            await AssertOwnerConflictAsync(other, "admin");

        using var back = await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "archived.ttl", owner: "pkg-a");
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        using var taken = JsonDocument.Parse(await back.Content.ReadAsStringAsync(Ct));
        Assert.Equal(id, taken.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("pkg-a", taken.RootElement.GetProperty("owner").GetString());
        Assert.Equal(JsonValueKind.Null, taken.RootElement.GetProperty("archivedFrom").ValueKind);
    }

    [Fact]
    public async Task Archive_WithNonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await App.AuthenticatedClient.PostAsync($"/Ontology/{Guid.NewGuid()}/archive", null, Ct);

        await AssertNotFoundProblemAsync(rsp);
    }

    [Fact]
    public async Task Check_OfAnOntologyOfAnotherOwner_ReportsTheOwnerConflict()
    {
        var turtle = DeclaringTurtle("http://example.org/checked");
        (await SendFileAsync(HttpMethod.Post, "/Ontology", turtle, "checked.ttl", owner: "pkg-a")).Dispose();

        using (var own = await SendFileAsync(HttpMethod.Post, "/Ontology/check", turtle, "checked.ttl", owner: "pkg-a"))
        {
            using var json = JsonDocument.Parse(await own.Content.ReadAsStringAsync(Ct));
            Assert.True(json.RootElement.GetProperty("canPublish").GetBoolean());
            Assert.Equal("checked", json.RootElement.GetProperty("updates").GetString());
        }

        using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology/check", turtle, "checked.ttl", owner: "pkg-b");

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var check = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.False(check.RootElement.GetProperty("canPublish").GetBoolean());
        var issue = Assert.Single(check.RootElement.GetProperty("issues").EnumerateArray());
        Assert.Equal("OwnerConflict", issue.GetProperty("code").GetString());
        Assert.Contains("package 'pkg-a'", issue.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Check_WithTheOntologyItReplaces_NamesIt()
    {
        var id = await UploadAsync("Replaced.ttl");

        using var rsp = await SendFileAsync(HttpMethod.Post, $"/Ontology/check?replaces={id}", Turtle, "Replaced.ttl");

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Replaced", json.RootElement.GetProperty("updates").GetString());
    }

    [Fact]
    public async Task Check_ReplacingANonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await SendFileAsync(HttpMethod.Post, $"/Ontology/check?replaces={Guid.NewGuid()}", Turtle, "Replaced.ttl");

        await AssertNotFoundProblemAsync(rsp);
    }

    [Fact]
    public async Task Check_WithInvalidFile_Returns200WithTheIssue()
    {
        using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology/check", "not turtle at all {", "broken.ttl");

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.False(json.RootElement.GetProperty("canPublish").GetBoolean());
        Assert.Equal("Unreadable", Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Upload_StoresWhatThePublicationSendsAsOntologyUpserted()
    {
        var id = await UploadAsync("Walls.ttl");

        // As OntologyEventJson writes it: PascalCase, no null values, quotes escaped but nothing else.
        Assert.Equal(
            $$"""{"OntologyId":"{{id}}","Name":"Walls","Classes":[{"Uri":"http://example.org/Wall","Label":"Wall \"outer\""}],"Predicates":[],"Relations":[]}""",
            Encoding.UTF8.GetString(await UpsertedBodyAsync(id)));
    }

    [Fact]
    public async Task UpdateOntology_StoresTheNewContentForTheNextOntologyUpserted()
    {
        var id = await UploadAsync("old.ttl");

        using var rsp = await SendFileAsync(HttpMethod.Put, $"/Ontology/{id}", RdfXml, "new.rdf");

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        var upserted = OntologyEventJson.Deserialize<OntologyUpserted>(await UpsertedBodyAsync(id))!;
        Assert.Equal("new", upserted.Name);
        Assert.Empty(upserted.Classes!);
        Assert.Equal("http://example.org/contains", Assert.Single(upserted.Predicates!).Uri);
        Assert.Empty(upserted.Relations!);
    }

    [Fact]
    public async Task DeleteOntology_RemovesTheRowThePublicationComparesWith()
    {
        var id = await UploadAsync("deleted.ttl");

        using var rsp = await App.AuthenticatedClient.DeleteAsync($"/Ontology/{id}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, rsp.StatusCode);
        using var scope = App.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<OntologyDbContext>().Ontologies.AnyAsync(o => o.Id == id, Ct));
    }

    [Fact]
    public async Task Upload_WithoutFile_Returns400ValidationProblem()
    {
        using var form = new MultipartFormDataContent { { new StringContent("x"), "other" } };

        using var rsp = await App.AuthenticatedClient.PostAsync("/Ontology", form, Ct);

        await AssertMissingFileProblemAsync(rsp);
    }

    [Fact]
    public async Task GetOntologies_ReturnsUploadedOntologies()
    {
        var first = await UploadAsync("a.ttl");
        var second = await UploadAsync("b.ttl");

        // The generated PlatformConfig client calls "/Ontologies"; routing is case-insensitive.
        using var rsp = await App.AuthenticatedClient.GetAsync("/Ontologies", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
        var ids = json.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(first, ids);
        Assert.Contains(second, ids);
    }

    [Fact]
    public async Task GetOntology_WithExistingId_ReturnsOntology()
    {
        var id = await UploadAsync("single.ttl");

        using var rsp = await App.AuthenticatedClient.GetAsync($"/Ontology/{id}", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(id, json.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("single", json.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task GetOntology_WithNonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await App.AuthenticatedClient.GetAsync($"/Ontology/{Guid.NewGuid()}", Ct);

        await AssertNotFoundProblemAsync(rsp);
    }

    [Fact]
    public async Task GetOntologyFile_WithExistingId_StreamsStoredFile()
    {
        var id = await UploadAsync("download.ttl");

        using var rsp = await App.AuthenticatedClient.GetAsync($"/Ontology/{id}/file", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        Assert.Equal("text/turtle", rsp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", rsp.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("download.ttl", rsp.Content.Headers.ContentDisposition?.FileNameStar
            ?? rsp.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal(Encoding.UTF8.GetByteCount(Turtle), rsp.Content.Headers.ContentLength);
        Assert.Equal(Turtle, await rsp.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task GetOntologyFile_WithNonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await App.AuthenticatedClient.GetAsync($"/Ontology/{Guid.NewGuid()}/file", Ct);

        await AssertNotFoundProblemAsync(rsp);
    }

    [Fact]
    public async Task UpdateOntology_WithValidFile_Returns200AndKeepsId()
    {
        var id = await UploadAsync("old.ttl");

        using var rsp = await SendFileAsync(HttpMethod.Put, $"/Ontology/{id}", RdfXml, "new.rdf");

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(id, json.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("rdf", json.RootElement.GetProperty("format").GetString());
        Assert.Equal("application/rdf+xml", json.RootElement.GetProperty("contentType").GetString());
    }

    [Fact]
    public async Task UpdateOntology_WithNonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await SendFileAsync(HttpMethod.Put, $"/Ontology/{Guid.NewGuid()}", Turtle, "new.ttl");

        await AssertNotFoundProblemAsync(rsp);
    }

    [Fact]
    public async Task UpdateOntology_WithInvalidFile_Returns400WithErrorMessage()
    {
        var id = await UploadAsync("valid.ttl");

        using var rsp = await SendFileAsync(HttpMethod.Put, $"/Ontology/{id}", "invalid content", "invalid.txt");

        await AssertRejectedAsync(rsp, "UnsupportedFormat", "File is not a turtle or rdf file.");
    }

    [Fact]
    public async Task UpdateOntology_WithoutFile_Returns400ValidationProblem()
    {
        using var form = new MultipartFormDataContent { { new StringContent("x"), "other" } };

        using var rsp = await App.AuthenticatedClient.PutAsync($"/Ontology/{Guid.NewGuid()}", form, Ct);

        await AssertMissingFileProblemAsync(rsp);
    }

    [Fact]
    public async Task DeleteOntology_WithExistingId_Returns204AndRemovesIt()
    {
        var id = await UploadAsync("delete.ttl");

        using var rsp = await App.AuthenticatedClient.DeleteAsync($"/Ontology/{id}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, rsp.StatusCode);
        using var get = await App.AuthenticatedClient.GetAsync($"/Ontology/{id}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.DoesNotContain(App.StoredObjects.Keys, k => k.Contains($"/{id}/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteOntology_WithNonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await App.AuthenticatedClient.DeleteAsync($"/Ontology/{Guid.NewGuid()}", Ct);

        await AssertNotFoundProblemAsync(rsp);
    }

    [Theory]
    [InlineData("GET", "/ontologies")]
    [InlineData("GET", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
    [InlineData("GET", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/file")]
    [InlineData("PUT", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
    [InlineData("DELETE", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
    [InlineData("POST", "/Ontology")]
    [InlineData("POST", "/Ontology/check")]
    [InlineData("GET", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/removal")]
    [InlineData("POST", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/archive")]
    public async Task Endpoints_WithoutAuthentication_Return401(string method, string route)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), route);

        using var rsp = await App.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, rsp.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/Ontology")]
    [InlineData("POST", "/Ontology/check")]
    [InlineData("PUT", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
    [InlineData("DELETE", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
    [InlineData("GET", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/removal")]
    [InlineData("POST", "/Ontology/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/archive")]
    public async Task ChangingTheDataModel_WithoutTheAdminRole_Returns403(string method, string route)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), route);

        using var rsp = await App.ReaderClient.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, rsp.StatusCode);
    }

    [Fact]
    public async Task Reading_WithoutTheAdminRole_IsAllowed()
    {
        using var rsp = await App.ReaderClient.GetAsync("/ontologies", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
    }

    [Fact]
    public async Task Removal_CountsWhatTheStoredFileDeclares()
    {
        var id = await UploadAsync("removal.ttl");

        using var rsp = await App.AuthenticatedClient.GetAsync($"/Ontology/{id}/removal", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1, json.RootElement.GetProperty("classCount").GetInt32());
        Assert.Equal(0, json.RootElement.GetProperty("relationCount").GetInt32());
    }

    [Fact]
    public async Task Classes_ListsTheClassUrisOfTheStoredFile_ForEveryReader()
    {
        var id = await UploadAsync("classes.ttl");

        using var rsp = await App.ReaderClient.GetAsync($"/Ontology/{id}/classes", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(["http://example.org/Wall"], json.RootElement.EnumerateArray().Select(uri => uri.GetString()));
    }

    [Fact]
    public async Task Classes_WithNonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await App.ReaderClient.GetAsync($"/Ontology/{Guid.NewGuid()}/classes", Ct);

        await AssertNotFoundProblemAsync(rsp);
    }

    [Fact]
    public async Task Removal_WithNonExistentId_Returns404ProblemDetails()
    {
        using var rsp = await App.AuthenticatedClient.GetAsync($"/Ontology/{Guid.NewGuid()}/removal", Ct);

        await AssertNotFoundProblemAsync(rsp);
    }

    [Fact]
    public async Task Health_IsAnonymous()
    {
        using var rsp = await App.Client.GetAsync("/health", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
    }

    [Fact]
    public async Task Swagger_ServesDocumentAtPreviousPath()
    {
        using var rsp = await App.Client.GetAsync("/swagger/v1/swagger.json", Ct);

        Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        var paths = json.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/Ontology", out _));
        Assert.True(paths.TryGetProperty("/ontologies", out _));
        Assert.True(paths.TryGetProperty("/Ontology/{id}", out _));
        Assert.True(paths.TryGetProperty("/Ontology/{id}/file", out _));

        // PlatformConfig's generated client (openapi-typescript-codegen) derives service and method
        // names from tag and operation id: OntologyService.uploadOntology, getOntologies, ...
        AssertOperation(paths, "/Ontology", "post", "UploadOntology");
        AssertOperation(paths, "/ontologies", "get", "GetOntologies");
        AssertOperation(paths, "/Ontology/{id}", "get", "GetOntology");
        AssertOperation(paths, "/Ontology/{id}", "put", "UpdateOntology");
        AssertOperation(paths, "/Ontology/{id}", "delete", "DeleteOntology");
        AssertOperation(paths, "/Ontology/{id}/file", "get", "GetOntologyFile");
        AssertOperation(paths, "/Ontology/check", "post", "CheckOntology");
        AssertOperation(paths, "/Ontology/{id}/archive", "post", "ArchiveOntology");
    }

    private static void AssertOperation(JsonElement paths, string path, string verb, string operationId)
    {
        var operation = paths.GetProperty(path).GetProperty(verb);
        Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
        Assert.Equal("ontology", Assert.Single(operation.GetProperty("tags").EnumerateArray()).GetString());
    }

    private static async Task AssertNotFoundProblemAsync(HttpResponseMessage rsp)
    {
        Assert.Equal(HttpStatusCode.NotFound, rsp.StatusCode);
        Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(404, json.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("Not Found", json.RootElement.GetProperty("title").GetString());
        Assert.True(json.RootElement.TryGetProperty("traceId", out _));
    }

    private static async Task AssertMissingFileProblemAsync(HttpResponseMessage rsp)
    {
        Assert.Equal(HttpStatusCode.BadRequest, rsp.StatusCode);
        Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(400, json.RootElement.GetProperty("status").GetInt32());
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("file", out _));
    }

    /// <summary>The body the publication sends for the stored ontology: built from its row and its stored file.</summary>
    private async Task<byte[]> UpsertedBodyAsync(Guid id)
    {
        using var scope = App.Services.CreateScope();
        var ontology = await scope.ServiceProvider.GetRequiredService<OntologyDbContext>().Ontologies.SingleAsync(o => o.Id == id, Ct);
        using var file = new MemoryStream(App.StoredObjects[$"{ontology.Bucket}/{ontology.ObjectKey}"]);
        return OntologyValidator.SerializeUpserted(OntologyReader.Read(file, ontology.Format), id, ontology.Name);
    }

    private async Task AssertRejectedAsync(HttpResponseMessage rsp, string code, string message)
    {
        Assert.Equal(HttpStatusCode.BadRequest, rsp.StatusCode);
        Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(message, json.RootElement.GetProperty("detail").GetString());
        var issue = Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray());
        Assert.Equal(code, issue.GetProperty("code").GetString());
        Assert.Equal(message, issue.GetProperty("message").GetString());
    }

    private static async Task AssertOwnerConflictAsync(HttpResponseMessage rsp, string owner)
    {
        Assert.Equal(HttpStatusCode.Conflict, rsp.StatusCode);
        Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        Assert.Equal(owner, json.RootElement.GetProperty("owner").GetString());
        Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("detail").GetString()));
        Assert.Equal("OwnerConflict", Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
    }

    private static string DeclaringTurtle(string iri) => $$"""
        @prefix ex: <http://example.org/> .
        @prefix owl: <http://www.w3.org/2002/07/owl#> .
        <{{iri}}> a owl:Ontology .
        ex:Wall a owl:Class .
        """;

    private async Task<Guid> UploadAsync(string fileName)
    {
        using var rsp = await SendFileAsync(HttpMethod.Post, "/Ontology", Turtle, fileName);
        Assert.Equal(HttpStatusCode.Created, rsp.StatusCode);
        using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private Task<HttpResponseMessage> SendFileAsync(HttpMethod method, string route, string content, string fileName, string? owner = null)
    {
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var form = new MultipartFormDataContent { { file, "file", fileName } };
        if (owner is not null)
            form.Add(new StringContent(owner), "owner");
        var request = new HttpRequestMessage(method, route) { Content = form };
        return App.AuthenticatedClient.SendAsync(request, Ct);
    }
}
