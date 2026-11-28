namespace ElsaControl.Api.ImageBuilds;

internal sealed class ImageBuildPilotOptions
{
    public const string Section = "ImageBuildPilot";

    public Guid[] Workspaces { get; init; } = [];
    public string StateDirectory { get; init; } = "";
    public string EssentialsRecipeDirectory { get; init; } = "";
    public string ProfileCatalogPath { get; init; } = "";
    public string PackageFeedDirectory { get; init; } = "";
    public string FoundationImage { get; init; } = "";
    public string BuilderImage { get; init; } = "";
    public string StudioImage { get; init; } = "";
    public string RegistryPrefix { get; init; } = "";
    public bool AllowLocalBaseImages { get; init; }
    public bool RunLocalWorker { get; init; }
    public string WorkerUrl { get; init; } = "";
    public string WorkerCertificateSha256 { get; init; } = "";
    public string WorkerKey { get; init; } = "";
}
