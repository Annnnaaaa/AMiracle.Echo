using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AMiracle.Echo.Server.Services;

internal sealed class VibeCodingListClient(HttpClient http)
{
    public async Task<VclOperator> VerifyKeyAsync(string key, CancellationToken ct)
    {
        var identity = await GetAsync<VclIdentity>("me", key, ct);
        if (identity.Operator is not { UserId: > 0 } account || string.IsNullOrWhiteSpace(account.Username)
            || identity.Key?.Scopes is not { } scopes)
            throw InvalidResponse();
        if (!scopes.Contains("projects:read") || !scopes.Contains("feedback:read"))
            throw new VibeCodingListException(422, "The VibeCodingList key needs projects:read and feedback:read.");
        return account;
    }

    public async Task<IReadOnlyList<VclProject>> ListProjectsAsync(string key, CancellationToken ct)
    {
        const int limit = 50;
        var projects = new Dictionary<long, VclProject>();
        for (var offset = 0; ; offset += limit)
        {
            var page = await GetAsync<VclProjectPage>($"me/projects?limit={limit}&offset={offset}", key, ct);
            if (page.Projects is not { } items || items.Any(p => p is null || p.Id <= 0 || string.IsNullOrWhiteSpace(p.Name)))
                throw InvalidResponse();

            var previousCount = projects.Count;
            foreach (var project in items) projects[project.Id] = project;
            if (items.Length < limit) return projects.Values.ToArray();
            if (projects.Count == previousCount) throw InvalidResponse();
        }
    }

    public async Task<IReadOnlyList<VclFeedback>> ListFeedbackAsync(long projectId, string key, CancellationToken ct)
    {
        var page = await GetAsync<VclFeedbackPage>($"projects/{projectId}/feedback", key, ct);
        if (page.Feedback is not { } items || items.Any(f => f is null || f.Id <= 0 || f.Content is null))
            throw InvalidResponse();
        return items;
    }

    private async Task<T> GetAsync<T>(string path, string key, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => new VibeCodingListException(422, "VibeCodingList rejected the key. Check whether it has expired or been revoked."),
                    HttpStatusCode.Forbidden => new VibeCodingListException(422, "VibeCodingList denied access. Check the key scopes and account API access."),
                    HttpStatusCode.NotFound => new VibeCodingListException(422, "VibeCodingList could not find this resource for the connected account."),
                    HttpStatusCode.TooManyRequests => new VibeCodingListException(429, "VibeCodingList's request limit was reached. Try again later."),
                    _ => new VibeCodingListException(502, "VibeCodingList could not complete the request."),
                };
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct) ?? throw InvalidResponse();
        }
        catch (JsonException) { throw InvalidResponse(); }
        catch (HttpRequestException) { throw new VibeCodingListException(502, "Could not reach VibeCodingList. Try again later."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new VibeCodingListException(504, "VibeCodingList did not respond in time. Try again later.");
        }
    }

    private static VibeCodingListException InvalidResponse() => new(502, "VibeCodingList returned an unexpected response.");

    private sealed record VclIdentity(VclOperator? Operator, VclKey? Key);
    private sealed record VclKey(string[]? Scopes);
    private sealed record VclProjectPage(VclProject[]? Projects);
    private sealed record VclFeedbackPage(VclFeedback[]? Feedback);
}

internal sealed record VclOperator(long UserId, string Username);
internal sealed record VclProject(long Id, string Name, string? Url);
internal sealed record VclFeedback(long Id, long? ParentId, string Content, string? Type, string[]? FocusAreas,
    string[]? ImageUrls, DateTimeOffset? CreatedAt, string? Status, string? AuthorUsername);

internal sealed class VibeCodingListException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
