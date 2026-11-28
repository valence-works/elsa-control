using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace ElsaControl.Api.ImageBuilds;

internal sealed record ProfilePackage(string Id, string Version, string[] Features);
internal sealed record BuildProfile(ProfilePackage[] Packages);
internal sealed record ImageBuildRecipe(string Revision, BuildProfile Profile, string Packages, string Shells);
internal sealed class ProfileBuildException(string message) : Exception(message);

internal sealed class ImageBuildRecipes(IOptions<ImageBuildPilotOptions> options)
{
    private const string Dockerfile = """
        ARG PROFILE_BUILDER_IMAGE
        ARG FOUNDATION_IMAGE
        FROM ${PROFILE_BUILDER_IMAGE} AS builder
        WORKDIR /profile
        COPY packages.txt ./
        RUN --mount=type=bind,from=localfeed,source=.,target=/local-feed \
            elsa-profile assemble --nuget-config /local-feed/NuGet.config --output /out
        FROM ${FOUNDATION_IMAGE}
        RUN --mount=type=bind,from=builder,source=/out/foundation-base.sha256,target=/tmp/foundation-base.sha256 \
            sha256sum -c /tmp/foundation-base.sha256 && mkdir -p /app/data
        ENV ConnectionStrings__Elsa="Data Source=/app/data/elsa.db"
        COPY --from=builder /out/app/ /app/
        COPY --from=builder /out/packages.lock.json /app/profile-packages.lock.json
        COPY shells.json /app/shells.json
        """;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly Regex PackageId = new(@"\A[A-Za-z0-9_][A-Za-z0-9._-]{0,99}\z");
    private static readonly Regex Version = new(@"\A[0-9]+(?:\.[0-9]+){2,3}(?:-[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*)?\z");
    private static readonly Regex FeatureId = new(@"\A[A-Za-z0-9_][A-Za-z0-9._-]{0,159}\z");
    private static readonly Regex ImageReference = new(@"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]*(?:@sha256:[0-9a-f]{64})?\z");
    private static readonly Regex RegistryPrefix = new(@"\A[a-z0-9][a-z0-9.-]*(?::[0-9]+)?(?:/[a-z0-9][a-z0-9._-]*)+\z");
    private readonly Lazy<string> _feedFingerprint = new(() => FingerprintFeed(options.Value.PackageFeedDirectory));

    public ImageBuildPilotOptions Settings { get; } = options.Value;
    public bool Enabled => Settings.Workspaces.Length > 0;
    public bool Allows(Guid workspaceId) => Settings.Workspaces.Contains(workspaceId);

    public void Validate()
    {
        if (!Enabled) return;
        if (Settings.Workspaces.Contains(Guid.Empty) ||
            !Path.IsPathFullyQualified(Settings.StateDirectory) ||
            !Path.IsPathFullyQualified(Settings.EssentialsRecipeDirectory) ||
            !Path.IsPathFullyQualified(Settings.ProfileCatalogPath) ||
            !Path.IsPathFullyQualified(Settings.PackageFeedDirectory) ||
            !File.Exists(Path.Combine(Settings.PackageFeedDirectory, "NuGet.config")) ||
            !ValidBase(Settings.FoundationImage) ||
            !ValidBase(Settings.BuilderImage) ||
            (Settings.StudioImage.Length > 0 && !ValidBase(Settings.StudioImage)) ||
            !RegistryPrefix.IsMatch(Settings.RegistryPrefix))
            throw new InvalidOperationException("Profile builds require workspace IDs, absolute paths, approved base images, and a registry prefix.");

        if (Settings.AllowLocalBaseImages && !Settings.RegistryPrefix.StartsWith("127.0.0.1:", StringComparison.Ordinal))
            throw new InvalidOperationException("Local base images require a loopback registry.");

        _ = Create(new BuildProfile([]));
    }

    public ProfilePackage[] Catalog()
    {
        var entries = JsonSerializer.Deserialize<ProfilePackage[]>(File.ReadAllText(Settings.ProfileCatalogPath), Json)
            ?? throw new InvalidOperationException("The profile package catalog is unreadable.");
        foreach (var entry in entries)
        {
            if (entry is null || !ValidPin(entry) || !File.Exists(Path.Combine(Settings.PackageFeedDirectory,
                $"{entry.Id.ToLowerInvariant()}.{entry.Version.ToLowerInvariant()}.nupkg")))
                throw new InvalidOperationException("The profile catalog must contain valid package pins with matching offline archives.");
        }

        if (entries.DistinctBy(p => $"{p.Id}:{p.Version}", StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new InvalidOperationException("The profile catalog has duplicate package versions.");
        return entries;
    }

    public ImageBuildRecipe Create(BuildProfile? requested)
    {
        if (requested?.Packages is null || requested.Packages.Length > 24)
            throw new ProfileBuildException("Select up to 24 approved packages.");
        if (requested.Packages.Any(p => p is null || !ValidPin(p)) ||
            requested.Packages.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).Count() != requested.Packages.Length)
            throw new ProfileBuildException("Choose a single approved version per package and valid feature names.");

        var approved = Catalog();
        var packages = new List<ProfilePackage>(requested.Packages.Length);
        foreach (var request in requested.Packages)
        {
            var entry = approved.SingleOrDefault(item => string.Equals(item.Id, request.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Version, request.Version, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                throw new ProfileBuildException($"{request.Id} {request.Version} is unavailable in the approved profile catalog.");
            var names = request.Features.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var features = entry.Features.Where(names.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            if (features.Length != names.Count)
                throw new ProfileBuildException($"One or more selected features are unavailable for {entry.Id} {entry.Version}.");
            packages.Add(entry with { Features = features });
        }

        var lockPath = Path.Combine(Settings.EssentialsRecipeDirectory, "packages.lock.json");
        using var baseline = JsonDocument.Parse(File.ReadAllBytes(lockPath));
        var roots = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in baseline.RootElement.GetProperty("dependencies").EnumerateObject())
        foreach (var package in target.Value.EnumerateObject())
        {
            if (package.Value.GetProperty("type").GetString() == "Direct")
                roots[package.Name] = package.Value.GetProperty("resolved").GetString()!;
        }

        var shell = JsonNode.Parse(File.ReadAllText(Path.Combine(Settings.EssentialsRecipeDirectory, "shells.json")))!.AsObject();
        var shellFeatures = shell["CShells"]!["Shells"]!["default"]!["Features"]!.AsObject();
        foreach (var item in packages)
        {
            if (roots.TryGetValue(item.Id, out var version) && !string.Equals(version, item.Version, StringComparison.OrdinalIgnoreCase))
                throw new ProfileBuildException($"{item.Id} must use baseline version {version}.");
            roots[item.Id] = item.Version;
            foreach (var feature in item.Features)
            {
                var key = shellFeatures.Select(entry => entry.Key)
                    .FirstOrDefault(existing => string.Equals(existing, feature, StringComparison.OrdinalIgnoreCase)) ?? feature;
                if (shellFeatures[key] is null or JsonValue)
                    shellFeatures[key] = new JsonObject();
            }
        }

        var pins = string.Join('\n', roots.Select(entry => $"{entry.Key} [{entry.Value}]")) + "\n";
        var shells = shell.ToJsonString(Json) + "\n";
        var profile = new BuildProfile(packages.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray());
        var review = JsonSerializer.Serialize(new { Dockerfile, pins, shells, profile, Feed = _feedFingerprint.Value, Settings.FoundationImage, Settings.BuilderImage, Settings.StudioImage }, Json);
        return new ImageBuildRecipe(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(review))), profile, pins, shells);
    }

    private static string FingerprintFeed(string directory)
    {
        using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var archives = Directory.EnumerateFiles(directory, "*.nupkg", SearchOption.AllDirectories);
        foreach (var path in archives.Append(Path.Combine(directory, "NuGet.config")).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
            fingerprint.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            using var stream = File.OpenRead(path);
            fingerprint.AppendData(SHA256.HashData(stream));
        }

        return Convert.ToHexStringLower(fingerprint.GetHashAndReset());
    }

    public static IReadOnlyDictionary<string, string> Inputs(ImageBuildRecipe recipe) =>
        new Dictionary<string, string> { ["Dockerfile"] = Dockerfile, ["packages.txt"] = recipe.Packages, ["shells.json"] = recipe.Shells };

    private static bool ValidPin(ProfilePackage p) =>
        p.Id is not null && PackageId.IsMatch(p.Id) && p.Version is { Length: <= 100 } &&
        Version.IsMatch(p.Version) && p.Features is { Length: <= 64 } &&
        p.Features.All(feature => feature is not null && FeatureId.IsMatch(feature));

    private bool ValidBase(string reference) => ImageReference.IsMatch(reference)
        && (Settings.AllowLocalBaseImages || reference.Contains("@sha256:", StringComparison.Ordinal));
}
