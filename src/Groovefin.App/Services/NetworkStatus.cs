using System.Runtime.InteropServices;
using Groovefin.Core.Services;
using Windows.Networking.Connectivity;

namespace Groovefin.App.Services;

/// <summary>
/// <see cref="INetworkStatus"/> from Windows' connection profiles (#327). Local access counts as online: a server
/// on the home network can be reached without the internet. When Windows cannot tell, the PC counts as online
/// and not metered: a failed request then says more.
/// </summary>
/// <remarks>
/// The profiles are read on a thread-pool thread, at start and whenever Windows reports a change, and the
/// properties return the last reading. Read on the UI thread, they are a cross-apartment call whose wait can
/// take a message posted to the window off the queue without dispatching it, such as a close request (#483).
/// Until the first reading the PC counts as online and not metered.
/// </remarks>
internal sealed class NetworkStatus : INetworkStatus, IDisposable
{
    private volatile Reading _reading = new(IsOnline: true, IsMetered: false);

    public NetworkStatus()
    {
        NetworkInformation.NetworkStatusChanged += OnNetworkStatusChanged;
        _ = Task.Run(Refresh);
    }

    public event EventHandler? Changed;

    public bool IsOnline => _reading.IsOnline;

    public bool IsMetered => _reading.IsMetered;

    public void Dispose() => NetworkInformation.NetworkStatusChanged -= OnNetworkStatusChanged;

    // Raised on a thread-pool thread.
    private void OnNetworkStatusChanged(object sender) => Refresh();

    private void Refresh()
    {
        _reading = new Reading(ReadOnline(), ReadMetered());
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool ReadOnline()
    {
        try
        {
            return NetworkInformation.GetInternetConnectionProfile() is { } profile
                ? profile.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None
                : NetworkInformation.GetConnectionProfiles().Any(p => p.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool ReadMetered()
    {
        try
        {
            return NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost() is { } cost
                && (cost.NetworkCostType is NetworkCostType.Fixed or NetworkCostType.Variable || cost.Roaming || cost.OverDataLimit);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed record Reading(bool IsOnline, bool IsMetered);
}
