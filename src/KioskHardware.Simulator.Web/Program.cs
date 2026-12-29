using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace KioskHardware.Simulator.Web
{
    public partial class Program
    {
        public static void Main(string[] args)
        {
            var app = BuildWebApplication(args);
            app.Run();
        }

        public static WebApplication BuildWebApplication(
            string[] args,
            Action<WebApplicationBuilder>? configure = null)
        {
            var baseWwwRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            var builder = Directory.Exists(baseWwwRoot)
                ? WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    Args = args,
                    ContentRootPath = AppContext.BaseDirectory,
                    WebRootPath = baseWwwRoot
                })
                : WebApplication.CreateBuilder(args);

            var hasUrlsArg = args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase));
            var hasUrlsEnv = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"));
            if (configure == null && !hasUrlsArg && !hasUrlsEnv)
            {
                builder.WebHost.UseUrls("http://127.0.0.1:5055");
            }

            builder.Services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });

            builder.Services.AddSingleton<KioskDashboardHost>();
            configure?.Invoke(builder);

            var app = builder.Build();
            app.UseDefaultFiles();
            app.UseStaticFiles();

            app.MapGet("/api/state", async (KioskDashboardHost host, CancellationToken ct) =>
            {
                var snapshot = await host.GetStateAsync(ct).ConfigureAwait(false);
                return Results.Ok(snapshot);
            });

            app.MapPost("/api/reset", async (ResetRequest? request, KioskDashboardHost host, CancellationToken ct) =>
            {
                try
                {
                    var snapshot = await host.ResetAsync(request ?? new ResetRequest(), ct).ConfigureAwait(false);
                    return Results.Ok(snapshot);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            app.MapPost("/api/step", async (KioskDashboardHost host, CancellationToken ct) =>
            {
                var snapshot = await host.StepAsync(ct).ConfigureAwait(false);
                return Results.Ok(snapshot);
            });

            app.MapPost("/api/action/{name}", async (string name, KioskDashboardHost host, CancellationToken ct) =>
            {
                try
                {
                    var response = await host.ExecuteActionAsync(name, ct).ConfigureAwait(false);
                    return Results.Ok(response);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            app.MapPost("/api/fuzz", async (FuzzRequest? request, KioskDashboardHost host, CancellationToken ct) =>
            {
                try
                {
                    var summary = await host.RunFuzzAsync(request ?? new FuzzRequest(), ct).ConfigureAwait(false);
                    return Results.Ok(summary);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            app.MapPost("/api/fuzz/start", (SoakFuzzStartRequest? request, KioskDashboardHost host) =>
            {
                try
                {
                    if (!host.TryStartSoakFuzz(request ?? new SoakFuzzStartRequest(), out var progress, out var conflict))
                    {
                        return Results.Conflict(new { error = conflict, progress });
                    }

                    return Results.Ok(progress);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            app.MapPost("/api/fuzz/stop", async (KioskDashboardHost host) =>
            {
                var progress = await host.StopSoakFuzzAsync().ConfigureAwait(false);
                return Results.Ok(progress);
            });

            app.MapGet("/api/fuzz/status", (KioskDashboardHost host) => Results.Ok(host.GetSoakFuzzStatus()));

            app.MapPost("/api/chaos/start", (ChaosStartRequest? request, KioskDashboardHost host) =>
            {
                try
                {
                    if (!host.TryStartChaos(request ?? new ChaosStartRequest(), out var progress, out var conflict))
                    {
                        return Results.Conflict(new { error = conflict, progress });
                    }

                    return Results.Ok(progress);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            app.MapPost("/api/chaos/stop", async (KioskDashboardHost host) =>
            {
                var progress = await host.StopChaosAsync().ConfigureAwait(false);
                return Results.Ok(progress);
            });

            app.MapGet("/api/chaos/status", (KioskDashboardHost host) => Results.Ok(host.GetChaosStatus()));

            app.MapPost("/api/scenarios/{id}", async (string id, KioskDashboardHost host, CancellationToken ct) =>
            {
                try
                {
                    var results = await host.RunScenarioAsync(id, ct).ConfigureAwait(false);
                    return Results.Ok(results);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            app.MapGet("/api/scripts", (KioskDashboardHost host) => Results.Ok(host.GetBuiltInScripts()));

            app.MapPost("/api/script/run", async (ScriptRunRequest? request, KioskDashboardHost host, CancellationToken ct) =>
            {
                if (request == null || string.IsNullOrWhiteSpace(request.Script))
                {
                    return Results.BadRequest(new { error = "Script text must not be empty." });
                }

                try
                {
                    var result = await host.RunScriptAsync(request, ct).ConfigureAwait(false);
                    return Results.Ok(result);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            });

            app.MapGet("/api/events", async (HttpContext context, KioskDashboardHost host) =>
            {
                context.Response.Headers["Content-Type"] = "text/event-stream";
                context.Response.Headers["Cache-Control"] = "no-cache";
                context.Response.Headers["Connection"] = "keep-alive";

                var (subId, reader) = host.SubscribeSse();
                try
                {
                    var initial = await host.GetStateAsync(context.RequestAborted).ConfigureAwait(false);
                    await context.Response.WriteAsync(
                        KioskDashboardHost.FormatSseEvent("state", initial),
                        Encoding.UTF8,
                        context.RequestAborted).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);

                    await foreach (var message in reader.ReadAllAsync(context.RequestAborted).ConfigureAwait(false))
                    {
                        await context.Response.WriteAsync(message, Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
                        await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Client disconnected cleanly.
                }
                catch (IOException)
                {
                    // Socket closed by client.
                }
                finally
                {
                    host.UnsubscribeSse(subId);
                }
            });

            return app;
        }
    }
}
