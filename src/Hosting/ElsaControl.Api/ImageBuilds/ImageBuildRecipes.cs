using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace ElsaControl.Api.ImageBuilds;

internal sealed record ImageBuildPreset(string Id, string Name, string Description, string Revision);

internal sealed record ImageBuildRecipe(ImageBuildPreset Preset, IReadOnlyDictionary<string, byte[]> Files);

internal sealed class ImageBuildRecipes(IOptions<ImageBuildPilotOptions> options)
{
    private static readonly string[] InputFiles = ["Dockerfile", "packages.txt", "packages.lock.json", "nuplane.lock.json", "shells.json"];
    private static readonly Regex ImageReference = new(@"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]*(?:@sha256:[0-9a-f]{64})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex RegistryPrefix = new(@"\A[a-z0-9][a-z0-9.-]*(?::[0-9]+)?(?:/[a-z0-9][a-z0-9._-]*)+\z", RegexOptions.CultureInvariant);

    public ImageBuildPilotOptions Settings { get; } = options.Value;
    public bool Enabled => Settings.Workspaces.Length > 0;
    public bool Allows(Guid workspaceId) => Settings.Workspaces.Contains(workspaceId);

    public void Validate()
    {
        if (!Enabled)
            return;

        if (Settings.Workspaces.Contains(Guid.Empty) ||
            !Path.IsPathFullyQualified(Settings.StateDirectory) ||
            !Path.IsPathFullyQualified(Settings.EssentialsRecipeDirectory) ||
            !Path.IsPathFullyQualified(Settings.Elsa3ImportRecipeDirectory) ||
            !Path.IsPathFullyQualified(Settings.PackageFeedDirectory) ||
            !File.Exists(Path.Combine(Settings.PackageFeedDirectory, "NuGet.config")) ||
            !ValidBase(Settings.FoundationImage) ||
            !ValidBase(Settings.BuilderImage) ||
            !ValidOptionalImage(Settings.EssentialsStudioImage) ||
            !ValidOptionalImage(Settings.Elsa3ImportStudioImage) ||
            !RegistryPrefix.IsMatch(Settings.RegistryPrefix))
            throw new InvalidOperationException("Image build pilot requires workspace IDs, absolute recipe, feed and state directories, base image references, and a registry prefix.");

        if (Settings.AllowLocalBaseImages && !Settings.RegistryPrefix.StartsWith("127.0.0.1:", StringComparison.Ordinal))
            throw new InvalidOperationException("Local base images require a loopback registry.");

        _ = List();
    }

    public ImageBuildPreset[] List() => [Read("essentials")!.Preset, Read("elsa-3-import")!.Preset];

    public string StudioImage(string id) => id == "elsa-3-import" ? Settings.Elsa3ImportStudioImage : Settings.EssentialsStudioImage;

    public ImageBuildRecipe? Read(string id)
    {
        var profile = id switch
        {
            "essentials" => (Settings.EssentialsRecipeDirectory, "Essentials", "Workflow design and execution with SQLite."),
            "elsa-3-import" => (Settings.Elsa3ImportRecipeDirectory, "Elsa 3 Import", "Essentials with the Elsa 3 workflow importer."),
            _ => default
        };
        if (profile.Item1 is null)
            return null;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{id}\n{Settings.FoundationImage}\n{Settings.BuilderImage}\n{StudioImage(id)}\n"));
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in InputFiles)
        {
            var bytes = File.ReadAllBytes(Path.Combine(profile.Item1, name));
            hash.AppendData(Encoding.UTF8.GetBytes($"{name}:{bytes.Length}\n"));
            hash.AppendData(bytes);
            files.Add(name, bytes);
        }

        return new ImageBuildRecipe(
            new ImageBuildPreset(id, profile.Item2, profile.Item3, Convert.ToHexStringLower(hash.GetHashAndReset())), files);
    }

    private bool ValidOptionalImage(string reference) => reference.Length == 0 || ValidBase(reference);

    private bool ValidBase(string reference) => ImageReference.IsMatch(reference)
        && (Settings.AllowLocalBaseImages || reference.Contains("@sha256:", StringComparison.Ordinal));
}
