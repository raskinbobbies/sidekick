using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Sidekick.Bridge;

internal enum FirewallDiagnosticState
{
    Ready,
    NetworkProfilePublic,
    FirewallRuleMissing,
    BlockRulePresent,
    PortUnavailable
}

internal sealed record BridgeDiagnostic(
    FirewallDiagnosticState State,
    string Summary,
    string? LanAddress,
    int Port);

// Handles Windows Defender Firewall diagnostics, one-time elevated Private/LocalSubnet TCP rule
// creation, and native Windows mDNS (DnsServiceRegister via dnsapi.dll) so Sidekick.exe itself
// runs unelevated and never opens a UDP 5353 socket.
internal static class BridgeFirewall
{
    public const int DefaultPort = 43847;
    public const int MinPort = 1024;
    public const int MaxPort = 49151;
    public const string RuleName = "Sidekick LAN Bridge";

    public static IPAddress? FindPrimaryLanIPv4()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = ni.GetIPProperties();
                if (props.GatewayAddresses.Count == 0) continue;
                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && BridgeAuth.IsAllowedLanPeer(ua.Address))
                        return ua.Address;
                }
            }
        }
        catch { }
        return null;
    }

    public static BridgeDiagnostic Inspect(int port, string? exePath = null)
    {
        var lan = FindPrimaryLanIPv4()?.ToString();
        if (port is < MinPort or > MaxPort)
            return new(FirewallDiagnosticState.PortUnavailable, $"Port {port} is outside safe range ({MinPort}-{MaxPort}).", lan, port);

        if (!IsPortAvailable(port))
            return new(FirewallDiagnosticState.PortUnavailable, $"Port {port} is unavailable. Another process may be using it.", lan, port);

        if (IsActiveNetworkProfilePublic())
            return new(FirewallDiagnosticState.NetworkProfilePublic, "Active Windows network profile is Public. Switch your Wi-Fi to Private in Windows Settings.", lan, port);

        var path = exePath ?? Environment.ProcessPath ?? "";
        var ruleState = CheckFirewallRules(path, port);
        if (ruleState == FirewallDiagnosticState.BlockRulePresent)
            return new(ruleState, "A Windows Firewall block rule exists for Sidekick.exe. Run Setup LAN Firewall Rule to fix it.", lan, port);
        if (ruleState == FirewallDiagnosticState.FirewallRuleMissing)
            return new(ruleState, $"Windows Firewall rule missing for TCP {port}. Run Setup LAN Firewall Rule once.", lan, port);

        return new(FirewallDiagnosticState.Ready, lan != null ? $"Ready on {lan}:{port}" : $"Ready on port {port}", lan, port);
    }

    public static bool InstallPrivateFirewallRule(string exePath, int port)
    {
        if (string.IsNullOrWhiteSpace(exePath) || port is < MinPort or > MaxPort) return false;
        // Remove any stale allow/block rules for this exact exe path, then add a single scoped rule:
        // TCP <port>, Private profile only, LocalSubnet remoteip only.
        var script =
            $"netsh advfirewall firewall delete rule name=all program=\"{exePath}\" & " +
            $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow " +
            $"program=\"{exePath}\" protocol=TCP localport={port} profile=private remoteip=localsubnet";
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + script)
            {
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (proc == null) return false;
            proc.WaitForExit(15000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Any, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool IsActiveNetworkProfilePublic()
    {
        try
        {
            var output = RunCapture("powershell.exe", "-NoProfile -Command \"(Get-NetConnectionProfile | Where-Object { $_.IPv4Connectivity -ne 'Disconnected' }).NetworkCategory\"");
            if (string.IsNullOrWhiteSpace(output)) return false;
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length > 0 && lines.All(l => l.Equals("Public", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static FirewallDiagnosticState CheckFirewallRules(string exePath, int port)
    {
        try
        {
            var output = RunCapture("netsh.exe", "advfirewall firewall show rule name=all dir=in verbose");
            if (string.IsNullOrWhiteSpace(output)) return FirewallDiagnosticState.FirewallRuleMissing;
            bool hasAllow = false;
            bool hasBlock = false;
            foreach (var block in output.Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (!string.IsNullOrEmpty(exePath) && !block.Contains(exePath, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!block.Contains("Enabled:", StringComparison.OrdinalIgnoreCase) ||
                    block.Contains("Enabled:                              No", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (block.Contains("Action:", StringComparison.OrdinalIgnoreCase) &&
                    block.Contains("Block", StringComparison.OrdinalIgnoreCase))
                    hasBlock = true;
                if (block.Contains(RuleName, StringComparison.OrdinalIgnoreCase) &&
                    block.Contains("Allow", StringComparison.OrdinalIgnoreCase) &&
                    block.Contains(port.ToString(), StringComparison.Ordinal))
                    hasAllow = true;
            }
            if (hasBlock) return FirewallDiagnosticState.BlockRulePresent;
            return hasAllow ? FirewallDiagnosticState.Ready : FirewallDiagnosticState.FirewallRuleMissing;
        }
        catch
        {
            return FirewallDiagnosticState.FirewallRuleMissing;
        }
    }

    private static string RunCapture(string fileName, string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        if (proc == null) return "";
        var text = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(3000);
        return text;
    }
}

// Native Windows Bonjour/mDNS advertisement via dnsapi.dll DnsServiceRegister.
// Handled by Windows' built-in DNS Client service (dnscache) under existing OS mDNS rules.
internal sealed class BridgeMdns : IDisposable
{
    private const uint DNS_REQUEST_PENDING = 9506;
    private const uint DNS_QUERY_REQUEST_VERSION1 = 1;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DnsServiceRegisterComplete(uint status, nint queryContext, nint instance);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DNS_SERVICE_INSTANCE
    {
        public string pszInstanceName;
        public string pszHostName;
        public nint ip4Address;
        public nint ip6Address;
        public ushort wPort;
        public ushort wPriority;
        public ushort wWeight;
        public uint dwPropertyCount;
        public nint keys;
        public nint values;
        public uint dwInterfaceIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DNS_SERVICE_REGISTER_REQUEST
    {
        public uint Version;
        public uint InterfaceIndex;
        public nint pServiceInstance;
        public nint pRegisterCompletionCallback;
        public nint pQueryContext;
        public nint hCredentials;
        public int unicastEnabled;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DNS_SERVICE_CANCEL
    {
        public nint reserved;
    }

    [DllImport("dnsapi.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern uint DnsServiceRegister(ref DNS_SERVICE_REGISTER_REQUEST request, ref DNS_SERVICE_CANCEL cancel);

    [DllImport("dnsapi.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern uint DnsServiceDeRegister(ref DNS_SERVICE_REGISTER_REQUEST request, nint cancel);

    private bool registered;
    private DNS_SERVICE_REGISTER_REQUEST registerRequest;
    private nint instancePtr;
    private nint keysPtr;
    private nint valuesPtr;
    private nint[] allocatedStrings = [];
    private DnsServiceRegisterComplete? callbackPin;

    public bool Start(string bridgeId, int port)
    {
        try
        {
            var hostName = Dns.GetHostName() + ".local";
            var instanceName = $"Sidekick-{bridgeId}._sidekick._tcp.local";
            string[] keys = ["id", "port", "v"];
            string[] vals = [bridgeId, port.ToString(), "1"];

            allocatedStrings = keys.Concat(vals).Select(Marshal.StringToHGlobalUni).ToArray();
            keysPtr = Marshal.AllocHGlobal(nint.Size * keys.Length);
            valuesPtr = Marshal.AllocHGlobal(nint.Size * vals.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                Marshal.WriteIntPtr(keysPtr, i * nint.Size, allocatedStrings[i]);
                Marshal.WriteIntPtr(valuesPtr, i * nint.Size, allocatedStrings[keys.Length + i]);
            }

            var instance = new DNS_SERVICE_INSTANCE
            {
                pszInstanceName = instanceName,
                pszHostName = hostName,
                wPort = (ushort)port,
                dwPropertyCount = (uint)keys.Length,
                keys = keysPtr,
                values = valuesPtr
            };
            instancePtr = Marshal.AllocHGlobal(Marshal.SizeOf<DNS_SERVICE_INSTANCE>());
            Marshal.StructureToPtr(instance, instancePtr, false);

            callbackPin = (_, _, _) => { };
            registerRequest = new DNS_SERVICE_REGISTER_REQUEST
            {
                Version = DNS_QUERY_REQUEST_VERSION1,
                pServiceInstance = instancePtr,
                pRegisterCompletionCallback = Marshal.GetFunctionPointerForDelegate(callbackPin)
            };
            var cancel = new DNS_SERVICE_CANCEL();
            uint status = DnsServiceRegister(ref registerRequest, ref cancel);
            registered = status is 0 or DNS_REQUEST_PENDING;
            if (!registered) FreeMemory();
            return registered;
        }
        catch
        {
            FreeMemory();
            return false;
        }
    }

    public void Dispose()
    {
        if (registered)
        {
            try { DnsServiceDeRegister(ref registerRequest, 0); } catch { }
            registered = false;
        }
        FreeMemory();
    }

    private void FreeMemory()
    {
        if (instancePtr != 0)
        {
            Marshal.DestroyStructure<DNS_SERVICE_INSTANCE>(instancePtr);
            Marshal.FreeHGlobal(instancePtr);
            instancePtr = 0;
        }
        if (keysPtr != 0) { Marshal.FreeHGlobal(keysPtr); keysPtr = 0; }
        if (valuesPtr != 0) { Marshal.FreeHGlobal(valuesPtr); valuesPtr = 0; }
        foreach (var ptr in allocatedStrings)
            if (ptr != 0) Marshal.FreeHGlobal(ptr);
        allocatedStrings = [];
    }
}
