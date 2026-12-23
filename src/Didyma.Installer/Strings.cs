namespace Didyma.Installer;

/// <summary>The setup's words.</summary>
internal static class Strings
{
    public const string Tagline = "Knows your query before you finish it.";
    public const string Lead = "Open-source SQL completion for SQL Server Management Studio 22.";
    public const string PerUser = "For your Windows user only · no admin rights";
    public const string DemoName = "A short demo of Didyma completing a query as it is typed";
    public static readonly string[] DemoCaptions =
    {
        "Initials find the table: flg → FlightLeg, alias included.",
        "After JOIN, whole joins are ready, ON clause and all.",
        "Tab on * writes out every column.",
    };
    public const string DemoTabHint = "write the {0} columns";
    public const string Install = "Install";
    public const string Repair = "Repair";
    public const string Update = "Update to {0}";
    public const string Downgrade = "Go back to {0}";
    public const string Uninstall = "Uninstall";
    public const string Installed = "{0} installed";
    public const string NoSsmsTitle = "SSMS 22 was not found";
    public const string NoSsmsText = "Didyma is for SQL Server Management Studio 22. Install SSMS 22 first, then run this program again.";
    public const string WaitTitle = "SSMS is open";
    public const string WaitText = "Close every SSMS window and setup continues by itself. Save your open queries first.";
    public const string WorkingInstall = "Installing";
    public const string WorkingUninstall = "Removing";
    public const string WorkingUpdate = "Updating to {0}";
    public const string StepPackage = "Preparing the package";
    public const string StepRegister = "Registering with SSMS 22";
    public const string StepRemove = "Removing from SSMS 22";
    public const string StepReady = "Finishing touches";
    public const string DoneTitle = "Didyma is ready";
    public const string DoneText = "Open SSMS, type FROM and a space in a query window. Didyma is in the menu; Ctrl+Alt+H opens the history.";
    public const string UpdatedTitle = "Didyma {0} is installed";
    public const string UpdatedText = "It is there the next time you open SSMS.";
    public const string UpdatedRestartText = "SSMS is opening again.";
    public const string RemovedTitle = "Didyma was removed";
    public const string RemovedText = "Your snippets and query history stay in %APPDATA%\\Didyma.";
    public const string Launch = "Launch SSMS 22";
    public const string Close = "Close";
    public const string ErrorTitle = "Something went wrong";
    public const string TryAgain = "Try again";
    public const string OpenLogs = "Open logs";
    public const string Version = "version";
    public const string Credit = "by Umut Koçak · ";
    public const string RepositoryLink = "GitHub";
    public const string Repository = "https://github.com/umutkocak/Didyma";
}
