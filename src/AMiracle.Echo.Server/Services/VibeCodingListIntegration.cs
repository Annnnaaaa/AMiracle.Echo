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

    public async Task<IReadOnlyList<VclAccountSummary>> ListAccountsAsync(CancellationToken ct)
    {
        var settings = await Store.GetAsync(ct);
        return settings?.Accounts.Select(account => new VclAccountSummary(account.Key, account.Value.Username))
            .OrderBy(account => account.Username, StringComparer.OrdinalIgnoreCase).ThenBy(account => account.AccountId)
            .ToArray() ?? [];
    }

    public async Task<VclMatchResult> ConnectAsync(string? apiKey, CancellationToken ct)
    {
        var key = apiKey?.Trim();
        if (key is not { Length: > 7 and <= 512 } || !key.StartsWith("vcl_sk_", StringComparison.Ordinal)
            || key.Any(c => c is < '!' or > '~'))
            throw new VibeCodingListException(400, "Enter a VibeCodingList account API key (vcl_sk_…).");

        var current = await Store.GetAsync(ct);
        var account = await client.VerifyKeyAsync(key, ct);
        var remoteProjects = await client.ListProjectsAsync(key, ct);
        var accounts = current is null ? new Dictionary<long, VibeCodingListAccount>() : new(current.Accounts);
        accounts[account.UserId] = new(account.Username, _protector.Protect(key));
        var updated = new VibeCodingListSettings(NewRevision(), accounts,
            current?.ProjectLinks ?? new Dictionary<Guid, VibeCodingListProjectBinding>());
        return await MatchAndSaveAsync(current?.Revision, updated, account.UserId, remoteProjects, ct);
    }

    public async Task DisconnectAsync(long? accountId, CancellationToken ct)
    {
        var current = await Store.GetAsync(ct);
        if (current is null || current.Accounts.Count == 0) return;
        if (accountId.HasValue && !current.Accounts.ContainsKey(accountId.Value)) return;
        var (id, _) = SelectAccount(current, accountId);
        var accounts = new Dictionary<long, VibeCodingListAccount>(current.Accounts);
        accounts.Remove(id);
        var links = current.ProjectLinks.Where(link => link.Value.AccountId != id).ToDictionary();
        await SaveAsync(current.Revision, new(NewRevision(), accounts, links), ct);
    }

    public async Task<VclMatchResult> MatchAsync(long? accountId, CancellationToken ct)
    {
        var current = await Store.GetAsync(ct);
        var (id, account) = SelectAccount(current, accountId);
        var remoteProjects = await client.ListProjectsAsync(_protector.Unprotect(account.ProtectedApiKey), ct);
        return await MatchAndSaveAsync(current!.Revision, current with { Revision = NewRevision() }, id, remoteProjects, ct);
    }

    public async Task<IReadOnlyList<VclProject>> ListProjectsAsync(long? accountId, CancellationToken ct)
    {
        var (_, account) = SelectAccount(await Store.GetAsync(ct), accountId);
        return await client.ListProjectsAsync(_protector.Unprotect(account.ProtectedApiKey), ct);
    }

    public async Task<VclProjectLink> SetLinkAsync(Guid id, long? projectId, long? accountId, CancellationToken ct)
    {
        var current = await Store.GetAsync(ct);
        var localProjects = await feedbackStore.ListProjectsAsync(ct);
        if (!localProjects.Any(p => p.Id == id)) throw ProjectNotFound();
        var links = CurrentLinks(current, localProjects);

        if (projectId is { } remoteId)
        {
            if (remoteId <= 0) throw new VibeCodingListException(400, "Choose a valid VibeCodingList project.");
            var (selectedId, account) = SelectAccount(current, accountId);
            if (links.Any(link => link.Key != id && link.Value.ProjectId == remoteId))
                throw new VibeCodingListException(409, "That VibeCodingList project is already linked to another Echo project.");
            var ownedProjects = await client.ListProjectsAsync(_protector.Unprotect(account.ProtectedApiKey), ct);
            if (!ownedProjects.Any(p => p.Id == remoteId))
                throw new VibeCodingListException(422, "Choose a project owned by the selected VibeCodingList account.");
            links[id] = new(selectedId, remoteId);
        }
        else if (!links.Remove(id))
        {
            return DescribeLink(current, id);
        }

        var updated = current! with { Revision = NewRevision(), ProjectLinks = links };
        await SaveAsync(current!.Revision, updated, ct);
        return DescribeLink(updated, id);
    }

    public async Task<VclProjectLink> GetLinkAsync(Guid id, CancellationToken ct)
    {
        await EnsureProjectExistsAsync(id, ct);
        return DescribeLink(await Store.GetAsync(ct), id);
    }

    public async Task<IReadOnlyList<VclFeedback>> ListFeedbackAsync(Guid id, CancellationToken ct)
    {
        await EnsureProjectExistsAsync(id, ct);
        var settings = await Store.GetAsync(ct);
        if (settings is null || !settings.ProjectLinks.TryGetValue(id, out var link))
            throw new VibeCodingListException(409, "Link this Echo project to a VibeCodingList project first.");
        var (_, account) = SelectAccount(settings, link.AccountId);
        return await client.ListFeedbackAsync(link.ProjectId, _protector.Unprotect(account.ProtectedApiKey), ct);
    }

    private async Task<VclMatchResult> MatchAndSaveAsync(string? revision, VibeCodingListSettings settings,
        long accountId, IReadOnlyList<VclProject> remoteProjects, CancellationToken ct)
    {
        var localProjects = await feedbackStore.ListProjectsAsync(ct);
        var links = CurrentLinks(settings, localProjects);
        var reserved = links.Values.Select(link => link.ProjectId).ToHashSet();
        var candidates = localProjects.Where(p => !links.ContainsKey(p.Id))
            .Select(p => (LocalId: p.Id, RemoteId: FindMatch(p, remoteProjects)))
            .Where(p => p.RemoteId.HasValue && !reserved.Contains(p.RemoteId.Value))
            .GroupBy(p => p.RemoteId!.Value);

        var matched = 0;
        foreach (var group in candidates)
        {
            if (group.Count() != 1) continue;
            links.Add(group.Single().LocalId, new(accountId, group.Key));
            matched++;
        }

        await SaveAsync(revision, settings with { ProjectLinks = links }, ct);
        return new(accountId, settings.Accounts[accountId].Username, matched, localProjects.Count - links.Count);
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

    private static Dictionary<Guid, VibeCodingListProjectBinding> CurrentLinks(VibeCodingListSettings? settings,
        IReadOnlyList<Project> localProjects)
    {
        if (settings is null) return [];
        var localIds = localProjects.Select(project => project.Id).ToHashSet();
        return settings.ProjectLinks.Where(link => localIds.Contains(link.Key)).ToDictionary();
    }

    private static VclProjectLink DescribeLink(VibeCodingListSettings? settings, Guid id)
    {
        if (settings is null || settings.Accounts.Count == 0) return new(false, null, null, null);
        if (settings.ProjectLinks.TryGetValue(id, out var link) && settings.Accounts.TryGetValue(link.AccountId, out var account))
            return new(true, link.ProjectId, link.AccountId, account.Username);
        return new(true, null, null, null);
    }

    private static (long AccountId, VibeCodingListAccount Account) SelectAccount(VibeCodingListSettings? settings, long? accountId)
    {
        if (settings is null || settings.Accounts.Count == 0)
            throw new VibeCodingListException(409, "Connect a VibeCodingList account first.");
        if (accountId is { } id)
        {
            if (settings.Accounts.TryGetValue(id, out var account)) return (id, account);
            throw new VibeCodingListException(404, "This VibeCodingList account is no longer connected.");
        }
        if (settings.Accounts.Count != 1) throw new VibeCodingListException(400, "Choose a VibeCodingList account.");
        var onlyAccount = settings.Accounts.Single();
        return (onlyAccount.Key, onlyAccount.Value);
    }

    private async Task EnsureProjectExistsAsync(Guid id, CancellationToken ct)
    {
        if (await feedbackStore.GetProjectAsync(id, ct) is null) throw ProjectNotFound();
    }

    private async Task SaveAsync(string? revision, VibeCodingListSettings settings, CancellationToken ct)
    {
        if (!await Store.TrySaveAsync(revision, settings, ct))
            throw new VibeCodingListException(409, "VibeCodingList settings changed during this request. Refresh and try again.");
    }

    private static VibeCodingListException ProjectNotFound() => new(404, "Echo project not found.");
    private static string NewRevision() => Guid.NewGuid().ToString("N");
}

internal sealed record VclMatchResult(long AccountId, string Username, int Matched, int Unlinked);
internal sealed record VclProjectLink(bool Connected, long? ProjectId, long? AccountId, string? Username);
internal sealed record VclAccountSummary(long AccountId, string Username);
