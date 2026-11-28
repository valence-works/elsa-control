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
                ? Results.Ok(new { catalog = recipes.Catalog(), jobs = queue.List(workspaceId) })
                : Results.NotFound()).RequireWorkspaceAccess();

        builds.MapGet("/{buildId:guid}", (Guid workspaceId, Guid buildId, ImageBuildRecipes recipes, ImageBuildQueue queue) =>
            recipes.Allows(workspaceId) && queue.Get(workspaceId, buildId) is { } job
                ? Results.Ok(job)
                : Results.NotFound()).RequireWorkspaceAccess();

        builds.MapPost("/preview", (Guid workspaceId, BuildProfile request, ImageBuildRecipes recipes) =>
        {
            if (!recipes.Allows(workspaceId))
                return Results.NotFound();
            try { return Results.Ok(recipes.Create(request)); }
            catch (ProfileBuildException error) { return Results.Problem(error.Message, statusCode: StatusCodes.Status400BadRequest); }
        }).RequireWorkspaceAccess();

        builds.MapPost("", (Guid workspaceId, StartImageBuild request, ImageBuildRecipes recipes, ImageBuildQueue queue) =>
        {
            if (!recipes.Allows(workspaceId))
                return Results.NotFound();
            if (request.RequestId == Guid.Empty)
                return Results.Problem("A request ID is required.", statusCode: StatusCodes.Status400BadRequest);

            try
            {
                var recipe = recipes.Create(request.Profile);
                if (recipe.Revision != request.Revision)
                    return Results.Problem("The profile changed. Review it before building.", statusCode: StatusCodes.Status409Conflict);

                var (job, conflict) = queue.Enqueue(workspaceId, request.RequestId, recipe);
                return job is null
                    ? Results.Problem(conflict, statusCode: StatusCodes.Status409Conflict)
                    : Results.Accepted($"/api/workspaces/{workspaceId}/builder/image-builds/{job.Id}", job);
            }
            catch (ProfileBuildException error)
            {
                return Results.Problem(error.Message, statusCode: StatusCodes.Status400BadRequest);
            }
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

    internal sealed record StartImageBuild(Guid RequestId, BuildProfile Profile, string Revision);
}
