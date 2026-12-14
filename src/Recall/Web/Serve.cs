using System.CommandLine;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Recall.Core;
using Recall.Embeddings;
using Recall.Sqlite;
using Recall.Web.Contracts;

namespace Recall.Web;

internal static class Serve
{
    public static Command Command()
    {
        var port = new Option<int>("--port") { DefaultValueFactory = _ => 5278, Description = "Local HTTP port" };
        var rotate = new Option<bool>("--rotate-token") { Description = "Replace the workspace management token" };
        var command = new Command("serve", "Open the local web workspace") { port, rotate };
        command.SetAction(async (args, cancellation) =>
        {
            try
            {
                await RunAsync(args.GetValue(port), args.GetValue(rotate), cancellation);
                return 0;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"recall: {error.Message}");
                return 1;
            }
        });
        return command;
    }

    private static async Task<Store> StartAsync(Workspace home, WebApplication app, string origin, ManagementAccess access, bool rotate, CancellationToken cancellation)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(home.Home);
        }
        else
        {
            Directory.CreateDirectory(home.Home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        access.CheckHome();
        using IDisposable writer = home.LockWriter();
        using var models = new Models(home);
        var anchor = new Store(home, true, models.Initial);
        try
        {
            try
            {
                await app.StartAsync(cancellation);
            }
            catch (IOException e)
            {
                throw new IOException($"Cannot listen on {origin}. Choose another port with recall serve --port <number>.", e);
            }
            access.Initialize(rotate);
            return anchor;
        }
        catch
        {
            anchor.Dispose();
            throw;
        }
    }

    private static async Task RunAsync(int port, bool rotate, CancellationToken cancellation)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentException("Choose a port from 1 to 65535 with --port.");
        }

        var home = Workspace.Resolve(Environment.GetEnvironmentVariable("RECALL_HOME"));
        var site = new Site();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production
        });
        // Never inherit extra endpoints or emit request URLs (including the launch token).
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ListenLocalhost(port);
            options.Limits.MaxRequestBodySize = 64 * 1024;
            options.Limits.MaxConcurrentConnections = 128;
        });
        await using WebApplication app = builder.Build();
        string host = port == 80 ? "localhost" : $"localhost:{port}";
        string origin = $"http://{host}";
        var access = new ManagementAccess(home, host, site.ImportMapHash);
        app.UseRouting();
        app.Use(access.GuardAsync);
        app.MapGet("/api/access", (HttpContext context) => TypedResults.Json(
            new Access(access.WorkspaceId, access.Valid(context.Request) ? "manage" : "read-only"), ApiJson.Default.Access)).AllowAnonymous();
        using var readers = new Models(home);
        var api = new LibraryApi(home, readers);
        api.Map(app);
        site.Map(app);

        // Keep the WAL sidecars initialized for the lifetime of the host.
        // This connection holds neither a transaction nor the writer lease.
        using Store anchor = await StartAsync(home, app, origin, access, rotate, cancellation);
        Console.WriteLine($"Recall is listening on localhost.\nOpen {origin}/?token={access.Token}\nPress Ctrl+C to stop.");
        try
        {
            await app.WaitForShutdownAsync(cancellation);
        }
        finally
        {
            await api.Drain();
        }
    }
}
