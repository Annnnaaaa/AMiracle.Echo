using AMiracle.Echo.Abstractions.Models;
using AMiracle.Echo.Abstractions.Stores;
using AMiracle.Echo.Storage.EFCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AMiracle.Echo.Tests;

public sealed class LegacySqliteTests
{
    [Fact]
    public async Task StartupUpgradePreservesFeedbackAndCreatesTriageStorage()
    {
        await using var sqlite = new SqliteConnection("Data Source=:memory:");
        await sqlite.OpenAsync();
        await using var db = new EchoDbContext(new DbContextOptionsBuilder<EchoDbContext>().UseSqlite(sqlite).Options);
        await db.Database.EnsureCreatedAsync();
        var store = new EfCoreFeedbackStore(db);
        var projectId = Guid.NewGuid();
        var feedback = await store.CreateFeedbackAsync(new Feedback { Id = Guid.NewGuid(), ProjectId = projectId, Text = "Existing feedback" });
        await db.Database.ExecuteSqlRawAsync("""
            DROP INDEX IX_feedbacks_AnalysisVersion;
            DROP INDEX IX_feedbacks_Assignee;
            ALTER TABLE feedbacks DROP COLUMN Summary;
            ALTER TABLE feedbacks DROP COLUMN AnalysisVersion;
            ALTER TABLE feedbacks DROP COLUMN AnalyzedAt;
            ALTER TABLE feedbacks DROP COLUMN AnalysisError;
            ALTER TABLE feedbacks DROP COLUMN Assignee;
            DROP TABLE feedback_comments;
            """);

        await db.UpgradeLegacySqliteFeedbackAsync();
        await db.UpgradeLegacySqliteFeedbackAsync();

        var page = await store.ListFeedbacksAsync(new FeedbackQuery(projectId));
        var restored = Assert.Single(page.Items);
        Assert.Equal(feedback.Id, restored.Id);
        Assert.Equal("Existing feedback", restored.Text);
        Assert.Equal(0, restored.AnalysisVersion);
        await store.AddCommentAsync(new FeedbackComment { FeedbackId = feedback.Id, Author = "Tester", Body = "New comment" });
        Assert.Equal("New comment", Assert.Single(await store.ListCommentsAsync(feedback.Id)).Body);
    }
}
