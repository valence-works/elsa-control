using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ElsaControl.Api.ImageBuilds;

internal sealed class ImageBuildWorker(ImageBuildRecipes recipes, ImageBuildQueue queue, ILogger<ImageBuildWorker> logger) : BackgroundService
{
    private static readonly Regex PushedDigest = new(@"\bdigest:\s*(sha256:[0-9a-f]{64})\b", RegexOptions.CultureInvariant);
    private const string Features = "CShells__Shells__default__Features__";
    private const string BuildResourceLabel = "com.valence-works.elsa-control.image-worker";
    private static readonly IReadOnlyDictionary<string, string> RuntimeSecretNames = new Dictionary<string, string>
    {
        [Features + "FoundationIdentityAspNetCoreIdentityEntityFrameworkCore__SeedAdminPassword"] = "ELSA_ADMIN_PASSWORD",
        [Features + "WorkflowsRuntimeEntityFrameworkCore__RecoveryContinuationSigningKey"] = "ELSA_RECOVERY_KEY",
        [Features + "WorkflowsRuntimeArtifactsEntityFrameworkCorePersistence__RecoveryContinuationSigningKey"] = "ELSA_RECOVERY_KEY",
        [Features + "WorkflowsRuntimeEntityFrameworkCore__HierarchyCursorSigningKey"] = "ELSA_HIERARCHY_KEY",
        [Features + "WorkflowsRuntimeApi__WorkflowAlterationPayloadProtectionKeys__pilot"] = "ELSA_PAYLOAD_KEY"
    };
    private static readonly IReadOnlyDictionary<string, string> RuntimeSettings = new Dictionary<string, string>
    {
        ["ASPNETCORE_ENVIRONMENT"] = "Development",
        ["Elsa__Authentication__Enabled"] = "true",
        ["Elsa__Identity__OpenIddict__EntityFrameworkCore__Enabled"] = "true",
        [Features + "FoundationIdentityAspNetCoreIdentityEntityFrameworkCore__IsDevelopmentOrDemo"] = "true",
        [Features + "WorkflowsRuntimeApi__WorkflowAlterationPayloadProtectionActiveKeyId"] = "pilot"
    };
    private const string ReadinessProbe = """
        exec 3<>/dev/tcp/127.0.0.1/8080 || exit 1
        printf 'GET /health/ready HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n' >&3
        IFS=' ' read -r protocol status reason <&3
        [[ "$protocol" == HTTP/1.? && "$status" == 2[0-9][0-9] ]]
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!recipes.Enabled || recipes.Settings.WorkerUrl.Length > 0)
            return;

        await RecoverDockerResourcesAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            using var claim = queue.Claim();
            if (claim is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400), stoppingToken);
                continue;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, claim.Cancellation.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            ImageBuildResult? result = null;
            string? failure = null;
            try
            {
                result = await BuildAsync(claim.Job, deadline.Token);
            }
            catch (OperationCanceledException)
            {
                failure = "The image build ended before it could finish. Start a new build to retry.";
            }
            catch (Exception exception)
            {
                logger.LogWarning("Image build {BuildId} failed. Type: {ErrorType}.", claim.Job.Id, exception.GetType().Name);
                failure = exception is ImageBuildException buildError
                    ? buildError.Message
                    : "The build worker could not complete the image. Ask the pilot operator to check the build ID.";
            }
            queue.Finish(claim.Job.Id, result, failure);
        }
    }

    private async Task<ImageBuildResult> BuildAsync(ImageBuildJob job, CancellationToken cancellationToken)
    {
        var recipe = job.Profile is null ? null : recipes.Create(job.Profile);
        if (recipe is null || recipe.Revision != job.Revision)
            throw new ImageBuildException("The approved recipe changed. Review it and start a new build.");

        var options = recipes.Settings;
        var repository = $"{options.RegistryPrefix}/{job.WorkspaceId:N}/profiles";
        var tag = $"{repository}:{job.Id:N}";
        var container = $"elsa-image-pilot-{job.Id:N}";
        var directory = Directory.CreateTempSubdirectory("elsa-image-pilot-");
        try
        {
            foreach (var (name, contents) in ImageBuildRecipes.Inputs(recipe))
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, name), contents, cancellationToken);

            await DockerAsync("Docker could not build the approved recipe.", cancellationToken,
                "buildx", "build", "--load", "--network", "none", "--tag", tag,
                "--label", $"{BuildResourceLabel}={options.RegistryPrefix}",
                "--build-context", $"localfeed={options.PackageFeedDirectory}",
                "--build-arg", $"FOUNDATION_IMAGE={options.FoundationImage}",
                "--build-arg", $"PROFILE_BUILDER_IMAGE={options.BuilderImage}", directory.FullName);

            var platform = (await DockerAsync("Docker could not identify the built image platform.", cancellationToken,
                "image", "inspect", "--format", "{{.Os}}/{{.Architecture}}", tag)).Trim();
            if (platform is not ("linux/amd64" or "linux/arm64"))
                throw new ImageBuildException("The built image targets an unsupported platform.");

            queue.Advance(job.Id, ImageBuildState.Verifying);
            var startup = SmokeSettings();
            var args = new List<string> { "run", "--detach", "--rm", "--pull", "never", "--name", container,
                "--network", "none", "--label", $"{BuildResourceLabel}={options.RegistryPrefix}" };
            foreach (var key in startup.Keys)
            {
                args.Add("--env");
                args.Add(key);
            }
            args.Add(tag);
            await DockerAsync("Docker could not start the verification container.", cancellationToken, startup, args);
            await CheckReadyAsync(container, cancellationToken);

            queue.Advance(job.Id, ImageBuildState.Publishing);
            var output = await DockerAsync("The tested image could not be published to the pilot registry.", cancellationToken, "push", tag);
            var digest = PushedDigest.Match(output);
            if (!digest.Success)
                throw new ImageBuildException("The registry did not confirm the image digest.");

            var image = $"{repository}@{digest.Groups[1].Value}";
            return new ImageBuildResult(image, Compose(image, options.StudioImage, platform), platform);
        }
        finally
        {
            await RemoveAsync("rm", "--force", container);
            await RemoveAsync("image", "rm", tag);
            try { directory.Delete(recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { logger.LogWarning("Image build {BuildId} could not remove its scratch directory.", job.Id); }
        }
    }

    private async Task RecoverDockerResourcesAsync(CancellationToken stoppingToken)
    {
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cleanup.CancelAfter(TimeSpan.FromMinutes(1));
        const string failure = "Docker could not reconcile resources from an interrupted image build.";
        var filter = $"label={BuildResourceLabel}={recipes.Settings.RegistryPrefix}";
        var containers = await DockerAsync(failure, cleanup.Token, "container", "ls", "--all", "--quiet", "--filter", filter);
        foreach (var id in containers.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (id is { Length: 12 or 64 } && id.All(char.IsAsciiHexDigitLower))
                await RemoveAsync("rm", "--force", id);

        var images = await DockerAsync(failure, cleanup.Token,
            "image", "ls", "--filter", filter, "--format", "{{.Repository}}:{{.Tag}}");
        foreach (var tag in images.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (tag.StartsWith(recipes.Settings.RegistryPrefix + "/", StringComparison.Ordinal))
                await RemoveAsync("image", "rm", tag);
    }

    private static IReadOnlyDictionary<string, string> SmokeSettings()
    {
        var secrets = RuntimeSecretNames.Values.Distinct().ToDictionary(
            name => name, _ => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        secrets["ELSA_ADMIN_PASSWORD"] = "Pilot!9a" + secrets["ELSA_ADMIN_PASSWORD"];
        var environment = new Dictionary<string, string>(RuntimeSettings);
        foreach (var (key, name) in RuntimeSecretNames)
            environment.Add(key, secrets[name]);
        return environment;
    }

    private static string Compose(string image, string studioImage, string platform)
    {
        var yaml = new StringBuilder($"services:\n  elsa:\n    image: {image}\n    platform: {platform}\n    environment:\n");
        foreach (var (key, value) in RuntimeSettings)
            yaml.AppendLine($"      {key}: '{value}'");
        foreach (var (key, name) in RuntimeSecretNames)
            yaml.AppendLine($"      {key}: '${{{name}:?Set {name} in .env}}'");
        var includeStudio = !string.IsNullOrEmpty(studioImage);
        if (includeStudio)
        {
            yaml.AppendLine("      Cors__AllowedOrigins__0: 'http://127.0.0.1:${ELSA_STUDIO_PORT:-8081}'");
            yaml.AppendLine($"      {Features}FoundationIdentityAspNetCoreIdentity__AllowedReturnUrlOrigins__0: 'http://127.0.0.1:${{ELSA_STUDIO_PORT:-8081}}'");
        }

        yaml.Append("    ports:\n      - '127.0.0.1:${ELSA_PORT:-8080}:8080'\n    volumes:\n      - elsa-data:/app/data\n");
        if (includeStudio)
        {
            yaml.AppendLine("  studio:");
            yaml.AppendLine($"    image: {studioImage}");
            yaml.AppendLine("    environment:");
            yaml.AppendLine("      Studio__BackendBaseUrl: 'http://127.0.0.1:${ELSA_PORT:-8080}'");
            yaml.AppendLine("      Studio__BackendServerBaseUrl: 'http://elsa:8080'");
            yaml.AppendLine("    ports:");
            yaml.AppendLine("      - '127.0.0.1:${ELSA_STUDIO_PORT:-8081}:8080'");
        }

        yaml.Append("volumes:\n  elsa-data:\n");
        return yaml.ToString();
    }

    private static async Task CheckReadyAsync(string container, CancellationToken cancellationToken)
    {
        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readiness.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            while (true)
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(readiness.Token);
                probe.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await DockerAsync("The verification container is still starting.", probe.Token,
                        "exec", container, "bash", "-c", ReadinessProbe);
                    return;
                }
                catch (ImageBuildException) { }
                catch (OperationCanceledException) when (!readiness.IsCancellationRequested) { }

                await Task.Delay(TimeSpan.FromSeconds(1), readiness.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ImageBuildException("The built image did not pass its startup check.");
        }
    }

    private static Task<string> DockerAsync(string failure, CancellationToken cancellationToken, params string[] arguments) =>
        DockerAsync(failure, cancellationToken, null, arguments);

    private static async Task<string> DockerAsync(string failure, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        if (environment is not null)
            foreach (var (key, value) in environment)
                start.Environment[key] = value;
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new ImageBuildException(failure);
        using var cancel = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(CancellationToken.None);
        await Task.WhenAll(output, errors);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new ImageBuildException(failure);
        return output.Result + errors.Result;
    }

    private static async Task RemoveAsync(params string[] arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await DockerAsync("Docker resource cleanup failed.", timeout.Token, arguments); }
        catch (Exception exception) when (exception is ImageBuildException or OperationCanceledException or System.ComponentModel.Win32Exception) { }
    }

    private sealed class ImageBuildException(string message) : Exception(message);
}
