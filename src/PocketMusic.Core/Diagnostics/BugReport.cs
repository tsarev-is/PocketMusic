namespace PocketMusic.Core.Diagnostics;

/// <summary>
/// The address of a new issue on GitHub with the version and the system filled in. The app sends nothing itself: the owner describes the bug
/// in the browser and submits it there.
/// </summary>
public static class BugReport
{
    /// <summary>
    /// The field of the issue forms the link fills in. GitHub takes the forms from the default branch only, and a form or a field renamed there
    /// breaks the link in the versions already installed.
    /// </summary>
    public const string EnvironmentField = "environment";

    private const string NewIssue = "https://github.com/tsarev-is/PocketMusic/issues/new";

    /// <summary>
    /// Finds the form for a language of the interface.
    /// </summary>
    /// <param name="russian">
    /// Whether the interface speaks Russian.
    /// </param>
    /// <returns>
    /// The file in <c>.github/ISSUE_TEMPLATE</c>.
    /// </returns>
    public static string Form(bool russian) => russian ? "bug.yml" : "bug-en.yml";

    /// <summary>
    /// Builds the address.
    /// </summary>
    /// <param name="russian">
    /// Whether the interface speaks Russian.
    /// </param>
    /// <param name="label">
    /// The label of the filled field in the form: a plain issue has it as the heading of the facts.
    /// </param>
    /// <param name="version">
    /// The version of the app as «О приложении» shows it.
    /// </param>
    /// <param name="phone">
    /// Whether this is the app for the phone: both parts have versions of their own.
    /// </param>
    /// <param name="system">
    /// What the app runs on, one fact a line.
    /// </param>
    /// <returns>
    /// The address.
    /// </returns>
    /// <remarks>
    /// The same facts go into <c>body</c>: GitHub ignores it when it has the form and opens a plain issue with it when it has not. It starts with
    /// empty lines for the description. No <c>labels</c>: GitHub answers them with 404 to anyone who may not label, so the form sets the label.
    /// </remarks>
    public static Uri Address(bool russian, string label, string version, bool phone, string system)
    {
        var environment = $"Pocket Music {version}, {(phone ? "Android" : "desktop")}\n{system}".TrimEnd();
        return new($"{NewIssue}?template={Form(russian)}&{EnvironmentField}={Uri.EscapeDataString(environment)}&body={Uri.EscapeDataString($"\n\n### {label}\n\n{environment}\n")}");
    }
}
