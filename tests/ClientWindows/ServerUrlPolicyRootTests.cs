using Pim.Client.Core.Services;
using Xunit;

namespace Pim.UnitTests.ClientWindows;

public sealed class ServerUrlPolicyRootTests
{
    [Theory]
    [InlineData("https://pim.example.test/api/v1", "https://pim.example.test")]
    [InlineData("https://pim.example.test/api/v1/", "https://pim.example.test")]
    [InlineData("https://pim.example.test/tenant-a/api/v1", "https://pim.example.test/tenant-a")]
    [InlineData("https://pim.example.test/tenant-a/", "https://pim.example.test/tenant-a")]
    [InlineData("http://localhost:5858/api/v1", "http://127.0.0.1:5858")]
    [InlineData("127.0.0.1:5858", "http://127.0.0.1:5858")]
    [InlineData("pim.example.test:8080", "https://pim.example.test:8080")]
    public void TryNormalize_StripsApiSuffixAndCanonicalizesHost(
        string input,
        string expected)
    {
        Assert.True(ServerUrlPolicy.TryNormalize(input, out var normalized, out var error));

        Assert.Empty(error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://pim.example.test")]
    [InlineData("https://user:fake-password@example.test")]
    [InlineData("https://pim.example.test?x=1")]
    [InlineData("https://pim.example.test#fragment")]
    [InlineData("https://pim.example.test\\evil")]
    public void TryNormalize_RejectsUnsafeOrIncompleteAddresses(string input)
    {
        Assert.False(ServerUrlPolicy.TryNormalize(input, out var normalized, out var error));

        Assert.Empty(normalized);
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("https://pim.example.test", "https://pim.example.test/api/v1", true)]
    [InlineData("https://pim.example.test/tenant-a", "https://pim.example.test/tenant-a/api/v1", true)]
    [InlineData("http://localhost:5858", "http://127.0.0.1:5858/api/v1", true)]
    [InlineData("https://pim.example.test/tenant-a", "https://pim.example.test/tenant-b", false)]
    [InlineData("https://pim.example.test", "http://pim.example.test", false)]
    [InlineData(null, "https://pim.example.test", false)]
    public void AreSameTarget_ComparesCanonicalRoots(
        string? left,
        string right,
        bool expected)
    {
        Assert.Equal(expected, ServerUrlPolicy.AreSameTarget(left, right));
    }

    [Theory]
    [InlineData("https://pim.example.test/Tenant-A", "https://pim.example.test/tenant-a", false)]
    [InlineData("https://pim.example.test/tenant-a/Child", "https://pim.example.test/tenant-a/child", false)]
    [InlineData("https://pim.example.test/Tenant-A/api/v1", "https://pim.example.test/tenant-a", false)]
    [InlineData("HTTPS://PIM.EXAMPLE.TEST/Tenant-A", "https://pim.example.test/Tenant-A", true)]
    [InlineData("https://pim.example.test:443/Tenant-A", "https://pim.example.test/Tenant-A", true)]
    [InlineData("https://pim.example.test/Tenant-A/", "https://pim.example.test/Tenant-A/api/v1", true)]
    public void AreSameTarget_KeepsDeploymentPathSegmentsCaseSensitive(
        string left,
        string right,
        bool expected)
    {
        Assert.Equal(expected, ServerUrlPolicy.AreSameTarget(left, right));
    }
}
