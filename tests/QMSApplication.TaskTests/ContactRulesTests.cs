using Microsoft.Extensions.Configuration;
using QMSApplication.Security;
using Xunit;
namespace QMSApplication.TaskTests;
public class ContactRulesTests
{
    internal static AccountContactRules TestRules() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Registration:AllowedEmailDomains:0"] = "example.test", ["Registration:AllowedEmailDomains:1"] = "company.test" }).Build());
    [Theory]
    [InlineData("person@example.test", true)]
    [InlineData("PERSON@COMPANY.TEST", true)]
    [InlineData("person@gmail.com", false)]
    [InlineData("person@example.test.evil.com", false)]
    [InlineData("person@evil-example.test", false)]
    [InlineData("person@sub.example.test", false)]
    [InlineData("person..name@example.test", false)]
    [InlineData("not-an-email", false)]
    public void OnlyValidApprovedDomainsAreAccepted(string email, bool allowed) => Assert.Equal(allowed, TestRules().EmailError(email) == null);
    [Fact] public void EmptyAllowlistFailsClosed() => Assert.NotNull(new AccountContactRules(new ConfigurationBuilder().Build()).EmailError("person@example.test"));
    [Fact] public void IndianPhoneFormattingCannotBypassDuplicateCheck() => Assert.Equal(AccountContactRules.NormalizePhone("9876543210"), AccountContactRules.NormalizePhone("+91 98765-43210"));
}
