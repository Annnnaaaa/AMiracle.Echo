using System.Text.Json;
using AMiracle.Echo.Abstractions.Stores;
using Microsoft.EntityFrameworkCore;

namespace AMiracle.Echo.Storage.EFCore;

internal sealed class EfCoreVibeCodingListConnectionStore(EchoDbContext db) : IVibeCodingListConnectionStore
{
    private const int ConnectionId = 1;
    private DbSet<VibeCodingListConnectionEntity> Connections => db.Set<VibeCodingListConnectionEntity>();

    public async Task<VibeCodingListConnection?> GetAsync(CancellationToken ct)
    {
        var entity = await Connections.AsNoTracking().SingleOrDefaultAsync(row => row.Id == ConnectionId, ct);
        return entity is null ? null : new(entity.Revision, entity.AccountId, entity.Username, entity.ProtectedApiKey,
            JsonSerializer.Deserialize<Dictionary<Guid, long>>(entity.ProjectLinksJson)!);
    }

    public async Task<bool> TrySaveAsync(string? expectedRevision, VibeCodingListConnection? connection, CancellationToken ct)
    {
        var entity = await Connections.SingleOrDefaultAsync(row => row.Id == ConnectionId, ct);
        if (entity?.Revision != expectedRevision) return false;

        if (connection is null)
        {
            if (entity is null) return true;
            Connections.Remove(entity);
        }
        else
        {
            if (entity is null)
            {
                entity = new() { Id = ConnectionId };
                Connections.Add(entity);
            }
            entity.Revision = connection.Revision;
            entity.AccountId = connection.AccountId;
            entity.Username = connection.Username;
            entity.ProtectedApiKey = connection.ProtectedApiKey;
            entity.ProjectLinksJson = JsonSerializer.Serialize(connection.ProjectLinks);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        catch (DbUpdateException) when (expectedRevision is null && connection is not null)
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
}
