using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using DoushaMediaCenter.Data;
using DoushaMediaCenter.Transcode;

namespace DoushaMediaCenter.Dispatch;

/// <summary>Maps /api/dispatch/v1 onto a <see cref="DispatchService"/>. Shared by the app's server and the tests.</summary>
public static class DispatchApi
{
    public const string Prefix = "/api/dispatch/v1";

    private const string WorkerKey = "dispatch.worker";

    public static void ConfigureServices(IServiceCollection services) =>
        services.ConfigureHttpJsonOptions(o => ProtocolJson.Configure(o.SerializerOptions));

    public static void Map(IEndpointRouteBuilder app, DispatchService service)
    {
        var api = app.MapGroup(Prefix);

        api.MapPost("/workers/register", (RegisterRequest request) =>
            service.Register(request) is { } response ? Results.Ok(response) : Results.Unauthorized());

        // Everything else needs the worker's bearer token.
        var authed = api.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var header = context.HttpContext.Request.Headers.Authorization.ToString();
            var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
            if (service.Authenticate(token) is not { } worker)
                return Results.Unauthorized();
            context.HttpContext.Items[WorkerKey] = worker;
            return await next(context);
        });

        authed.MapPost("/workers/heartbeat", (HttpContext http, HeartbeatRequest request) =>
            Results.Ok(service.Heartbeat(Worker(http), request)));

        authed.MapPost("/jobs/claim", (HttpContext http, ClaimRequest request) =>
            service.Claim(Worker(http), request) is { } job ? Results.Ok(job) : Results.NoContent());

        authed.MapPost("/jobs/{id}/progress", (HttpContext http, string id, ProgressRequest request) =>
            ToResult(service.Progress(Worker(http), id, request)));

        authed.MapPost("/jobs/{id}/complete", (HttpContext http, string id, CompleteRequest request) =>
            ToResult(service.Complete(Worker(http), id, request)));

        authed.MapPost("/jobs/{id}/fail", (HttpContext http, string id, FailRequest request) =>
            ToResult(service.Fail(Worker(http), id, request)));
    }

    private static WorkerRecord Worker(HttpContext http) => (WorkerRecord)http.Items[WorkerKey]!;

    private static IResult ToResult(DispatchResult result) => result switch
    {
        DispatchResult.Ok => Results.Ok(),
        DispatchResult.Conflict => Results.Conflict(),
        _ => Results.BadRequest(),
    };
}
