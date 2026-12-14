using System.Security.Cryptography;
using System.Text;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Recall.Web;

// Resolve only packaged names. No part of a request is passed to a filesystem API.
internal sealed class Site
{
    private readonly Dictionary<string, string> _files = [with(StringComparer.Ordinal)];

    public string ImportMapHash { get; }

    public Site(string home)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "web");
        string relative = Path.GetRelativePath(root, home);
        if (relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new ArgumentException("Choose a RECALL_HOME outside the web asset directory.");
        }
        if (Directory.Exists(root) && new DirectoryInfo(root).LinkTarget == null)
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string file in Directory.EnumerateFiles(root, "*", options))
            {
                string path = "/" + Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                string asset = Path.GetExtension(path) is ".br" or ".gz" ? path[..^3] : path;
                if (asset is "/index.html" or "/bootstrap.js" or "/Recall.Web.styles.css" or "/css/app.css" or "/recall.svg" or "/library.svg" ||
                    ((asset.StartsWith("/_framework/", StringComparison.Ordinal) || asset.StartsWith("/_content/", StringComparison.Ordinal))
                     && Path.GetExtension(asset) is ".wasm" or ".dat" or ".js" or ".css" or ".map" or ".json"))
                {
                    _files.Add(path, file);
                }
            }
        }
        string[] required = ["/index.html", "/bootstrap.js", "/css/app.css", "/Recall.Web.styles.css", "/_framework/blazor.webassembly.js",
            "/_content/Microsoft.FluentUI.AspNetCore.Components/Microsoft.FluentUI.AspNetCore.Components.lib.module.js"];
        if (required.Any(path => !_files.ContainsKey(path)) ||
            !_files.Keys.Any(path => path.StartsWith("/_framework/Recall.Web.") && path.EndsWith(".wasm")))
        {
            throw new FileNotFoundException("Missing web assets. Install the complete web/ directory beside recall.");
        }

        // The SDK emits an inline import map for fingerprinted runtime modules.
        const string Marker = """<script type="importmap">""";
        string html = File.ReadAllText(_files["/index.html"]).ReplaceLineEndings("\n");
        int start = html.IndexOf(Marker, StringComparison.Ordinal);
        int end = html.IndexOf("</script>", Math.Max(0, start), StringComparison.Ordinal);
        if (start < 0 || end < start + Marker.Length)
        {
            throw new InvalidDataException("Missing import map. Republish the Recall web assets.");
        }
        string map = html[(start + Marker.Length)..end];
        ImportMapHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(map)));
    }

    public void Map(WebApplication app) => app.MapFallback("/{**path}", RespondAsync).AllowAnonymous();

    private static bool Navigation(string path) => path.TrimEnd('/').Split('/') is
        [""] or ["", "models"] or ["", "collections", _, "documents" or "search" or "sync" or "info"]
        or ["", "collections", _, "documents", _];

    private async Task RespondAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        string path = request.Path.Value ?? "/";
        bool shell = Navigation(path);
        if (shell)
        {
            path = "/index.html";
        }
        if ((!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) ||
            !_files.TryGetValue(path, out string? file) || path.EndsWith(".br") || path.EndsWith(".gz"))
        {
            await ManagementAccess.Error(context, 404, "not_found", "Unknown route or asset.");
            return;
        }

        HttpResponse response = context.Response;
        response.ContentType = Path.GetExtension(path) switch
        {
            ".wasm" => "application/wasm",
            ".css" => "text/css",
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript",
            ".svg" => "image/svg+xml",
            ".json" or ".map" => "application/json",
            ".png" => "image/png",
            _ => "application/octet-stream"
        };
        if (path != "/index.html")
        {
            string fingerprint = Path.GetFileNameWithoutExtension(path).Split('.')[^1];
            response.Headers.CacheControl = path.StartsWith("/_framework/") && fingerprint.Length == 10 && fingerprint.All(char.IsAsciiLetterOrDigit)
                ? "public, max-age=31536000, immutable" : "no-cache";
        }
        response.Headers.Vary = "Accept-Encoding";
        foreach (StringWithQualityHeaderValue encoding in request.GetTypedHeaders().AcceptEncoding
                     .OrderByDescending(e => e.Quality ?? 1)
                     .ThenByDescending(e => e.Value.Equals("br", StringComparison.OrdinalIgnoreCase)))
        {
            string? algorithm = encoding.Value.Value?.ToLowerInvariant();
            if (encoding.Quality == 0 || algorithm is not ("br" or "gzip"))
            {
                continue;
            }
            if (_files.TryGetValue(path + (algorithm == "br" ? ".br" : ".gz"), out string? compressed))
            {
                response.Headers.ContentEncoding = algorithm;
                file = compressed;
                break;
            }
        }
        response.ContentLength = new FileInfo(file).Length;
        if (HttpMethods.IsGet(request.Method))
        {
            await response.SendFileAsync(file, context.RequestAborted);
        }
    }
}
