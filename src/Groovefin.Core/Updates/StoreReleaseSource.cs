namespace Groovefin.Core.Updates;

/// <summary>
/// <see cref="IReleaseSource"/> for a copy from the Microsoft Store (#67). The Store updates the app itself, so
/// there is never a GitHub release to point to, and nothing asks GitHub.
/// </summary>
public sealed class StoreReleaseSource : IReleaseSource
{
    public bool IsSupported => false;

    public Task<ReleaseInfo?> GetLatestAsync(CancellationToken cancellationToken) => Task.FromResult<ReleaseInfo?>(null);
}
