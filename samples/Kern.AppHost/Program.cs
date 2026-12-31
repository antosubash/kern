using Aspire.Hosting.Dotnet;
using Kern.AppHost;

const string playgroundProjectPath = "../Kern.Playground/Kern.Playground.csproj";

// Work around dotnet/msbuild#15636 in MSBuild 18.12 (-mt traversal builds + RoslynCodeTaskFactory)
// when Aspire runs coordinated builds; fixed upstream in MSBuild 18.13.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MSBUILDUSESERVER")))
{
    Environment.SetEnvironmentVariable("MSBUILDUSESERVER", "0");
}

KernAppHostOptions appHostOptions = KernAppHostOptions.FromEnvironment();

// Generate ephemeral per-run credentials and signing secrets so the cluster runs with zero hardcoded secrets (Rule 14).
string minioAccessKey = $"kern-{KernAppHostOptions.GenerateEphemeralSecret()[..16]}";
string minioSecretKey = KernAppHostOptions.GenerateEphemeralSecret();
string storageSigningSecret = KernAppHostOptions.GenerateEphemeralSecret();
string webhookSigningSecret = KernAppHostOptions.GenerateEphemeralSecret();

IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<PostgresDatabaseResource> postgresDb = builder
    .AddPostgres("postgres")
    .AddDatabase("kern");

IResourceBuilder<RedisResource> redis = builder.AddRedis("redis");

IResourceBuilder<ContainerResource> minio = builder
    .AddContainer("minio", "cgr.dev/chainguard/minio", "latest")
    .WithEnvironment("MINIO_ROOT_USER", minioAccessKey)
    .WithEnvironment("MINIO_ROOT_PASSWORD", minioSecretKey)
    .WithArgs("server", "/tmp/data", "--console-address", ":9001")
    .WithHttpEndpoint(port: appHostOptions.MinioApiPort, targetPort: 9000, name: "api")
    .WithHttpEndpoint(port: appHostOptions.MinioConsolePort, targetPort: 9001, name: "console")
    .WithHttpHealthCheck(path: "/minio/health/live", endpointName: "api");

// Use publicly pullable non-root Chainguard images rather than a third-party Aspire CommunityToolkit package (Rules 5 & 6).
// MC_HOST_local avoids requiring a shell in the distroless minio-client image.
IResourceBuilder<ContainerResource> minioInit = builder
    .AddContainer("minio-init", "cgr.dev/chainguard/minio-client", "latest")
    .WithEnvironment(
        "MC_HOST_local",
        $"http://{minioAccessKey}:{minioSecretKey}@minio:9000")
    .WithArgs("--config-dir", "/tmp/.mc", "mb", "--ignore-existing", $"local/{appHostOptions.BucketName}")
    .WaitFor(minio);

IResourceBuilder<DotnetProjectResource> migrations = builder
    .AddDotnetProject("migrations", playgroundProjectPath, static options =>
    {
        options.ExcludeLaunchProfile = true;
    })
    .WithArgs("db:migrate")
    .WithEnvironment("DATABASE_URL", postgresDb.Resource.ConnectionStringExpression)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WaitFor(postgresDb);

for (int i = 0; i < appHostOptions.WebNodeCount; i++)
{
    string nodeName = KernAppHostOptions.GetWebNodeName(i);
    ConfigureNode(
        builder.AddDotnetProject(nodeName, playgroundProjectPath, static options =>
            {
                options.ExcludeLaunchProfile = true;
            })
            .WithArgs("--role", "web")
            .WithHttpEndpoint()
            .WithHttpHealthCheck("/up"),
        postgresDb,
        redis,
        minio,
        minioInit,
        migrations,
        appHostOptions.BucketName,
        minioAccessKey,
        minioSecretKey,
        storageSigningSecret,
        webhookSigningSecret);
}

ConfigureNode(
    builder.AddDotnetProject("worker", playgroundProjectPath, static options =>
        {
            options.ExcludeLaunchProfile = true;
        })
        .WithArgs("--role", "worker")
        .WithHttpEndpoint()
        .WithHttpHealthCheck("/up"),
    postgresDb,
    redis,
    minio,
    minioInit,
    migrations,
    appHostOptions.BucketName,
    minioAccessKey,
    minioSecretKey,
    storageSigningSecret,
    webhookSigningSecret);

await builder.Build().RunAsync();

static void ConfigureNode(
    IResourceBuilder<DotnetProjectResource> node,
    IResourceBuilder<PostgresDatabaseResource> postgresDb,
    IResourceBuilder<RedisResource> redis,
    IResourceBuilder<ContainerResource> minio,
    IResourceBuilder<ContainerResource> minioInit,
    IResourceBuilder<DotnetProjectResource> migrations,
    string bucketName,
    string minioAccessKey,
    string minioSecretKey,
    string storageSigningSecret,
    string webhookSigningSecret)
{
    node
        .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
        .WithEnvironment("DATABASE_URL", postgresDb.Resource.ConnectionStringExpression)
        .WithEnvironment("REDIS_URL", redis.Resource.ConnectionStringExpression)
        .WithEnvironment("STORAGE_S3_BUCKET", bucketName)
        .WithEnvironment("STORAGE_S3_REGION", "us-east-1")
        .WithEnvironment("STORAGE_S3_ENDPOINT", minio.GetEndpoint("api"))
        .WithEnvironment("STORAGE_S3_ACCESS_KEY", minioAccessKey)
        .WithEnvironment("STORAGE_S3_SECRET_KEY", minioSecretKey)
        .WithEnvironment("STORAGE_S3_FORCE_PATH_STYLE", "true")
        .WithEnvironment("STORAGE_SIGNING_SECRET", storageSigningSecret)
        .WithEnvironment("WEBHOOK_SIGNING_SECRET", webhookSigningSecret)
        .WaitForCompletion(migrations)
        .WaitFor(redis)
        .WaitFor(minio)
        .WaitForCompletion(minioInit);
}
