using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sidekick.Bridge;

internal sealed record PairedDeviceRecord(
    string DeviceId,
    string DeviceName,
    string TokenSha256Hex,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt);

internal sealed record PairingSession(
    string BridgeId,
    string Code,
    string PairingUri,
    DateTimeOffset ExpiresAt);

internal sealed record PairExchangeResult(
    bool Ok,
    string? DeviceId = null,
    string? Token = null,
    string? BridgeId = null,
    string? Error = null);

internal sealed class BridgeAuth
{
    public const int PairingTtlSeconds = 90;
    public const int MaxPairingAttempts = 5;

    private sealed record PersistedStore(string BridgeId, List<PairedDeviceRecord> Devices);

    private readonly object sync = new();
    private readonly string storePath;
    private string bridgeId;
    private readonly List<PairedDeviceRecord> devices = new();

    private string? activePairingCode;
    private DateTimeOffset activePairingExpires;
    private int activePairingFailedAttempts;

    public string BridgeId { get { lock (sync) return bridgeId; } }

    public BridgeAuth(string? storePath = null)
    {
        this.storePath = storePath ?? Path.Combine(BridgeCertificate.DefaultDirectory, "devices.json");
        bridgeId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        Load();
    }

    public PairedDeviceRecord[] ListDevices()
    {
        lock (sync) return devices.ToArray();
    }

    public PairingSession CreatePairingSession(string host, int port, string certLeafDerSha256Hex, DateTimeOffset? now = null)
    {
        if (port is < 1024 or > 49151)
            throw new ArgumentOutOfRangeException(nameof(port), "Bridge port must be in 1024-49151.");

        var ts = now ?? DateTimeOffset.UtcNow;
        var expires = ts.AddSeconds(PairingTtlSeconds);
        var code = Base64Url(RandomNumberGenerator.GetBytes(32));
        var pin = certLeafDerSha256Hex.ToLowerInvariant();
        if (pin.Length != 64)
            throw new ArgumentException("Invalid leaf DER SHA-256 hex.", nameof(certLeafDerSha256Hex));

        lock (sync)
        {
            activePairingCode = code;
            activePairingExpires = expires;
            activePairingFailedAttempts = 0;
            var uri = $"sidekick://pair?v=1&id={Uri.EscapeDataString(bridgeId)}&host={Uri.EscapeDataString(host)}&port={port}&cert={pin}&code={Uri.EscapeDataString(code)}&exp={expires.ToUnixTimeSeconds()}";
            return new PairingSession(bridgeId, code, uri, expires);
        }
    }

    public void CancelPairingSession()
    {
        lock (sync)
        {
            activePairingCode = null;
            activePairingFailedAttempts = 0;
        }
    }

    public PairExchangeResult ExchangePairingCode(string? code, string? deviceName, DateTimeOffset? now = null)
    {
        var ts = now ?? DateTimeOffset.UtcNow;
        lock (sync)
        {
            if (activePairingCode == null)
                return new(false, Error: "pairing_inactive");

            if (ts >= activePairingExpires)
            {
                activePairingCode = null;
                return new(false, Error: "pairing_expired");
            }

            if (string.IsNullOrEmpty(code) || !ConstantTimeEqualsUtf8(code, activePairingCode))
            {
                activePairingFailedAttempts++;
                if (activePairingFailedAttempts >= MaxPairingAttempts)
                {
                    activePairingCode = null;
                    return new(false, Error: "pairing_locked_out");
                }
                return new(false, Error: "invalid_pairing_code");
            }

            // Single-use code consumed immediately.
            activePairingCode = null;
            activePairingFailedAttempts = 0;

            var cleanName = string.IsNullOrWhiteSpace(deviceName)
                ? "iPhone"
                : deviceName.Trim()[..Math.Min(deviceName.Trim().Length, 48)];
            var deviceId = "dev-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var token = Base64Url(RandomNumberGenerator.GetBytes(32));
            var hashHex = HashTokenHex(token);

            devices.Add(new PairedDeviceRecord(deviceId, cleanName, hashHex, ts, ts));
            SaveLocked();
            return new(true, deviceId, token, bridgeId);
        }
    }

    public string? ValidateBearerHeader(string? authorizationHeader, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader)) return null;
        if (!authorizationHeader.StartsWith("Bearer ", StringComparison.Ordinal)) return null;
        var token = authorizationHeader["Bearer ".Length..].Trim();
        if (token.Length < 16) return null;

        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var ts = now ?? DateTimeOffset.UtcNow;

        lock (sync)
        {
            for (int i = 0; i < devices.Count; i++)
            {
                var storedHash = Convert.FromHexString(devices[i].TokenSha256Hex);
                if (storedHash.Length == candidateHash.Length &&
                    CryptographicOperations.FixedTimeEquals(storedHash, candidateHash))
                {
                    devices[i] = devices[i] with { LastSeenAt = ts };
                    return devices[i].DeviceId;
                }
            }
            return null;
        }
    }

    public bool RevokeDevice(string deviceId)
    {
        lock (sync)
        {
            int removed = devices.RemoveAll(d => d.DeviceId == deviceId);
            if (removed > 0) SaveLocked();
            return removed > 0;
        }
    }

    public static bool IsAllowedLanPeer(IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 10) return true; // 10.0.0.0/8
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
            if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16 link-local
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal) return true;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            return false;
        }

        return false;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(storePath)) return;
            var parsed = JsonSerializer.Deserialize<PersistedStore>(File.ReadAllText(storePath));
            if (parsed == null) return;
            if (!string.IsNullOrWhiteSpace(parsed.BridgeId)) bridgeId = parsed.BridgeId;
            if (parsed.Devices != null) devices.AddRange(parsed.Devices);
        }
        catch
        {
            // Ignore unreadable store; start fresh.
        }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            var json = JsonSerializer.Serialize(new PersistedStore(bridgeId, devices));
            var tmp = storePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, storePath, overwrite: true);
        }
        catch { }
    }

    private static string HashTokenHex(string token)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool ConstantTimeEqualsUtf8(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
