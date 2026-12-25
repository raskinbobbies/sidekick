using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Xunit;

namespace Sidekick.Tests;

public sealed class BridgePinVectorTests
{
    private sealed record PinFixture(string CertDerBase64, string ExpectedSha256Hex);

    [Fact]
    public void LeafDerSha256MatchesCrossPlatformFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? fixturePath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "Fixtures", "leaf-der-pin.json");
            if (File.Exists(candidate))
            {
                fixturePath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(fixturePath);
        var fixture = JsonSerializer.Deserialize<PinFixture>(
            File.ReadAllText(fixturePath!),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        );
        Assert.NotNull(fixture);

        var certDer = Convert.FromBase64String(fixture!.CertDerBase64);
        using var cert = X509CertificateLoader.LoadCertificate(certDer);
        var actualHex = Convert.ToHexStringLower(SHA256.HashData(cert.RawData));

        Assert.Equal(fixture.ExpectedSha256Hex, actualHex);
        Assert.True(CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(actualHex),
            Convert.FromHexString(fixture.ExpectedSha256Hex)
        ));
    }
}
