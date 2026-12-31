using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RK84Lighting.Core.Updates;

public interface INetworkConnectivityChecker : IDisposable
{
    bool IsInternetAvailable();
    event Action? NetworkRestored;
}

/// <summary>
/// Fast, zero-socket pre-flight connectivity check using Windows WinInet state and active
/// non-loopback network adapters with a default gateway, so offline checks skip silently without errors.
/// </summary>
public sealed class WindowsNetworkConnectivityChecker : INetworkConnectivityChecker
{
    private const uint INTERNET_CONNECTION_OFFLINE = 0x20;

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetGetConnectedState(out uint lpdwFlags, uint dwReserved);

    private bool _disposed;

    public event Action? NetworkRestored;

    public WindowsNetworkConnectivityChecker()
    {
        try
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        catch { }
    }

    public bool IsInternetAvailable()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
                return false;

            if (InternetGetConnectedState(out var flags, 0))
            {
                if ((flags & INTERNET_CONNECTION_OFFLINE) != 0)
                    return false;
            }
            else
            {
                return false;
            }

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var ipProps = nic.GetIPProperties();
                if (ipProps.GatewayAddresses.Count == 0)
                    continue;

                foreach (var uni in ipProps.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
                        !uni.Address.IsIPv6LinkLocal)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch
        {
            // Conservative fallback: never throw during offline detection
            try { return NetworkInterface.GetIsNetworkAvailable(); }
            catch { return false; }
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!_disposed && e.IsAvailable && IsInternetAvailable())
            NetworkRestored?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
        catch { }
    }
}
