using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Microsoft.AspNetCore.Http;

using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed class ApiFailure(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public ApiError Error { get; } = new(code, message);

    public static ApiFailure Missing(string subject) => new(404, "not_found", $"{subject} not found. Refresh the workspace.");
    public static ApiFailure Stale() => new(409, "revision_changed", "This revision changed. Reload the document or rerun the search.");

    public static ApiFailure Describe(Exception error) => error switch
    {
        ApiFailure known => known,
        Core.RevisionChangedException => Stale(),
        JsonException or BadHttpRequestException => new(400, "invalid_body", "Check the JSON fields and request size."),
        ArgumentException => new(400, "invalid_argument", error.Message),
        FileNotFoundException or DirectoryNotFoundException => new(404, "path_missing", "The requested path is no longer available."),
        InvalidDataException or InvalidOperationException => new(409, "unavailable", error.Message),
        UnauthorizedAccessException => new(400, "access_denied", "Recall cannot access this path. Check file permissions."),
        IOException => new(409, "busy", "Workspace data is busy or unavailable. Refresh and check the source and index."),
        _ => new(500, "request_failed", "Recall could not complete the request. Refresh and check workspace status.")
    };

    public static async Task<T> ReadAsync<T>(HttpRequest request, JsonTypeInfo<T> metadata) where T : class
    {
        if (!request.HasJsonContentType())
        {
            throw new ArgumentException("Send a JSON request body.");
        }
        return await request.ReadFromJsonAsync(metadata, request.HttpContext.RequestAborted)
            ?? throw new ArgumentException("Supply a JSON object.");
    }
}
