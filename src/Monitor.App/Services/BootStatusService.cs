using System.ComponentModel;
using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Monitor.App.Api;
using Monitor.App.Infrastructure.Config;
using Monitor.App.Models;
using Serilog;

namespace Monitor.App.Services;

internal sealed class BootStatusService : ServiceBase
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    private BootStatusService()
    {
        ServiceName = BootPublication.ServiceName;
        CanStop = true;
        CanShutdown = true;
        AutoLog = false;
    }

    public static int Run()
    {
        if (!BootPublication.IsDefaultInstallation) return 1;
        using var service = new BootStatusService();
        ServiceBase.Run(service);
        return service.ExitCode;
    }

    protected override void OnStart(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .WriteTo.File(Path.Combine(BootPublication.InstallDirectory, "boot-status.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 5,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} | {Level:u} | {Message}{NewLine}{Exception}")
            .CreateLogger();
        _worker = Task.Run(() => RunAsync(_stop.Token));
        _ = _worker.ContinueWith(_ => Stop(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    protected override void OnStop()
    {
        RequestAdditionalTime(15_000);
        StopPublisher();
    }

    protected override void OnShutdown() => StopPublisher();

    private void StopPublisher()
    {
        try
        {
            _stop.Cancel();
            _worker?.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error("Unattended status stopped ({ErrorType})", ex.GetType().Name);
            ExitCode = 1;
        }
        finally { Log.CloseAndFlush(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _stop.Dispose();
        base.Dispose(disposing);
    }

    private static async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    if (!BootPublication.DesktopRunning() && BootPublication.Read() is { } publication)
                    {
                        using var lease = BootPublication.TryAcquireOrigin(BootPublication.InstallDirectory);
                        if (lease != null && !BootPublication.DesktopRunning())
                            await PublishUntilDesktopAsync(publication, stop);
                    }
                }
                catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or JsonException)
                {
                    Log.Warning("Unattended status retry ({ErrorType})", ex.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static async Task PublishUntilDesktopAsync(BootPublication publication, CancellationToken stop)
    {
        var info = new WebServerInfo();
        var settings = new AppSettings
        {
            WebServerPort = publication.Port, WebServerEnabled = true, TunnelEnabled = true,
            CloudflareTunnelId = publication.TunnelId, CloudflareHostname = publication.Hostname,
            CloudflareTunnelName = "sentinel-boot", CloudflareProtocol = publication.Protocol
        };
        await using var origin = CreateOrigin(publication.Port, info);
        using var tunnel = new TunnelService(settings, info, publication);
        await origin.StartAsync(stop);
        info.MarkStarted(publication.Port);
        await tunnel.StartAsync(stop);
        try
        {
            while (!BootPublication.DesktopRunning() && BootPublication.StillAllowed(publication) && !tunnel.BootConnectorStopped)
                await Task.Delay(750, stop);
            if (tunnel.BootConnectorStopped && !BootPublication.DesktopRunning())
            {
                Log.Warning("Unattended tunnel will retry");
                for (var attempt = 0; attempt < 7 && !BootPublication.DesktopRunning(); attempt++)
                    await Task.Delay(TimeSpan.FromSeconds(2), stop);
            }
        }
        finally
        {
            await tunnel.ShutdownAsync(CancellationToken.None);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await origin.StopAsync(deadline.Token);
        }
    }

    internal static WebApplication CreateOrigin(int port, WebServerInfo info)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory
        });
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseWebSecurityHeaders();

        static AppStatus AwaitingDesktop() => new()
        {
            ComputerStatus = "unknown",
            Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            RemoteControl = new() { Status = "awaiting_desktop" },
            Compute = new() { Status = "awaiting_desktop" }
        };

        var empty = new AppSettings();
        IResult Page(HttpContext context)
        {
            context.Response.Headers.CacheControl = "no-store";
            var nonce = WebSecurityHeaders.AllowPageInlineAssets(context.Response);
            return Results.Content(WebStatusPageEndpoints.BuildPage(AwaitingDesktop(), [], empty, nonce), "text/html; charset=utf-8");
        }
        app.MapPublicPageAssets();
        app.MapGet("/", Page);
        app.MapGet("/status", Page);
        app.MapGet("/api/status/public", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(PublicStatusView.From(AwaitingDesktop()));
        });
        app.MapGet("/api/remote/sessions/public", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { sessions = Array.Empty<PublicSessionView>() });
        });
        app.MapGet("/api/public/health", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { instance_id = info.InstanceId });
        });
        return app;
    }

}
