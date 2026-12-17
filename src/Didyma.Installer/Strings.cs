namespace Didyma.Installer;

/// <summary>The setup's words.</summary>
internal static class Strings
{
    public const string Tagline = "Knows your query before you finish it.";
    public const string WelcomeTitle = "Didyma for SSMS 22";
    public const string WelcomeText = "Open-source SQL completion at the speed of thought. Installs for your Windows user only; no administrator rights needed.";
    public static readonly string[] Features =
    {
        "Finds by initials: SOD → SalesOrderDetail",
        "Every database and linked server in one list",
        "Whole JOIN ... ON clauses, even without foreign keys",
        "Tab: * → columns, INSERT templates, snippets",
        "Query History: every query you run",
    };
    public const string Install = "Install";
    public const string Repair = "Repair";
    public const string Uninstall = "Uninstall";
    public const string Installed = "installed";
    public const string NoSsmsTitle = "SSMS 22 was not found";
    public const string NoSsmsText = "Didyma is for SQL Server Management Studio 22. Install SSMS 22 first, then run this program again.";
    public const string WaitTitle = "SSMS is open";
    public const string WaitText = "Close every SSMS window and setup continues by itself. Save your open queries first.";
    public const string WorkingInstall = "Installing";
    public const string WorkingUninstall = "Removing";
    public const string StepPackage = "Preparing the package";
    public const string StepRegister = "Registering with SSMS 22";
    public const string StepRemove = "Removing from SSMS 22";
    public const string StepReady = "Finishing touches";
    public const string DoneTitle = "Didyma is ready";
    public const string DoneText = "Open SSMS, type FROM and a space in a query window. Didyma is in the menu; Ctrl+Alt+H opens the history.";
    public const string RemovedTitle = "Didyma was removed";
    public const string RemovedText = "Your snippets and query history stay in %APPDATA%\\Didyma.";
    public const string Launch = "Launch SSMS 22";
    public const string Close = "Close";
    public const string ErrorTitle = "Something went wrong";
    public const string TryAgain = "Try again";
    public const string OpenLogs = "Open logs";
    public const string Version = "version";
}
