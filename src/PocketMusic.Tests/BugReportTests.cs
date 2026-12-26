using System.Globalization;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Desktop.Platform;
using PocketMusic.Resources;

namespace PocketMusic.Tests;

[TestFixture]
public sealed class BugReportTests
{
    [Test]
    public void TheAddressKeepsLinesAndSignsAsText_AndCarriesTheFactsAlsoWithoutTheForm()
    {
        var address = BugReport.Address(russian: false, "Version and system", "1.1.0 (abc123)", phone: false, "Arch & Co #1\nKDE, X11");

        Assert.That((address.Host, address.AbsolutePath, address.Fragment), Is.EqualTo(("github.com", "/tsarev-is/PocketMusic/issues/new", "")));
        Assert.That(address.AbsoluteUri, Does.Not.Contain("\n").And.Not.Contain(" "));
        var query = address.Query[1..].Split('&').Select(part => part.Split('=')).ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
        const string facts = "Pocket Music 1.1.0 (abc123), desktop\nArch & Co #1\nKDE, X11";
        Assert.That(query, Is.EquivalentTo(new Dictionary<string, string>
        {
            ["template"] = "bug-en.yml", ["environment"] = facts, ["body"] = $"\n\n### Version and system\n\n{facts}\n",
        }));
    }

    // The link fills the field by its id: a form renamed or changed breaks the versions already installed.
    [TestCase(true)]
    [TestCase(false)]
    public void TheFormsHaveTheFieldTheLinkFillsIn(bool russian)
    {
        var label = Strings.ResourceManager.GetString("Report.System", CultureInfo.GetCultureInfo(russian ? "ru" : "en"));
        var form = File.ReadAllText(Path.Combine(RepositoryPaths.Root(), ".github", "ISSUE_TEMPLATE", BugReport.Form(russian))).ReplaceLineEndings("\n");

        Assert.That(form, Does.Contain($"    id: {BugReport.EnvironmentField}\n    attributes:\n      label: {label}\n"));
    }

    [TestCase("NAME=\"Arch Linux\"\nPRETTY_NAME=\"Arch Linux\"\nID=arch\n", "Arch Linux")]
    [TestCase("NAME=\"Fedora Linux\"\nPRETTY_NAME='Fedora Linux 43 (KDE Plasma)'\n", "Fedora Linux 43 (KDE Plasma)")]
    [TestCase("PRETTY_NAME=\"\"\nNAME=Void\n", "Void")]
    [TestCase("ID=unknown\n", null)]
    public void ALinuxSystemIsNamedByItsRelease(string release, string? name) => Assert.That(DesktopSystemFacts.LinuxName(release), Is.EqualTo(name));

    [TestCase(26100, "24H2", "Windows 11 24H2 (26100)")]
    [TestCase(19045, null, "Windows 10 (19045)")]
    public void WindowsIsNamedByItsBuild(int build, string? release, string name) => Assert.That(DesktopSystemFacts.WindowsName(build, release), Is.EqualTo(name));
}
