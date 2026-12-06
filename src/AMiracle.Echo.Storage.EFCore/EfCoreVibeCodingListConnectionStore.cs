using System.Text.Json;
using AMiracle.Echo.Abstractions.Stores;
using Microsoft.EntityFrameworkCore;

namespace AMiracle.Echo.Storage.EFCore;

internal sealed class EfCoreVibeCodingListConnectionStore(EchoDbContext db) : IVibeCodingListConnectionStore
{
    private const int ConnectionId = 1;
    private DbSet<VibeCodingListConnectionEntity> Connections => db.Set<VibeCodingListConnectionEntity>();

    public async Task<VibeCodingListSettings?> GetAsync(CancellationToken ct)
    {
        var entity = await Connections.AsNoTracking().SingleOrDefaultAsync(row => row.Id == ConnectionId, ct);
        if (entity is null) return null;
        if (entity.SettingsJson is { } json)
            return JsonSerializer.Deserialize<VibeCodingListSettings>(json)! with { Revision = entity.Revision };

        // An older Echo database stores its only account and project IDs in separate columns.
        var legacyLinks = JsonSerializer.Deserialize<Dictionary<Guid, long>>(entity.ProjectLinksJson)!;
        return new(entity.Revision,
            new Dictionary<long, VibeCodingListAccount> { [entity.AccountId] = new(entity.Username, entity.ProtectedApiKey) },
            legacyLinks.ToDictionary(link => link.Key, link => new VibeCodingListProjectBinding(entity.AccountId, link.Value)));
    }

    public async Task<bool> TrySaveAsync(string? expectedRevision, VibeCodingListSettings settings, CancellationToken ct)
    {
        var entity = await Connections.SingleOrDefaultAsync(row => row.Id == ConnectionId, ct);
        if (entity?.Revision != expectedRevision) return false;

        if (entity is null)
        {
            entity = new() { Id = ConnectionId };
            Connections.Add(entity);
        }
        entity.Revision = settings.Revision;
        entity.SettingsJson = JsonSerializer.Serialize(settings);
        entity.AccountId = 0;
        entity.Username = "";
        entity.ProtectedApiKey = "";
        entity.ProjectLinksJson = "{}";

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        catch (DbUpdateException) when (expectedRevision is null)
        {
            // Two requests may both see an empty table before the first connection is added.
            if (await Connections.AsNoTracking().AnyAsync(row => row.Id == ConnectionId, ct)) return false;
            throw;
        }
    }
}

internal sealed class VibeCodingListConnectionEntity
{
    public int Id { get; set; }
    public string Revision { get; set; } = "";
    public long AccountId { get; set; }
    public string Username { get; set; } = "";
    public string ProtectedApiKey { get; set; } = "";
    public string ProjectLinksJson { get; set; } = "{}";
    public string? SettingsJson { get; set; }
}
