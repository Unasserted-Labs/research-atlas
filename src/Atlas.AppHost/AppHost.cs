using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// The same application can be tried without a container runtime. Normal Aspire
// runs use PostgreSQL and a named volume; SQLite is an explicit local fallback.
var useSqlite = builder.Configuration.GetValue<bool>("Atlas:UseSqlite");
var api = builder.AddDotnetProject("api", "../Atlas.Api/Atlas.Api.csproj")
    .WithHttpHealthCheck("/health")
    .WithEnvironment("Atlas__UiOrigin", "http://127.0.0.1:5173");

if (!useSqlite)
{
    var postgres = builder.AddPostgres("postgres")
        .WithDataVolume("research-atlas-postgres-data");
    var database = postgres.AddDatabase("atlas");
    api.WithReference(database).WaitFor(database);
}

builder.AddViteApp("web", "../Atlas.Web")
    .WithNpm(installCommand: "ci")
    .WithReference(api)
    .WithEndpoint("http", endpoint => endpoint.Port = 5173)
    .WaitFor(api);

builder.Build().Run();
