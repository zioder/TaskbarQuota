using System.Text.Json;
using TaskbarQuota.Usage.Providers;

namespace TaskbarQuota.Tests;

public class ClaudeWebOrganizationTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void AccountPrefersChatOrganizationOverEarlierApiOrganization()
    {
        var account = Parse("""
            {"memberships":[
              {"organization":{"uuid":"api-org","capabilities":["api","api_individual"]}},
              {"organization":{"uuid":"chat-org","capabilities":["claude_pro","chat"]}}
            ]}
            """);

        Assert.Equal("chat-org", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void AccountWithoutCapabilitiesKeepsFirstOrganization()
    {
        var account = Parse("""{"memberships":[{"organization":{"uuid":"first"}},{"organization":{"uuid":"second"}}]}""");

        Assert.Equal("first", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void MembershipWithoutOrganizationObjectUsesItsOwnId()
    {
        var account = Parse("""{"memberships":[{"uuid":"membership-org"}]}""");

        Assert.Equal("membership-org", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void OrganizationObjectWithoutIdFallsBackToMembershipId()
    {
        var account = Parse("""{"memberships":[{"uuid":"membership-org","organization":{"name":"Personal"}}]}""");

        Assert.Equal("membership-org", ClaudeProvider.FindOrganizationId(account));
    }

    [Fact]
    public void OrganizationListPrefersChatAndSkipsEntriesWithoutId()
    {
        var organizations = Parse("""
            [{"capabilities":["chat"]},
             {"uuid":"api-org","capabilities":["api"]},
             {"uuid":"chat-org","capabilities":["chat"]}]
            """);

        Assert.Equal("chat-org", ClaudeProvider.PickOrganizationId(organizations.EnumerateArray()));
    }

    [Fact]
    public void EmptyAccountHasNoOrganization()
        => Assert.Null(ClaudeProvider.FindOrganizationId(Parse("""{"memberships":[]}""")));
}
