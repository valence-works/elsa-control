using System.Net;
using System.Text.Json;
using ElsaControl.Api.ImageBuilds;
using ElsaControl.PackageCatalog.Core.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ElsaControl.Api.Tests;

public sealed class ImageBuildPilotTests
{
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

            using var recovered = new ImageBuildQueue(recipes);
            Assert.Equal(ImageBuildState.Failed, recovered.Get(workspace, jobId)?.State);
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
    public async Task Pilot_routes_require_workspace_access_and_a_current_reviewed_recipe()
    {
        var directory = Directory.CreateTempSubdirectory("control-image-api-");
        try
        {
            var workspaceId = Guid.NewGuid();
            var options = TestOptions(directory, workspaceId);
            await using var app = new ControlApiTestApplication(Configuration(options), services =>
            {
                var worker = services.Single(service => service.ServiceType == typeof(IHostedService) &&
                    service.ImplementationType == typeof(ImageBuildWorker));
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
            AllowLocalBaseImages = true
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
        ["ImageBuildPilot:AllowLocalBaseImages"] = options.AllowLocalBaseImages.ToString()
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
