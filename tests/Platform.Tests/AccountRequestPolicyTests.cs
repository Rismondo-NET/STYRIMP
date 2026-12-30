using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class AccountRequestPolicyTests
{
    [Theory]
    [InlineData(".user@example.test")]
    [InlineData("user..name@example.test")]
    [InlineData("user@example-.test")]
    [InlineData("user@localhost")]
    [InlineData("user@example.test\n")]
    public void Invalid_addresses_are_refused(string address) => Assert.False(AccountRequestPolicy.ValidAddress(address));

    [Theory]
    [InlineData("create_distribution_group", "initial_owner")]
    [InlineData("remove_group_owner", "remaining_owner")]
    [InlineData("add_mailbox_member", "delegate")]
    [InlineData("create_shared_mailbox", "blocked")]
    [InlineData("create_user", "handover")]
    [InlineData("remove_license", "direct")]
    [InlineData("assign_license", "free_seat")]
    public void Checklist_includes_action_specific_safeguard(string kind, string code) =>
        Assert.Contains(AccountRequestPolicy.Checklist(kind), c => c.Code == code);
}
