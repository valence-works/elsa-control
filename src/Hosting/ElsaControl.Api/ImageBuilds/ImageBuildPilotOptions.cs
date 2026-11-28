namespace ElsaControl.Api.ImageBuilds;

internal sealed class ImageBuildPilotOptions
{
    public const string Section = "ImageBuildPilot";

    public Guid[] Workspaces { get; init; } = [];
    public string StateDirectory { get; init; } = "";
    public string EssentialsRecipeDirectory { get; init; } = "";
    public string Elsa3ImportRecipeDirectory { get; init; } = "";
    public string PackageFeedDirectory { get; init; } = "";
    public string FoundationImage { get; init; } = "";
    public string BuilderImage { get; init; } = "";
    public string EssentialsStudioImage { get; init; } = "";
    public string Elsa3ImportStudioImage { get; init; } = "";
    public string RegistryPrefix { get; init; } = "";
    public bool AllowLocalBaseImages { get; init; }
}
