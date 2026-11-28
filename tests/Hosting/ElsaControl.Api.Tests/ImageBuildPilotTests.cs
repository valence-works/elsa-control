using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ElsaControl.Api.ImageBuilds;
using ElsaControl.PackageCatalog.Core.Accounts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ElsaControl.Api.Tests;

public sealed class ImageBuildPilotTests
{
    [Fact]
    public void Review_revision_changes_with_the_offline_package_content()
    {
        var directory = Directory.CreateTempSubdirectory("control-image-feed-");
        try
        {
            var options = TestOptions(directory, Guid.NewGuid());
            var first = new ImageBuildRecipes(Options.Create(options)).Create(new BuildProfile([]));
            File.AppendAllText(Path.Combine(directory.FullName, "elsa.example.1.0.0.nupkg"), "updated bytes");
            var second = new ImageBuildRecipes(Options.Create(options)).Create(new BuildProfile([]));
            Assert.NotEqual(first.Revision, second.Revision);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Restart_does_not_reclaim_a_queued_build_for_a_revoked_workspace()
    {
        var directory = Directory.CreateTempSubdirectory("control-image-allowlist-");
        try
        {
            var workspace = Guid.NewGuid();
            var recipes = new ImageBuildRecipes(Options.Create(TestOptions(directory, workspace)));
            Guid jobId;
            using (var queue = new ImageBuildQueue(recipes))
                jobId = queue.Enqueue(workspace, Guid.NewGuid(), recipes.Create(new BuildProfile([]))).Job!.Id;

            var afterRevocation = new ImageBuildRecipes(Options.Create(TestOptions(directory, Guid.NewGuid())));
            using var recovered = new ImageBuildQueue(afterRevocation);
            Assert.Null(recovered.Claim());
            Assert.Equal(ImageBuildState.Failed, recovered.Get(workspace, jobId)?.State);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Queue_persists_history_rejects_cross_workspace_cancellation_and_recovers_interrupted_builds()
    {
        var directory = Directory.CreateTempSubdirectory("control-image-queue-");
        try
        {
            var workspace = Guid.NewGuid();
            var otherWorkspace = Guid.NewGuid();
            var options = TestOptions(directory, workspace);
            var recipes = new ImageBuildRecipes(Options.Create(options));
            var recipe = recipes.Create(new BuildProfile([new ProfilePackage("Elsa.Example", "1.0.0", ["ExampleFeature"])]));
            var request = Guid.NewGuid();

            Guid jobId;
            using (var queue = new ImageBuildQueue(recipes))
            {
                var job = queue.Enqueue(workspace, request, recipe).Job!;
                jobId = job.Id;
                Assert.Equal(job, queue.Enqueue(workspace, request, recipe).Job);
                Assert.Null(queue.Enqueue(workspace, Guid.NewGuid(), recipe).Job);
                Assert.Null(queue.Cancel(otherWorkspace, jobId));
                using var claim = queue.Claim();
                Assert.Equal(jobId, claim!.Job.Id);
                Assert.Equal(ImageBuildState.Building, queue.Get(workspace, jobId)?.State);
            }

            using (var interrupted = new ImageBuildQueue(recipes))
            {
                Assert.Equal(ImageBuildState.Failed, interrupted.Get(workspace, jobId)?.State);
                Assert.Equal(jobId, Assert.Single(interrupted.ResourcesToReconcile()).Id);
                interrupted.MarkResourcesReconciled(jobId);
            }
            using var recovered = new ImageBuildQueue(recipes);
            Assert.Empty(recovered.ResourcesToReconcile());
            Assert.Equal(jobId, recovered.Enqueue(workspace, request, recipe).Job?.Id);

            var next = recovered.Enqueue(workspace, Guid.NewGuid(), recipe).Job!;
            using var running = recovered.Claim();
            Assert.Equal(ImageBuildState.Cancelling, recovered.Cancel(workspace, next.Id)?.State);
            Assert.True(running!.Cancellation.IsCancellationRequested);
            Assert.Throws<OperationCanceledException>(() => recovered.Advance(next.Id, ImageBuildState.Publishing));
            recovered.Finish(next.Id, null, "Build interrupted.");
            Assert.Equal(ImageBuildState.Cancelled, recovered.Get(workspace, next.Id)?.State);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Remote_worker_receives_only_authorized_requests_and_preserves_the_build_receipt()
    {
        var workspaceId = Guid.NewGuid();
        var buildId = Guid.NewGuid();
        var route = $"/api/workspaces/{workspaceId}/builder/image-builds";
        var workerKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var rsa = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        certificateRequest.CertificateExtensions.Add(names.Build());
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        var workerBuilder = WebApplication.CreateBuilder();
        workerBuilder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var worker = workerBuilder.Build();
        var received = 0;
        worker.MapPost(route, (HttpContext context, ImageBuildEndpoints.StartImageBuild request) =>
        {
            Interlocked.Increment(ref received);
            Assert.Equal(workerKey, context.Request.Headers[ImageBuildWorkerClient.KeyHeader].ToString());
            Assert.False(context.Request.Headers.ContainsKey("Authorization"));
            Assert.Equal("reviewed", request.Revision);
            return Results.Accepted($"{route}/{buildId}", new { id = buildId });
        });
        await worker.StartAsync();

        var configuration = Configuration(new ImageBuildPilotOptions
        {
            Workspaces = [workspaceId],
            WorkerUrl = worker.Urls.Single(),
            WorkerCertificateSha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256),
            WorkerKey = workerKey + "\n"
        });
        await using var app = new ControlApiTestApplication(configuration);
        await SeedAsync(app, workspaceId);
        using var anonymous = app.CreateClient();
        using var stranger = app.CreateControlIdentityClient("image-pilot-stranger");
        using var owner = app.CreateControlIdentityClient("image-pilot-owner");
        var payload = new ImageBuildEndpoints.StartImageBuild(Guid.NewGuid(), new BuildProfile([]), "reviewed");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostControlJsonAsync(route, payload)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostControlJsonAsync(route, payload)).StatusCode);
        Assert.Equal(0, Volatile.Read(ref received));
        var accepted = await owner.PostControlJsonAsync(route, payload);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal($"{route}/{buildId}", accepted.Headers.Location?.OriginalString);
        Assert.Equal(1, Volatile.Read(ref received));
    }

    [Fact]
    public async Task Hosted_api_survives_an_invited_workspace_with_no_worker_configuration()
    {
        var workspace = Guid.NewGuid();
        await using var app = new ControlApiTestApplication(Configuration(new ImageBuildPilotOptions { Workspaces = [workspace] }));
        await SeedAsync(app, workspace);
        using var owner = app.CreateControlIdentityClient("image-pilot-owner");
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await owner.GetAsync($"/api/workspaces/{workspace}/builder/image-builds")).StatusCode);
    }

    [Fact]
    public async Task Pilot_routes_require_workspace_access_and_a_current_reviewed_recipe()
    {
        var directory = Directory.CreateTempSubdirectory("control-image-api-");
        try
        {
            var workspaceId = Guid.NewGuid();
            var options = TestOptions(directory, workspaceId);
            await using var app = new ControlApiTestApplication(Configuration(options), services =>
            {
                var worker = services.SingleOrDefault(service => service.ServiceType == typeof(IHostedService) &&
                    service.ImplementationType == typeof(ImageBuildWorker));
                if (worker is not null)
                    services.Remove(worker);
            });
            await SeedAsync(app, workspaceId);

            using var owner = app.CreateControlIdentityClient("image-pilot-owner");
            using var stranger = app.CreateControlIdentityClient("image-pilot-stranger");
            using var anonymous = app.CreateClient();
            var route = $"/api/workspaces/{workspaceId}/builder/image-builds";
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(route)).StatusCode);
            var list = await owner.GetControlJsonAsync<JsonElement>(route);
            Assert.Single(list.GetProperty("catalog").EnumerateArray());
            var profile = new BuildProfile([new ProfilePackage("Elsa.Example", "1.0.0", ["ExampleFeature"])]);
            var invalidProfile = new BuildProfile([new ProfilePackage("Elsa.Example", "1.0.0", ["Unknown"])]);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostControlJsonAsync($"{route}/preview", invalidProfile)).StatusCode);
            var preview = await owner.PostControlJsonAsync($"{route}/preview", profile);
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            var recipe = (await preview.Content.ReadControlJsonAsync<ImageBuildRecipe>())!;
            Assert.Contains("Elsa.Example [1.0.0]", recipe.Packages);
            Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(recipe.Shells).RootElement.GetProperty("CShells").GetProperty("Shells").GetProperty("default").GetProperty("Features").GetProperty("ExampleFeature").ValueKind);

            var requestId = Guid.NewGuid();
            var request = new ImageBuildEndpoints.StartImageBuild(requestId, profile, recipe.Revision);
            var stale = await owner.PostControlJsonAsync(route, request with { Revision = "stale" });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            var created = await owner.PostControlJsonAsync(route, request);
            Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
            var job = await created.Content.ReadControlJsonAsync<ImageBuildJob>();
            var location = created.Headers.Location!.OriginalString;
            Assert.Equal(job!.Id, (await owner.GetControlJsonAsync<ImageBuildJob>(location))!.Id);
            Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(location)).StatusCode);
            var replay = await owner.PostControlJsonAsync(route, request);
            Assert.Equal(job!.Id, (await replay.Content.ReadControlJsonAsync<ImageBuildJob>())!.Id);

            var cancelled = await owner.PostAsync($"{route}/{job.Id}/cancel", null);
            Assert.Equal(ImageBuildState.Cancelled, (await cancelled.Content.ReadControlJsonAsync<ImageBuildJob>())!.State);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static ImageBuildPilotOptions TestOptions(DirectoryInfo directory, Guid workspace)
    {
        File.WriteAllText(Path.Combine(directory.FullName, "packages.lock.json"), """
            { "dependencies": { "net10.0": { "Elsa.Baseline": { "type": "Direct", "resolved": "1.0.0" } } } }
            """);
        File.WriteAllText(Path.Combine(directory.FullName, "shells.json"), """
            { "CShells": { "Shells": { "default": { "Features": { "Baseline": {}, "ExampleFeature": false } } } } }
            """);
        File.WriteAllText(Path.Combine(directory.FullName, "catalog.json"), """
            [ { "id": "Elsa.Example", "version": "1.0.0", "features": ["ExampleFeature"] } ]
            """);
        File.WriteAllText(Path.Combine(directory.FullName, "elsa.example.1.0.0.nupkg"), "test");
        File.WriteAllText(Path.Combine(directory.FullName, "NuGet.config"), "test");

        return new ImageBuildPilotOptions
        {
            Workspaces = [workspace],
            StateDirectory = Path.Combine(directory.FullName, "jobs"),
            EssentialsRecipeDirectory = directory.FullName,
            ProfileCatalogPath = Path.Combine(directory.FullName, "catalog.json"),
            PackageFeedDirectory = directory.FullName,
            FoundationImage = "foundation:pilot",
            BuilderImage = "builder:pilot",
            RegistryPrefix = "127.0.0.1:5000/pilot",
            AllowLocalBaseImages = true,
            RunLocalWorker = true
        };
    }

    internal static Dictionary<string, string?> Configuration(ImageBuildPilotOptions options) => new()
    {
        ["ImageBuildPilot:Workspaces:0"] = options.Workspaces.Single().ToString(),
        ["ImageBuildPilot:StateDirectory"] = options.StateDirectory,
        ["ImageBuildPilot:EssentialsRecipeDirectory"] = options.EssentialsRecipeDirectory,
        ["ImageBuildPilot:ProfileCatalogPath"] = options.ProfileCatalogPath,
        ["ImageBuildPilot:PackageFeedDirectory"] = options.PackageFeedDirectory,
        ["ImageBuildPilot:FoundationImage"] = options.FoundationImage,
        ["ImageBuildPilot:BuilderImage"] = options.BuilderImage,
        ["ImageBuildPilot:StudioImage"] = options.StudioImage,
        ["ImageBuildPilot:RegistryPrefix"] = options.RegistryPrefix,
        ["ImageBuildPilot:AllowLocalBaseImages"] = options.AllowLocalBaseImages.ToString(),
        ["ImageBuildPilot:RunLocalWorker"] = options.RunLocalWorker.ToString(),
        ["ImageBuildPilot:WorkerUrl"] = options.WorkerUrl,
        ["ImageBuildPilot:WorkerCertificateSha256"] = options.WorkerCertificateSha256,
        ["ImageBuildPilot:WorkerKey"] = options.WorkerKey
    };

    internal static Task SeedAsync(ControlApiTestApplication app, Guid workspaceId) => app.SeedAsync(db =>
    {
        const string subject = "image-pilot-owner";
        var organization = new Organization { Name = "Image pilot" };
        var workspace = new PackageCatalog.Core.Accounts.Workspace
        {
            Id = workspaceId,
            Name = "Image pilot",
            Kind = WorkspaceKind.Shared,
            Organization = organization
        };
        var account = new Account { DisplayName = subject, Email = $"{subject}@example.test" };
        account.ExternalIdentities.Add(new ExternalIdentity
        {
            Account = account, Subject = subject, Issuer = ControlApiTestApplication.TestControlIdentityIssuer,
            DisplayName = subject, Email = account.Email
        });
        account.OrganizationMemberships.Add(new OrganizationMembership
        {
            Account = account, Organization = organization, Role = OrganizationRole.Member
        });
        account.Memberships.Add(new WorkspaceMembership { Account = account, Workspace = workspace, Role = WorkspaceRole.Owner });
        db.Accounts.Add(account);
        return Task.CompletedTask;
    });
}
