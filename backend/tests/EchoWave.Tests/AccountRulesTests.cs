using EchoWave.Domain;
using EchoWave.Domain.Entities;

namespace EchoWave.Tests;

/// <summary>The Manager's account rules (FR-UT-01, TC-EW-UT01).</summary>
public class AccountRulesTests
{
    private static readonly User Manager = new("manager", "Manager", Role.Manager, "hash", TestData.Now);

    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    [InlineData("123456789")]
    public void A_password_needs_10_to_128_characters(string? password)
    {
        var error = TestData.Fails(() => AccountRules.EnsurePassword(password));

        Assert.Equal("A password needs 10 to 128 characters.", error.Message);
        AccountRules.EnsurePassword("1234567890");
        TestData.Fails(() => AccountRules.EnsurePassword(new string('x', 129)));
    }

    [Fact]
    public void A_username_is_3_to_64_letters_digits_dots_dashes_or_underscores_in_lower_case()
    {
        Assert.Equal("dr.kim-2", AccountRules.NormalizeUsername("  Dr.Kim-2 "));
        foreach (var bad in new[] { null, "ab", "has space", "ünïcode", new string('a', 65) })
        {
            Assert.Equal("A username has 3 to 64 letters, digits, dots, dashes or underscores.",
                TestData.Fails(() => AccountRules.NormalizeUsername(bad)).Message);
        }
    }

    [Fact]
    public void A_Manager_cannot_suspend_their_own_account_or_the_last_active_Manager()
    {
        var other = new User("manager2", "Second Manager", Role.Manager, "hash", TestData.Now);

        Assert.Equal("You cannot suspend your own account.", TestData.Fails(() => AccountRules.EnsureCanSuspend(Manager, Manager, 2)).Message);
        Assert.Equal("At least one active Manager is needed, and Second Manager is the last one.",
            TestData.Fails(() => AccountRules.EnsureCanSuspend(Manager, other, 1)).Message);
        AccountRules.EnsureCanSuspend(Manager, other, 2);
        AccountRules.EnsureCanSuspend(Manager, TestData.NewAnnotator(), 1);
    }

    [Fact]
    public void UT01_an_Annotator_without_unfinished_tasks_can_become_an_Expert_Reviewer()
    {
        var annotator = TestData.NewAnnotator();

        AccountRules.EnsureCanChangeRole(annotator, Role.ExpertReviewer, 1, unfinishedTasks: 0);
        var error = TestData.Fails(() => AccountRules.EnsureCanChangeRole(annotator, Role.ExpertReviewer, 1, unfinishedTasks: 2));

        Assert.Equal((ErrorCode.E02, ErrorKind.Conflict), (error.Code, error.Kind));
        Assert.Equal("Annotator is the Annotator of 2 unfinished tasks; finish or reassign them before changing the role.", error.Message);
        AccountRules.EnsureCanChangeRole(annotator, Role.Annotator, 1, unfinishedTasks: 2); // no change, nothing to check
    }

    [Fact]
    public void The_last_active_Manager_keeps_the_role()
    {
        TestData.Fails(() => AccountRules.EnsureCanChangeRole(Manager, Role.Annotator, 1, 0));
        AccountRules.EnsureCanChangeRole(Manager, Role.Annotator, 2, 0);
    }
}
