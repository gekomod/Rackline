using Rackline.ViewModels;

namespace Rackline.Tests;

/// <summary>3.19: after a cloud sign-up the app shows the account's data to keep (Copy / Save .txt) — never the password.</summary>
public sealed class CloudAccountSummaryTests
{
    [Fact]
    public void Summary_lists_company_admin_login_and_cloud_address_without_the_password()
    {
        var text = LoginViewModel.AccountSummary("Firma A", "Jan Kowalski", "jan@firma-a.pl", new Uri("https://cloud.rackline.pl/"),
            new DateTime(2026, 12, 8, 12, 30, 0));

        Assert.Contains("Firma A", text);
        Assert.Contains("Jan Kowalski", text);
        Assert.Contains("jan@firma-a.pl", text);
        Assert.Contains("https://cloud.rackline.pl/", text);
        Assert.Contains("2026-12-08 12:30", text);
        Assert.Contains("Chmura Rackline", text);
        Assert.DoesNotContain("haslo-", text);
    }

    [Fact]
    public void Summary_file_name_is_safe_for_any_company_name()
    {
        var name = LoginViewModel.AccountFileName("Firma: A/B \"C\"");

        Assert.EndsWith(".txt", name);
        Assert.DoesNotContain(System.IO.Path.GetInvalidFileNameChars(), c => name.Contains(c));
        Assert.StartsWith("rackline-chmura-", name);
    }
}
