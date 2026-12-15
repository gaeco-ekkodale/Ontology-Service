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
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Amazon.S3;
using Amazon.S3.Model;
using FastEndpoints.Testing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Gaeco.Ontology.Api.Services.Publishing;
using Gaeco.Ontology.Infrastructure;

namespace Gaeco.Ontology.Api.Tests.Endpoints;

/// <summary>
/// Hosts the real application in memory: real endpoints, auth pipeline, serializer and repositories,
/// with the database swapped for EF Core InMemory, the object storage for an in-memory fake and the
/// JWT bearer scheme for a header based test scheme. The Kafka publication is not started.
/// </summary>
public sealed class OntologyApiFixture : AppFixture<Program>
{
    /// <summary>The value of the Authorization header that authenticates a request as an admin.</summary>
    public const string AuthHeader = "Test";

    /// <summary>The value of the Authorization header that authenticates a request without the admin role.</summary>
    public const string ReaderAuthHeader = "Test-Reader";

    /// <summary>The objects "stored" in the fake object storage, by bucket/key.</summary>
    public ConcurrentDictionary<string, byte[]> StoredObjects { get; } = new();

    /// <summary>The substitute S3 client the application uses.</summary>
    public IAmazonS3 S3 { get; } = Substitute.For<IAmazonS3>();

    /// <summary>An HTTP client whose requests are authenticated as an admin.</summary>
    public HttpClient AuthenticatedClient { get; private set; } = null!;

    /// <summary>An HTTP client whose requests are authenticated without the admin role.</summary>
    public HttpClient ReaderClient { get; private set; } = null!;

    private readonly string _databaseName = Guid.NewGuid().ToString();

    /// <inheritdoc />
    protected override void ConfigureApp(IWebHostBuilder a)
    {
        a.UseEnvironment("Testing");
        a.UseSetting("OpenTelemetry:OtlpEndpoint", "http://localhost:4317");
        a.UseSetting("S3:Address", "http://localhost:8333");
        a.UseSetting("S3:AccessKey", "test");
        a.UseSetting("S3:SecretKey", "test");
        a.UseSetting("S3:OntologyBucket", "ontology");
        a.UseSetting("Kafka:Address", "localhost:9092");
        a.UseSetting("KEYCLOAK_CLIENT_ID", "core-ontology");
        a.UseSetting("KEYCLOAK_CLIENT_SECRET", "secret");
        a.UseSetting("Kafka:TokenEndpoint", "http://localhost:9345/realms/gaeco/protocol/openid-connect/token");
        a.UseSetting("Keycloak:ServerUrl", "http://localhost:9345");
        a.UseSetting("Keycloak:Realm", "gaeco");
        a.UseSetting("AllowedCorsOrigins:ServerUrl", "http://localhost:5000");
    }

    /// <inheritdoc />
    protected override void ConfigureServices(IServiceCollection s)
    {
        s.RemoveAll<DbContextOptions<OntologyDbContext>>();
        s.RemoveAll<IDbContextOptionsConfiguration<OntologyDbContext>>();
        s.AddDbContext<OntologyDbContext>(o => o.UseInMemoryDatabase(_databaseName));

        s.RemoveAll<IAmazonS3>();
        s.AddSingleton(S3);

        s.Remove(s.Single(d => d.ImplementationType == typeof(OntologyPublicationHostedService)));

        s.AddAuthentication(TestAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
    }

    /// <inheritdoc />
    protected override ValueTask SetupAsync()
    {
        S3.GetBucketAclAsync(Arg.Any<GetBucketAclRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GetBucketAclResponse());
        S3.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HeadBucketResponse());

        S3.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var request = ci.Arg<PutObjectRequest>();
                using var copy = new MemoryStream();
                request.InputStream.CopyTo(copy);
                StoredObjects[$"{request.BucketName}/{request.Key}"] = copy.ToArray();
                return new PutObjectResponse { ETag = $"\"etag-{request.Key.GetHashCode():x}\"", HttpStatusCode = HttpStatusCode.OK };
            });

        S3.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var request = ci.Arg<GetObjectRequest>();
                return StoredObjects.TryGetValue($"{request.BucketName}/{request.Key}", out var bytes)
                    ? new GetObjectResponse { ResponseStream = new MemoryStream(bytes), HttpStatusCode = HttpStatusCode.OK }
                    : throw new AmazonS3Exception("Not found") { ErrorCode = "NoSuchKey", StatusCode = HttpStatusCode.NotFound };
            });

        S3.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var request = ci.Arg<DeleteObjectRequest>();
                StoredObjects.TryRemove($"{request.BucketName}/{request.Key}", out _);
                return new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent };
            });

        AuthenticatedClient = CreateClient(c => c.DefaultRequestHeaders.Add("Authorization", AuthHeader));
        ReaderClient = CreateClient(c => c.DefaultRequestHeaders.Add("Authorization", ReaderAuthHeader));
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Authenticates every request that carries <c>Authorization: Test</c> (an admin) or <c>Test-Reader</c>; others stay anonymous.
    /// </summary>
    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (header != AuthHeader && header != ReaderAuthHeader)
                return Task.FromResult(AuthenticateResult.NoResult());

            // The admin carries the admin role of the PlatformConfig client, as the exchanged token does.
            Claim[] claims = header == AuthHeader
                ? [new Claim(ClaimTypes.Name, "tester"), new Claim("resource_access", """{"core-platform-config":{"roles":["admin","user"]}}""")]
                : [new Claim(ClaimTypes.Name, "reader"), new Claim("resource_access", """{"core-platform-config":{"roles":["user"]}}""")];
            var identity = new ClaimsIdentity(claims, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
