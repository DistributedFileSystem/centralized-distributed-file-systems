using Dfs.Client.Desktop.ViewModels;

namespace Dfs.Tests.Client;

public sealed class OrganizationSlugTests
{
    [Theory]
    [InlineData("Công ty ABC", "cong-ty-abc")]
    [InlineData("Đội Kỹ thuật", "doi-ky-thuat")]
    [InlineData("  Data   Science Team! ", "data-science-team")]
    [InlineData(" !!! ", "")]
    public void Suggest_normalizes_full_name(string name, string expected)
    {
        Assert.Equal(expected, OrganizationSlug.Suggest(name, []));
    }

    [Fact]
    public void Suggest_skips_existing_suffixes()
    {
        Assert.Equal("cong-ty-abc-3", OrganizationSlug.Suggest("Công ty ABC", ["cong-ty-abc", "cong-ty-abc-2"]));
    }
}
