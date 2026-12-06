namespace AMiracle.Echo.Abstractions.Stores;

public interface IVibeCodingListConnectionStore
{
    Task<VibeCodingListConnection?> GetAsync(CancellationToken ct);

    /// <summary>Stores a change only if the connection still has the expected revision.</summary>
    Task<bool> TrySaveAsync(string? expectedRevision, VibeCodingListConnection? connection, CancellationToken ct);
}

public sealed record VibeCodingListConnection(
    string Revision, long AccountId, string Username, string ProtectedApiKey,
    IReadOnlyDictionary<Guid, long> ProjectLinks);
