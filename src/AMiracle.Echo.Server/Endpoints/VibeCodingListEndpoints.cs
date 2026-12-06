using System.Security.Cryptography;
using System.Text.Json.Serialization;
using AMiracle.Echo.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AMiracle.Echo.Server.Endpoints;

internal static class VibeCodingListEndpoints
{
    public static void MapVibeCodingList(this RouteGroupBuilder admin)
    {
        var group = admin.MapGroup("/vcl").AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (VibeCodingListException ex) { return Results.Problem(title: ex.Message, statusCode: ex.StatusCode); }
            catch (CryptographicException)
            {
                return Results.Problem(title: "The server could not read the saved VibeCodingList key. Save the key again to restore access.", statusCode: 409);
            }
        });

        group.MapGet("/", async (VibeCodingListIntegration integration, CancellationToken ct) =>
        {
            var connection = await integration.GetConnectionAsync(ct);
            return Results.Ok(new { connected = connection is not null, username = connection?.Username });
        });
        group.MapPut("/", async (VclConnectRequest request, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.ConnectAsync(request.ApiKey, ct)));
        group.MapDelete("/", async (VibeCodingListIntegration integration, CancellationToken ct) =>
        {
            await integration.DisconnectAsync(ct);
            return Results.NoContent();
        });

        group.MapPost("/match-projects", async (VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.MatchAsync(ct)));
        group.MapGet("/projects", async (VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.ListProjectsAsync(ct)));
        group.MapGet("/projects/{id:guid}", async (Guid id, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.GetLinkAsync(id, ct)));
        group.MapPut("/projects/{id:guid}", async (Guid id, VclLinkRequest request, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(new { projectId = await integration.SetLinkAsync(id, request.ProjectId, ct) }));
        group.MapGet("/projects/{id:guid}/feedback", async (Guid id, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(new { feedback = await integration.ListFeedbackAsync(id, ct) }));
    }

    internal sealed record VclConnectRequest(string? ApiKey);
    internal sealed record VclLinkRequest([property: JsonRequired] long? ProjectId);
}
