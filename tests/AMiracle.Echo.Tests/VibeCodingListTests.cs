using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AMiracle.Echo.Abstractions.Models;
using AMiracle.Echo.Abstractions.Stores;
using AMiracle.Echo.Storage.EFCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AMiracle.Echo.Tests;

public sealed class VibeCodingListTests
{
    [Fact]
    public async Task ExistingSqliteDatabaseCanAddConnectionStorageAndKeepProjects()
    {
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        await using var db = new EchoDbContext(new DbContextOptionsBuilder<EchoDbContext>().UseSqlite(sqlite).Options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE echo_vcl_connection");
        var projects = new EfCoreFeedbackStore(db);
        var project = await projects.CreateProjectAsync(new Project { Id = Guid.NewGuid(), Name = "Existing project", PublicKey = "existing-key" });

        await db.EnsureVibeCodingListStorageAsync();
        await db.EnsureVibeCodingListStorageAsync();
        await using var provider = new ServiceCollection().AddEchoEfCoreStorage(options => options.UseSqlite(sqlite)).BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var connections = scope.ServiceProvider.GetRequiredService<IVibeCodingListConnectionStore>();
        var saved = new VibeCodingListConnection("revision", 1, "builder", "protected-value", new Dictionary<Guid, long> { [project.Id] = 1820 });
        Assert.True(await connections.TrySaveAsync(null, saved, default));
        Assert.False(await connections.TrySaveAsync("another-revision", null, default));
        Assert.Equal(1820, (await connections.GetAsync(default))!.ProjectLinks[project.Id]);
        Assert.Equal("Existing project", (await projects.GetProjectAsync(project.Id))!.Name);
    }

    [Fact]
    public async Task AdminConnectsAndMatchesOwnedProjectsThenReadsLinkedFeedback()
    {
        var vcl = new FakeVcl();
        await using var host = await EchoTestHost.StartAsync(vclHandler: vcl);
        var originMatch = await host.CreateProjectAsync("Different title");
        var ambiguous = await host.AdminAsync<Project>(HttpMethod.Post, "/projects", new { name = "Duplicate title" });
        var nameMatch = await host.AdminAsync<Project>(HttpMethod.Post, "/projects", new { name = "project 5" });

        using var unauthenticated = await host.Client.GetAsync($"/api/v1/admin/vcl/projects/{originMatch.Id}/feedback");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Empty(vcl.Paths);

        var connected = await host.AdminAsync<JsonElement>(HttpMethod.Put, "/vcl", new { apiKey = FakeVcl.Key });
        Assert.Equal("builder", connected.GetProperty("username").GetString());
        Assert.Equal(2, connected.GetProperty("matched").GetInt32());
        Assert.Equal(1, connected.GetProperty("unlinked").GetInt32());
        Assert.DoesNotContain(FakeVcl.Key, connected.GetRawText());
        Assert.Contains("/api/v1/me/projects?limit=50&offset=50", vcl.Paths);

        using (var scope = host.Service<IServiceScopeFactory>().CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IVibeCodingListConnectionStore>();
            var saved = (await store.GetAsync(default))!;
            Assert.NotEqual(FakeVcl.Key, saved.ProtectedApiKey);
            Assert.Equal(1820, saved.ProjectLinks[originMatch.Id]);
            Assert.Equal(5, saved.ProjectLinks[nameMatch.Id]);
            Assert.False(saved.ProjectLinks.ContainsKey(ambiguous.Id));
        }

        var feedbackPath = $"/vcl/projects/{originMatch.Id}/feedback";
        var feedback = (await host.AdminAsync<JsonElement>(HttpMethod.Get, feedbackPath)).GetProperty("feedback");
        Assert.Equal(2, feedback.GetArrayLength());
        Assert.Equal("Search is hard to find.", feedback[0].GetProperty("content").GetString());
        Assert.Equal("https://images.example/search.png", feedback[0].GetProperty("imageUrls")[0].GetString());
        Assert.Equal(42, feedback[1].GetProperty("parentId").GetInt64());

        var ambiguousPath = $"/vcl/projects/{ambiguous.Id}";
        using var foreignProject = await host.Client.SendAsync(host.Admin(HttpMethod.Put, ambiguousPath, new { projectId = 70 }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, foreignProject.StatusCode);
        using var duplicateLink = await host.Client.SendAsync(host.Admin(HttpMethod.Put, ambiguousPath, new { projectId = 1820 }));
        Assert.Equal(HttpStatusCode.Conflict, duplicateLink.StatusCode);
        await host.AdminAsync<JsonElement>(HttpMethod.Put, ambiguousPath, new { projectId = 1822 });
        Assert.Equal(1822, (await host.AdminAsync<JsonElement>(HttpMethod.Get, ambiguousPath)).GetProperty("projectId").GetInt64());

        var rematched = await host.AdminAsync<JsonElement>(HttpMethod.Post, "/vcl/match-projects");
        Assert.Equal(0, rematched.GetProperty("matched").GetInt32());
        await host.AdminAsync<JsonElement>(HttpMethod.Put, ambiguousPath, new { projectId = (long?)null });
        Assert.Equal(JsonValueKind.Null, (await host.AdminAsync<JsonElement>(HttpMethod.Get, ambiguousPath)).GetProperty("projectId").ValueKind);

        using var disconnected = await host.Client.SendAsync(host.Admin(HttpMethod.Delete, "/vcl"));
        Assert.Equal(HttpStatusCode.NoContent, disconnected.StatusCode);
        using var readAfterDisconnect = await host.Client.SendAsync(host.Admin(HttpMethod.Get, feedbackPath));
        Assert.Equal(HttpStatusCode.Conflict, readAfterDisconnect.StatusCode);
    }

    [Fact]
    public async Task InvalidOrInsufficientKeyLeavesExistingConnectionIntact()
    {
        var vcl = new FakeVcl();
        await using var host = await EchoTestHost.StartAsync(vclHandler: vcl);
        var project = await host.CreateProjectAsync();
        await host.AdminAsync<JsonElement>(HttpMethod.Put, "/vcl", new { apiKey = FakeVcl.Key });

        foreach (var apiKey in new[] { "vcl_sk_rejected", "vcl_sk_projectsonly" })
        {
            using var rejected = await host.Client.SendAsync(host.Admin(HttpMethod.Put, "/vcl", new { apiKey }));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            Assert.DoesNotContain(apiKey, await rejected.Content.ReadAsStringAsync());
        }

        using var otherAccount = await host.Client.SendAsync(host.Admin(HttpMethod.Put, "/vcl", new { apiKey = "vcl_sk_other" }));
        Assert.Equal(HttpStatusCode.Conflict, otherAccount.StatusCode);
        var link = await host.AdminAsync<JsonElement>(HttpMethod.Get, $"/vcl/projects/{project.Id}");
        Assert.Equal(1820, link.GetProperty("projectId").GetInt64());
    }

    private sealed class FakeVcl : HttpMessageHandler
    {
        public const string Key = "vcl_sk_testkey";
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            Assert.Equal("https://vibecodinglist.com", uri.GetLeftPart(UriPartial.Authority));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var key = request.Headers.Authorization?.Parameter;
            Paths.Add(uri.PathAndQuery);
            var response = uri.PathAndQuery switch
            {
                "/api/v1/me" when key == "vcl_sk_rejected" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                "/api/v1/me" => Json(new
                {
                    @operator = new { userId = key == "vcl_sk_other" ? 2 : 1, username = "builder" },
                    key = new { scopes = key == "vcl_sk_projectsonly" ? new[] { "projects:read" } : new[] { "projects:read", "feedback:read" } },
                }),
                "/api/v1/me/projects?limit=50&offset=0" => Json(new
                {
                    projects = Enumerable.Range(1, 50).Select(id => new { id, name = $"Project {id}", url = $"https://project{id}.example" }),
                }),
                "/api/v1/me/projects?limit=50&offset=50" => Json(new
                {
                    projects = new[]
                    {
                        new { id = 1820, name = "Owned app", url = EchoTestHost.Origin + "/landing" },
                        new { id = 1821, name = "Duplicate title", url = "https://first.example" },
                        new { id = 1822, name = "Duplicate title", url = "https://second.example" },
                    },
                }),
                "/api/v1/projects/1820/feedback" => Json(new
                {
                    feedback = new[]
                    {
                        new { id = 42, parentId = (int?)null, content = "Search is hard to find.", imageUrls = new[] { "https://images.example/search.png" } },
                        new { id = 43, parentId = (int?)42, content = "Thanks!", imageUrls = Array.Empty<string>() },
                    },
                }),
                _ => throw new InvalidOperationException($"Unexpected VCL request: {uri.PathAndQuery}"),
            };
            if (uri.AbsolutePath != "/api/v1/me") Assert.Equal(Key, key);
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
