using ElsaControl.Api.Authentication;
using ElsaControl.Api.Workspace;
using ElsaControl.PackageCatalog.Core.Accounts;

namespace ElsaControl.Api.ImageBuilds;

internal static class ImageBuildEndpoints
{
    public static void MapImageBuildEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var builds = endpoints.MapGroup("/api/workspaces/{workspaceId:guid}/builder/image-builds")
            .WithTags("Workspace Runtime Builder").PrivateNoStore();

        builds.MapGet("", (Guid workspaceId, ImageBuildRecipes recipes, ImageBuildQueue queue) =>
            recipes.Allows(workspaceId)
                ? Results.Ok(new { presets = recipes.List(), jobs = queue.List(workspaceId) })
                : Results.NotFound()).RequireWorkspaceAccess();

        builds.MapGet("/{buildId:guid}", (Guid workspaceId, Guid buildId, ImageBuildRecipes recipes, ImageBuildQueue queue) =>
            recipes.Allows(workspaceId) && queue.Get(workspaceId, buildId) is { } job
                ? Results.Ok(job)
                : Results.NotFound()).RequireWorkspaceAccess();

        builds.MapPost("", (Guid workspaceId, StartImageBuild request, ImageBuildRecipes recipes, ImageBuildQueue queue) =>
        {
            if (!recipes.Allows(workspaceId))
                return Results.NotFound();

            var preset = recipes.Read(request.Preset)?.Preset;
            if (request.RequestId == Guid.Empty || preset is null)
                return Results.Problem("Select an available image preset.", statusCode: StatusCodes.Status400BadRequest);

            if (preset.Revision != request.Revision)
                return Results.Problem("The recipe changed. Review the current preset before building.", statusCode: StatusCodes.Status409Conflict);

            var (job, conflict) = queue.Enqueue(workspaceId, request.RequestId, preset);
            return job is null
                ? Results.Problem(conflict, statusCode: StatusCodes.Status409Conflict)
                : Results.Accepted($"/api/workspaces/{workspaceId}/builder/image-builds/{job.Id}", job);
        }).RequireWorkspaceAccess(WorkspaceOperation.MutateWorkspaceResource);

        builds.MapPost("/{buildId:guid}/cancel", (Guid workspaceId, Guid buildId, ImageBuildRecipes recipes, ImageBuildQueue queue) =>
        {
            if (!recipes.Allows(workspaceId) || queue.Cancel(workspaceId, buildId) is not { } job)
                return Results.NotFound();

            return job.State == ImageBuildState.Publishing
                ? Results.Problem("The image is already being published.", statusCode: StatusCodes.Status409Conflict)
                : Results.Ok(job);
        }).RequireWorkspaceAccess(WorkspaceOperation.MutateWorkspaceResource);
    }

    internal sealed record StartImageBuild(Guid RequestId, string Preset, string Revision);
}
