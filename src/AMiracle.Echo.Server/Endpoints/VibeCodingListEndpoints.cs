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
            var accounts = await integration.ListAccountsAsync(ct);
            return Results.Ok(new { connected = accounts.Count > 0, username = accounts.Count == 1 ? accounts[0].Username : null, accounts });
        });
        group.MapPut("/", async (VclConnectRequest request, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.ConnectAsync(request.ApiKey, ct)));
        group.MapDelete("/", async (long? accountId, VibeCodingListIntegration integration, CancellationToken ct) =>
        {
            await integration.DisconnectAsync(accountId, ct);
            return Results.NoContent();
        });

        group.MapPost("/match-projects", async (long? accountId, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.MatchAsync(accountId, ct)));
        group.MapGet("/projects", async (long? accountId, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.ListProjectsAsync(accountId, ct)));
        group.MapGet("/projects/{id:guid}", async (Guid id, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.GetLinkAsync(id, ct)));
        group.MapPut("/projects/{id:guid}", async (Guid id, VclLinkRequest request, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(await integration.SetLinkAsync(id, request.ProjectId, request.AccountId, ct)));
        group.MapGet("/projects/{id:guid}/feedback", async (Guid id, VibeCodingListIntegration integration, CancellationToken ct) =>
            Results.Ok(new { feedback = await integration.ListFeedbackAsync(id, ct) }));
    }

    internal sealed record VclConnectRequest(string? ApiKey);
    internal sealed record VclLinkRequest([property: JsonRequired] long? ProjectId, long? AccountId);
}
