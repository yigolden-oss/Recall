using System.Security.Cryptography;
using System.Text;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

using Recall.Core;
using Recall.Web.Contracts;

namespace Recall.Web;

internal sealed class ManagementAccess(Workspace home, string host, string importMapHash)
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly string _file = Path.Combine(home.Home, "management.token");
    public string WorkspaceId { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(home.Home)))[..32];
    private volatile string? _launchToken;
    public string? Token => _launchToken;

    private FileInfo CheckPermissions()
    {
        var info = new FileInfo(_file);
        if (OperatingSystem.IsWindows())
        {
            WindowsPermissions.Check(new DirectoryInfo(home.Home), info);
            return info;
        }
        if ((File.GetUnixFileMode(home.Home) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw new UnauthorizedAccessException("Remove group and other write access from the Recall home before serving.");
        }
        if (info.LinkTarget != null || (info.Exists && info.UnixFileMode != Private))
        {
            throw new UnauthorizedAccessException("The workspace management token must be a private file (mode 0600).");
        }
        return info;
    }

    public void CheckHome() => CheckPermissions();

    // Called after binding under the workspace writer lock. A port conflict must not rotate credentials.
    public void Initialize(bool rotate)
    {
        FileInfo info = CheckPermissions();
        if (!info.Exists || rotate)
        {
            string temp = Path.Combine(home.Home, Id.New("token"));
            try
            {
                string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('/', '_').Replace('+', '-');
                using (var stream = OperatingSystem.IsWindows()
                    ? WindowsPermissions.CreateToken(temp)
                    : new FileStream(temp, new FileStreamOptions
                        {
                            Mode = FileMode.CreateNew,
                            Access = FileAccess.Write,
                            Share = FileShare.None,
                            UnixCreateMode = Private
                        }))
                {
                    stream.Write(Encoding.ASCII.GetBytes(token));
                }
                File.Move(temp, _file, rotate);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        _launchToken = ReadToken();
    }

    private string ReadToken()
    {
        FileInfo info = CheckPermissions();
        if (!info.Exists || info.Length != 43 ||
            File.ReadAllText(_file) is not { Length: 43 } value || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
        {
            throw new InvalidDataException("Invalid management token. Check its permissions and restart with --rotate-token.");
        }
        return value;
    }

    public bool Valid(HttpRequest request)
    {
        string header = request.Headers.Authorization.ToString();
        if (header.Length != 50 || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        try
        {
            // A second host can rotate the token for this same workspace.
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[7..]), Encoding.ASCII.GetBytes(ReadToken()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    public async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        HttpRequest request = context.Request;
        IHeaderDictionary headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = $"default-src 'self'; script-src 'self' 'wasm-unsafe-eval' 'sha256-{importMapHash}'; style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data:; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
        if (!string.Equals(request.Host.Value, host, StringComparison.OrdinalIgnoreCase) ||
            (request.Headers.ContainsKey("Origin") && request.Headers.Origin.ToString() != $"http://{host}") ||
            (request.Path.StartsWithSegments("/api") && request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "none" or "same-origin")))
        {
            await Error(context, 403, "origin", "Use the local Recall address printed by the server.");
            return;
        }
        if (_launchToken == null)
        {
            await Error(context, 503, "starting", "The workspace is starting. Try again shortly.");
            return;
        }
        if (context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() == null && !Valid(request))
        {
            headers.WWWAuthenticate = "Bearer";
            await Error(context, 401, "unauthorized", "Reopen the launch link to manage this workspace.");
            return;
        }
        try
        {
            await next(context);
        }
        catch (Exception e) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            var failure = ApiFailure.Describe(e);
            await Error(context, failure.Status, failure.Error.Code, failure.Message);
        }
    }

    public static Task Error(HttpContext context, int status, string code, string message)
        => TypedResults.Json(new ApiError(code, message), ApiJson.Default.ApiError, statusCode: status).ExecuteAsync(context);
}
