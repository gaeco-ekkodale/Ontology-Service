// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Ontology.Api.Telemetry;
using FastEndpoints;
using FastEndpoints.Swagger;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Options;
using NSwag;
using Gaeco.Ontology.Api.Authorization;
using Gaeco.Ontology.Api.Extensions;
using Gaeco.Ontology.Api.Hubs;
using Gaeco.Ontology.Api.Options;
using Gaeco.Ontology.Api.Messaging;
using Gaeco.Ontology.Api.Services;
using Gaeco.Ontology.Api.Services.Publishing;
using Gaeco.Ontology.Domain.Repositories;
using Gaeco.Ontology.Infrastructure;
using Gaeco.Ontology.Infrastructure.Repositories;
using System.Reflection;
using Throw;

var builder = WebApplication.CreateBuilder(args);
ConfigurationManager configuration = builder.Configuration;

TelemetryOptions? telOpts = configuration.GetSection("OpenTelemetry").Get<TelemetryOptions>();
telOpts.ThrowIfNull("OpenTelemetry configuration is missing");
builder.AddMonitoring(telOpts, Assembly.GetExecutingAssembly());

// The service's own client: the audience of its API and its login to Kafka.
builder.Services.AddOptions<KeycloakOptions>()
    .Bind(builder.Configuration.GetSection(KeycloakOptions.Keycloak))
    .PostConfigure(options => options.FallBackToVariables(configuration))
    .ValidateDataAnnotations()
    // The broker accepts only logged-in apps: a missing client fails the start, not the first send.
    .ValidateOnStart();

builder.Services.AddOptions<KafkaOptions>()
    .Bind(builder.Configuration.GetSection(KafkaOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<S3Options>()
    .Bind(builder.Configuration.GetSection(S3Options.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<PostgresOptions>()
    .Bind(builder.Configuration.GetSection(PostgresOptions.Postgres))
    .ValidateDataAnnotations();

builder.Services.AddHttpClient();
builder.Services.AddPostgres();
builder.Services.AddScoped<IOntologyStorageRepository, OntologyStorageRepository>();
builder.Services.AddScoped<IOntologyMetadataRepository, OntologyMetadataRepository>();
builder.Services.AddScoped<OntologyAppService>();

builder.Services.AddSingleton<IAmazonS3>(sp =>
{
    var o = sp.GetRequiredService<IOptions<S3Options>>().Value;
    return new AmazonS3Client(
        new BasicAWSCredentials(o.AccessKey, o.SecretKey),
        new AmazonS3Config
        {
            ServiceURL = o.Address,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            // AWS SDK v4 sends CRC checksums by default; S3-compatible servers need this off.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        });
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IKafkaProducer, KafkaProducer>();
builder.Services.AddSingleton<ITopicAdmin, KafkaTopicAdmin>();
builder.Services.AddSingleton<ITopicReader, KafkaTopicReader>();
builder.Services.AddScoped<IOntologyPublicationRepository, OntologyPublicationRepository>();
builder.Services.AddScoped<OntologiesPublisher>();
builder.Services.AddSingleton<OntologyPublicationSignal>();
builder.Services.AddSingleton<OntologyTopicCheck>();
builder.Services.AddHostedService<OntologyPublicationHostedService>();
// Gives the memory of an upload, a publication or a read back to the system once the service is quiet.
builder.Services.AddHostedService<IdleMemoryTrimmer>();

#region Publication progress

// Tells the clients how far the publication is, so that they can show that an upload is still going out.
builder.Services.AddSignalR();
builder.Services.AddSingleton<OntologyPublicationProgress>();
builder.Services.AddHostedService<ProgressBroadcastWorker>();

#endregion Publication progress

builder.Services.AddHealthChecks();

// Ontologies of up to 1 GB per file; the form around it needs a little more.
const long maxOntologyBytes = 1L << 30;
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxOntologyBytes + (1L << 20));
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = maxOntologyBytes);

builder.Services.AddFastEndpoints()
    .SwaggerDocument(o =>
    {
        // Every operation is tagged explicitly ("ontology"), as before.
        o.AutoTagPathSegmentIndex = 0;
        // Schema names as before (OntologyDto, ProblemDetails); no schemas for route-only requests.
        o.ShortSchemaNames = true;
        o.RemoveEmptyRequestSchema = true;
        o.DocumentSettings = s =>
        {
            s.DocumentName = "v1";
            s.Version = "v1";
            s.Title = "Ontology API";
            s.Description = "An ASP.NET Core Web API for the ontology service";
        };
    });

// RFC 9110 problem details bodies (incl. traceId) for 404/400 responses, as the former [ApiController] produced them.
builder.Services.AddProblemDetails();

#region Authentication

builder.Services.AddKeycloakAuthentication();
// Was registered implicitly by AddControllers; endpoints require an authenticated user by default.
builder.Services.AddAuthorization();
// Changing the data model needs the admin role of the PlatformConfig client (AdminPolicy).
builder.Services.AddSingleton<IAuthorizationHandler, AdminAuthorizationHandler>();
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AdminPolicy.Name, policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new AdminRequirement()));

#endregion Authentication

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AllowAllOrigins",
            builder => builder
                .AllowAnyOrigin()  // Allowing any origin
                .AllowAnyMethod()  // Allowing any HTTP method
                .AllowAnyHeader()); // Allowing any header
    });
}
else
{
    var allowedCorsOrigin = builder.Configuration["AllowedCorsOrigins:ServerUrl"];

    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AllowSpecificOrigin",
        builder => builder
            .WithOrigins(allowedCorsOrigin)
            .AllowAnyHeader()
            .AllowAnyMethod());
    });
}

var app = builder.Build();

var keycloak = app.Services.GetRequiredService<IOptions<KeycloakOptions>>().Value;
app.Logger.LogInformation("Keycloak client {ClientId}; admins: role {AdminRole} of {AdminClientId}.",
    keycloak.ClientId, keycloak.AdminRole, keycloak.AdminClientId);

using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<Program>>();

    try
    {
        var context = services.GetRequiredService<OntologyDbContext>();
        await context.Database.MigrateAsync();
        logger.LogInformation("Database Creation ensured.");
    }
    catch (Exception e)
    {
        logger.LogError(e, "Database Creation failed!");
        Console.WriteLine(e.Message);
    }
}

if (builder.Environment.IsDevelopment())
{
    app.UseCors("AllowAllOrigins");
} 
else
{
    app.UseCors("AllowSpecificOrigin");
}

// Respect reverse proxy headers (Traefik) for scheme/host
var fwdOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto
};
fwdOptions.KnownIPNetworks.Clear();
fwdOptions.KnownProxies.Clear();
app.UseForwardedHeaders(fwdOptions);

app.UseRouting();

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.UseFastEndpoints();

// Swagger UI at /swagger, document at /swagger/v1/swagger.json (as before with Swashbuckle).
app.UseSwaggerGen(c =>
{
    // PlatformConfig generates its API client from this document (openapi-typescript-codegen).
    c.Path = "/swagger/{documentName}/swagger.json";
    c.PostProcess = (document, httpReq) =>
    {
        var scheme = httpReq.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? httpReq.Scheme;
        var host = httpReq.Headers["X-Forwarded-Host"].FirstOrDefault() ?? httpReq.Host.Value;
        var basePath = httpReq.Headers["X-Forwarded-Prefix"].FirstOrDefault() ?? httpReq.PathBase.Value ?? string.Empty;

        document.Servers.Clear();
        document.Servers.Add(new OpenApiServer { Url = $"{scheme}://{host}{basePath}" });
    };
});

app.MapHealthChecks("/health");

// Unauthenticated by design, see ProgressHub.
app.MapHub<ProgressHub>("/hubs/progress");

await app.RunAsync();

/// <summary>
/// The application entry point; public so the endpoint tests can host it (FastEndpoints.Testing).
/// </summary>
public partial class Program;