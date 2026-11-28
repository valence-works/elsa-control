using System.Security.Cryptography;
using System.Text;

namespace ElsaControl.Api.ImageBuilds;

internal static class ImageBuildHost
{
    public static async Task RunAsync()
    {
        var builder = WebApplication.CreateBuilder();
        var configuration = builder.Configuration.GetSection(ImageBuildPilotOptions.Section);
        var key = configuration[nameof(ImageBuildPilotOptions.WorkerKey)];
        if (key is null || key.Length < 43)
            throw new InvalidOperationException("A dedicated image worker requires a private access key.");

        builder.Services.Configure<ImageBuildPilotOptions>(configuration);
        builder.Services.AddSingleton<ImageBuildRecipes>();
        builder.Services.AddSingleton<ImageBuildQueue>();
        builder.Services.AddHostedService<ImageBuildWorker>();
        var app = builder.Build();
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(key));

        app.Use(async (context, next) =>
        {
            if (!context.Request.IsHttps ||
                !context.Request.Headers.TryGetValue(ImageBuildWorkerClient.KeyHeader, out var presented) ||
                !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(Encoding.UTF8.GetBytes(presented.ToString()))))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next(context);
        });

        app.MapImageBuildEndpoints(privateWorker: true);
        await app.RunAsync();
    }
}
