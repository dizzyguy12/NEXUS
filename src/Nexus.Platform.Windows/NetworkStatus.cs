namespace Nexus.Platform.Windows;

using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;

/// <summary>Reports whether remote providers can be expected to work.</summary>
public interface INetworkStatus : IDisposable
{
    /// <summary>True when the machine appears to have a usable network connection.</summary>
    bool IsOnline { get; }

    /// <summary>Raised when connectivity changes.</summary>
    event EventHandler<bool>? ConnectivityChanged;
}

/// <summary>
/// Tracks connectivity from the OS network stack. This is a cheap local check, not a
/// reachability probe: NEXUS never pings an external host to decide whether it is online,
/// because doing so would leak activity and still not prove a given API is reachable.
/// A provider that fails despite this saying "online" reports its own failure.
/// </summary>
public sealed class NetworkStatus : INetworkStatus
{
    private readonly ILogger<NetworkStatus> _logger;
    private bool _isOnline;
    private bool _disposed;

    /// <summary>Creates the monitor and subscribes to network change notifications.</summary>
    public NetworkStatus(ILogger<NetworkStatus> logger)
    {
        _logger = logger;
        _isOnline = Probe();
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
    }

    /// <inheritdoc />
    public bool IsOnline => _isOnline;

    /// <inheritdoc />
    public event EventHandler<bool>? ConnectivityChanged;

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Refresh();

    private void OnAddressChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        var online = Probe();
        if (online == _isOnline)
        {
            return;
        }

        _isOnline = online;
        _logger.LogInformation("Network connectivity changed: {State}.", online ? "online" : "offline");
        ConnectivityChanged?.Invoke(this, online);
    }

    private bool Probe()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                return false;
            }

            // GetIsNetworkAvailable reports true for virtual adapters and host-only
            // networks, so require an operational, non-loopback, non-tunnel interface.
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
                nic.OperationalStatus == OperationalStatus.Up
                && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && nic.NetworkInterfaceType != NetworkInterfaceType.Tunnel);
        }
        catch (NetworkInformationException ex)
        {
            _logger.LogDebug(ex, "Network probe failed; assuming offline.");
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
    }
}
