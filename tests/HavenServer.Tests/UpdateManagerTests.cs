using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using AshServer.Service;
using Xunit;

namespace HavenServer.Tests;

public sealed class UpdateManagerTests
{
    [Theory]
    [InlineData("2.1.0", "2.0.6", 1)]
    [InlineData("2.10.0", "2.2.0", 1)]
    [InlineData("v2.1.0", "2.1.0", 0)]
    [InlineData("2.1.0", "2.1.0-rc1", 1)]
    [InlineData("2.1.0-rc2", "2.1.0-rc1", 1)]
    [InlineData("2.0.6", "2.1.0", -1)]
    [InlineData("1.9.9", "2.0.0", -1)]
    public void CompareSemVer_OrdersVersionsAndPrereleasesCorrectly(string a, string b, int expectedSign)
    {
        var cmp = Math.Sign(UpdateManager.CompareSemVer(a, b));
        Assert.Equal(expectedSign, cmp);
    }

    [Theory]
    [InlineData("2.1.0", true, 2, 1, 0, "")]
    [InlineData("v2.1.0-beta.1", true, 2, 1, 0, "beta.1")]
    [InlineData("not-a-version", false, 0, 0, 0, "")]
    [InlineData("", false, 0, 0, 0, "")]
    public void TryParseSemVer_ParsesValidAndRejectsInvalid(
        string raw, bool expectedOk, int maj, int min, int pat, string pre)
    {
        var ok = UpdateManager.TryParseSemVer(raw, out var sv);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(maj, sv.Major);
            Assert.Equal(min, sv.Minor);
            Assert.Equal(pat, sv.Patch);
            Assert.Equal(pre, sv.PreRelease);
        }
    }

    [Theory]
    [InlineData("https://github.com/ssfdre38/haven-server-cs/releases/download/v2.1.0/haven-server-cs-v2.1.0-win-x64.zip", true)]
    [InlineData("https://github.com/ssfdre38/haven-server-cs/releases/download/v2.1.0/HavenSuite-v2.1.0-win-x64-portable.zip", true)]
    [InlineData("https://github.com/ssfdre38/haven-server-cs/releases/download/v2.1.0/HavenSuite-Setup-v2.1.0-win-x64.exe", false)]
    [InlineData("https://github.com/ssfdre38/haven-server-cs/releases/download/v2.1.0/../../other/evil.zip", false)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/asset.zip", false)]
    [InlineData("http://github.com/ssfdre38/haven-server-cs/releases/download/v2.1.0/a.zip", false)]
    [InlineData("https://github.com/attacker/haven-server-cs/releases/download/v2.1.0/a.zip", false)]
    [InlineData("https://evil.example.com/haven-server-cs.zip", false)]
    [InlineData("https://127.0.0.1:18799/secret.zip", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTrustedReleaseUrl_EnforcesStrictGitHubAllowlist(string? url, bool expected)
    {
        Assert.Equal(expected, UpdateManager.IsTrustedReleaseUrl(url));
    }

    [Fact]
    public async Task ComputeFileSha256Async_ComputesExactStandardDigest()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"haven_sha_{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(tmp, "abc", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var hash = await UpdateManager.ComputeFileSha256Async(tmp);
            // Known NIST SHA-256("abc")
            Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void ExtractZipSafely_ExtractsValidArchiveAndBlocksZipSlip()
    {
        var root = Path.Combine(Path.GetTempPath(), $"haven_zip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // 1. Valid archive extracts cleanly
            var goodZip = Path.Combine(root, "good.zip");
            var goodDst = Path.Combine(root, "good_out");
            using (var za = ZipFile.Open(goodZip, ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("sub/hello.txt");
                using var w = new StreamWriter(e.Open());
                w.Write("haven-ok");
            }
            UpdateManager.ExtractZipSafely(goodZip, goodDst);
            Assert.Equal("haven-ok", File.ReadAllText(Path.Combine(goodDst, "sub", "hello.txt")));

            // 2. Malicious Zip-Slip traversal entry must throw InvalidOperationException
            var badZip = Path.Combine(root, "evil.zip");
            var badDst = Path.Combine(root, "evil_out");
            using (var za = ZipFile.Open(badZip, ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("../../escaped.txt");
                using var w = new StreamWriter(e.Open());
                w.Write("pwned");
            }
            var ex = Assert.Throws<InvalidOperationException>(() => UpdateManager.ExtractZipSafely(badZip, badDst));
            Assert.Contains("Zip-Slip", ex.Message);
            Assert.False(File.Exists(Path.Combine(root, "escaped.txt")));

            // 3. Unix symbolic link archive entry (S_IFLNK = 0xA000) must be blocked
            var symZip = Path.Combine(root, "symlink.zip");
            var symDst = Path.Combine(root, "symlink_out");
            using (var za = ZipFile.Open(symZip, ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("link.txt");
                e.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
                using var w = new StreamWriter(e.Open());
                w.Write("/etc/passwd");
            }
            var symEx = Assert.Throws<InvalidOperationException>(() => UpdateManager.ExtractZipSafely(symZip, symDst));
            Assert.Contains("Symbolic link", symEx.Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
