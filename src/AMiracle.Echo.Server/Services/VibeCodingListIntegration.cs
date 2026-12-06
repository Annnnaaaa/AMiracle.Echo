using AMiracle.Echo.Abstractions.Models;
using AMiracle.Echo.Abstractions.Stores;
using Microsoft.AspNetCore.DataProtection;

namespace AMiracle.Echo.Server.Services;

internal sealed class VibeCodingListIntegration(
    IFeedbackStore feedbackStore, VibeCodingListClient client, IDataProtectionProvider protection,
    IVibeCodingListConnectionStore? connectionStore = null)
{
    private readonly IDataProtector _protector = protection.CreateProtector("AMiracle.Echo.VibeCodingList.ApiKey.v1");

    private IVibeCodingListConnectionStore Store => connectionStore
        ?? throw new VibeCodingListException(501, "VibeCodingList connection storage is unavailable on this server.");

    public Task<VibeCodingListConnection?> GetConnectionAsync(CancellationToken ct) => Store.GetAsync(ct);

    public async Task<VclMatchResult> ConnectAsync(string? apiKey, CancellationToken ct)
    {
        var key = apiKey?.Trim();
        if (key is not { Length: > 7 and <= 512 } || !key.StartsWith("vcl_sk_", StringComparison.Ordinal)
            || key.Any(c => c is < '!' or > '~'))
            throw new VibeCodingListException(400, "Enter a VibeCodingList account API key (vcl_sk_…).");

        var current = await GetConnectionAsync(ct);
        var account = await client.VerifyKeyAsync(key, ct);
        if (current is not null && current.AccountId != account.UserId)
            throw new VibeCodingListException(409, "Disconnect the current VibeCodingList account before connecting a different account.");

        var remoteProjects = await client.ListProjectsAsync(key, ct);
        var connection = new VibeCodingListConnection(NewRevision(), account.UserId, account.Username,
            _protector.Protect(key), current?.ProjectLinks ?? new Dictionary<Guid, long>());
        return await MatchAndSaveAsync(current?.Revision, connection, remoteProjects, ct);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        var current = await GetConnectionAsync(ct);
        if (current is not null) await SaveAsync(current.Revision, null, ct);
    }

    public async Task<VclMatchResult> MatchAsync(CancellationToken ct)
    {
        var connection = await RequireConnectionAsync(ct);
        var remoteProjects = await client.ListProjectsAsync(_protector.Unprotect(connection.ProtectedApiKey), ct);
        return await MatchAndSaveAsync(connection.Revision, connection with { Revision = NewRevision() }, remoteProjects, ct);
    }

    public async Task<IReadOnlyList<VclProject>> ListProjectsAsync(CancellationToken ct)
    {
        var connection = await RequireConnectionAsync(ct);
        return await client.ListProjectsAsync(_protector.Unprotect(connection.ProtectedApiKey), ct);
    }

    public async Task<long?> SetLinkAsync(Guid id, long? projectId, CancellationToken ct)
    {
        var connection = await RequireConnectionAsync(ct);
        var localProjects = await feedbackStore.ListProjectsAsync(ct);
        if (!localProjects.Any(p => p.Id == id)) throw ProjectNotFound();
        var links = CurrentLinks(connection, localProjects);

        if (projectId is { } remoteId)
        {
            if (remoteId <= 0) throw new VibeCodingListException(400, "Choose a valid VibeCodingList project.");
            if (links.Any(link => link.Key != id && link.Value == remoteId))
                throw new VibeCodingListException(409, "That VibeCodingList project is already linked to another Echo project.");
            var ownedProjects = await client.ListProjectsAsync(_protector.Unprotect(connection.ProtectedApiKey), ct);
            if (!ownedProjects.Any(p => p.Id == remoteId))
                throw new VibeCodingListException(422, "Choose a project owned by the connected VibeCodingList account.");
            links[id] = remoteId;
        }
        else
        {
            links.Remove(id);
        }

        await SaveAsync(connection.Revision, connection with { Revision = NewRevision(), ProjectLinks = links }, ct);
        return projectId;
    }

    public async Task<VclProjectLink> GetLinkAsync(Guid id, CancellationToken ct)
    {
        await EnsureProjectExistsAsync(id, ct);
        var connection = await GetConnectionAsync(ct);
        return new(connection is not null,
            connection is not null && connection.ProjectLinks.TryGetValue(id, out var linkedId) ? linkedId : null);
    }

    public async Task<IReadOnlyList<VclFeedback>> ListFeedbackAsync(Guid id, CancellationToken ct)
    {
        await EnsureProjectExistsAsync(id, ct);
        var connection = await RequireConnectionAsync(ct);
        if (!connection.ProjectLinks.TryGetValue(id, out var projectId))
            throw new VibeCodingListException(409, "Link this Echo project to a VibeCodingList project first.");
        return await client.ListFeedbackAsync(projectId, _protector.Unprotect(connection.ProtectedApiKey), ct);
    }

    private async Task<VclMatchResult> MatchAndSaveAsync(string? revision, VibeCodingListConnection connection,
        IReadOnlyList<VclProject> remoteProjects, CancellationToken ct)
    {
        var localProjects = await feedbackStore.ListProjectsAsync(ct);
        var links = CurrentLinks(connection, localProjects);
        var reserved = links.Values.ToHashSet();
        var candidates = localProjects.Where(p => !links.ContainsKey(p.Id))
            .Select(p => (LocalId: p.Id, RemoteId: FindMatch(p, remoteProjects)))
            .Where(p => p.RemoteId.HasValue && !reserved.Contains(p.RemoteId.Value))
            .GroupBy(p => p.RemoteId!.Value);

        var matched = 0;
        foreach (var group in candidates)
        {
            if (group.Count() != 1) continue;
            links.Add(group.Single().LocalId, group.Key);
            matched++;
        }

        await SaveAsync(revision, connection with { ProjectLinks = links }, ct);
        return new(connection.Username, matched, localProjects.Count - links.Count);
    }

    private static long? FindMatch(Project local, IReadOnlyList<VclProject> remoteProjects)
    {
        var origins = local.AllowedOrigins.Select(WebsiteOrigin).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var websiteMatches = remoteProjects.Where(p => WebsiteOrigin(p.Url) is { } origin && origins.Contains(origin)).ToArray();
        if (websiteMatches.Length == 1) return websiteMatches[0].Id;

        var nameMatches = (websiteMatches.Length > 1 ? websiteMatches : remoteProjects)
            .Where(p => string.Equals(p.Name.Trim(), local.Name.Trim(), StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return nameMatches.Length == 1 ? nameMatches[0].Id : null;
    }

    private static string? WebsiteOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme is "https" or "http") && !uri.Host.Contains('*')
            ? $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}"
            : null;

    private static Dictionary<Guid, long> CurrentLinks(VibeCodingListConnection connection, IReadOnlyList<Project> localProjects) =>
        localProjects.Where(p => connection.ProjectLinks.ContainsKey(p.Id)).ToDictionary(p => p.Id, p => connection.ProjectLinks[p.Id]);

    private async Task EnsureProjectExistsAsync(Guid id, CancellationToken ct)
    {
        if (await feedbackStore.GetProjectAsync(id, ct) is null) throw ProjectNotFound();
    }

    private async Task<VibeCodingListConnection> RequireConnectionAsync(CancellationToken ct) =>
        await GetConnectionAsync(ct) ?? throw new VibeCodingListException(409, "Connect a VibeCodingList account first.");

    private async Task SaveAsync(string? revision, VibeCodingListConnection? connection, CancellationToken ct)
    {
        if (!await Store.TrySaveAsync(revision, connection, ct))
            throw new VibeCodingListException(409, "VibeCodingList settings changed during this request. Refresh and try again.");
    }

    private static VibeCodingListException ProjectNotFound() => new(404, "Echo project not found.");
    private static string NewRevision() => Guid.NewGuid().ToString("N");
}

internal sealed record VclMatchResult(string Username, int Matched, int Unlinked);
internal sealed record VclProjectLink(bool Connected, long? ProjectId);
