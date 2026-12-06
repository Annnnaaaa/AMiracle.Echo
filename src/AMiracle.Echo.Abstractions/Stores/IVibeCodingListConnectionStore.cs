namespace AMiracle.Echo.Abstractions.Stores;

public interface IVibeCodingListConnectionStore
{
    Task<VibeCodingListSettings?> GetAsync(CancellationToken ct);

    /// <summary>Stores a change only if the settings still have the expected revision.</summary>
    Task<bool> TrySaveAsync(string? expectedRevision, VibeCodingListSettings settings, CancellationToken ct);
}

public sealed record VibeCodingListSettings(
    string Revision,
    IReadOnlyDictionary<long, VibeCodingListAccount> Accounts,
    IReadOnlyDictionary<Guid, VibeCodingListProjectBinding> ProjectLinks);

public sealed record VibeCodingListAccount(string Username, string ProtectedApiKey);
public sealed record VibeCodingListProjectBinding(long AccountId, long ProjectId);
