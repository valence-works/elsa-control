using System.Net.Security;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace ElsaControl.Api.ImageBuilds;

internal sealed class ImageBuildProxy(ImageBuildRecipes recipes, ImageBuildWorkerClient worker) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (recipes.Settings.WorkerUrl.Length == 0 && recipes.Settings.RunLocalWorker)
            return next(context);

        var request = context.HttpContext.Request;
        if (!Guid.TryParse(request.RouteValues["workspaceId"]?.ToString(), out var workspaceId) || !recipes.Allows(workspaceId))
            return ValueTask.FromResult<object?>(Results.NotFound());

        var body = context.Arguments.FirstOrDefault(argument => argument is BuildProfile or ImageBuildEndpoints.StartImageBuild);
        return DispatchAsync();

        async ValueTask<object?> DispatchAsync() => await worker.SendAsync(request, body);
    }
}

internal sealed class ImageBuildWorkerClient(IOptions<ImageBuildPilotOptions> options, ILogger<ImageBuildWorkerClient> logger) : IDisposable
{
    internal const string KeyHeader = "X-Elsa-Image-Worker-Key";
    private readonly ImageBuildPilotOptions _settings = options.Value;
    private readonly HttpClient _client = CreateClient(options.Value.WorkerCertificateSha256);

    public async Task<IResult> SendAsync(HttpRequest incoming, object? body)
    {
        var workerKey = _settings.WorkerKey.Trim();
        if (!Uri.TryCreate(_settings.WorkerUrl, UriKind.Absolute, out var worker) || worker.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(worker.UserInfo) || workerKey.Length < 43 ||
            !workerKey.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-') ||
            _settings.WorkerCertificateSha256.Length != 64)
            return Results.Problem("The image build worker is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);

        var target = new UriBuilder(worker) { Path = incoming.Path.Value, Query = "", Fragment = "" }.Uri;
        using var outgoing = new HttpRequestMessage(new HttpMethod(incoming.Method), target);
        outgoing.Headers.Add(KeyHeader, workerKey);
        if (body is not null)
            outgoing.Content = JsonContent.Create(body, body.GetType());
        try
        {
            using var response = await _client.SendAsync(outgoing, incoming.HttpContext.RequestAborted);
            if ((int)response.StatusCode >= 500 || response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                logger.LogWarning("The image build worker returned status {WorkerStatus}.", (int)response.StatusCode);
                return Results.Problem("The image build worker is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Accepted && response.Headers.Location is { IsAbsoluteUri: false } location)
                incoming.HttpContext.Response.Headers.Location = location.OriginalString;
            return Results.Content(await response.Content.ReadAsStringAsync(incoming.HttpContext.RequestAborted),
                response.Content.Headers.ContentType?.ToString() ?? "application/json", statusCode: (int)response.StatusCode);
        }
        catch (Exception exception) when (!incoming.HttpContext.RequestAborted.IsCancellationRequested &&
                                          exception is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("The image build worker could not be reached. Type {ErrorType}.", exception.GetType().Name);
            return Results.Problem("The image build worker is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static HttpClient CreateClient(string fingerprint) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            certificate is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
            DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime() &&
            certificate.GetCertHashString(HashAlgorithmName.SHA256).Equals(fingerprint, StringComparison.OrdinalIgnoreCase)
    }) { Timeout = TimeSpan.FromSeconds(15) };

    public void Dispose() => _client.Dispose();
}
