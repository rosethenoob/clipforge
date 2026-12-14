using System.Xml.Linq;

namespace ClipForge.Core.Elevation;

/// <summary>Whether ClipForge runs with administrator rights, which it needs to see the keys of a game that does.</summary>
public enum AdministratorMode { Off, AskEachTime, WithoutAsking }

/// <summary>What a launch does before anything else starts.</summary>
public enum LaunchStep
{
    StartHere,
    /// <summary>A copy is running already: bring up its window.</summary>
    ShowRunning,
    /// <summary>Restart through the Windows prompt.</summary>
    AskWindows,
    /// <summary>Hand over to the copy in Program Files through its scheduled task.</summary>
    RunTask,
    /// <summary>The same, but this build is newer than that copy, so offer to update it first.</summary>
    OfferUpdate,
}

/// <summary>The parts of "run as administrator" that don't touch Windows, so they can be tested.</summary>
public static class AdministratorStart
{
    /// <summary>The task folder in Task Scheduler.</summary>
    public const string TaskFolder = "ClipForge";

    /// <param name="protectedCopyReady">The copy in Program Files exists.</param>
    /// <param name="isNewer">This build is newer than that copy.</param>
    public static LaunchStep Decide(AdministratorMode mode, bool isElevated, bool isRunning, bool startHidden, bool protectedCopyReady, bool isNewer) => mode switch
    {
        _ when isRunning => LaunchStep.ShowRunning,
        _ when isElevated => LaunchStep.StartHere,
        AdministratorMode.AskEachTime => LaunchStep.AskWindows,
        // Nobody is looking at a hidden start, so an update can wait for the next normal one.
        AdministratorMode.WithoutAsking when protectedCopyReady => isNewer && !startHidden ? LaunchStep.OfferUpdate : LaunchStep.RunTask,
        _ => LaunchStep.StartHere,
    };

    /// <summary>
    /// One task per Windows account and way of starting. The hidden start has its own task, instead of one task that
    /// takes arguments, because any program could otherwise choose the arguments of something that runs as administrator.
    /// </summary>
    public static string TaskName(string userSid, bool hidden) => $"Start{(hidden ? " hidden" : "")} {userSid}";

    /// <summary>The task definition. It has no trigger: ClipForge runs it when it's started the normal way.</summary>
    public static string TaskXml(string executable, string arguments, string userSid)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        return new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description", "Starts ClipForge as administrator without asking. Turn this off in ClipForge under Settings, General.")),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "User"),
                    new XElement(ns + "UserId", userSid),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                // Windows' defaults are made for background chores: they stop a task after three days or on battery
                // power, and give it a lower priority than the game it's supposed to record.
                new XElement(ns + "MultipleInstancesPolicy", "Parallel"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "AllowHardTerminate", "false"),
                new XElement(ns + "AllowStartOnDemand", "true"),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "Priority", "5")),
            new XElement(ns + "Actions", new XAttribute("Context", "User"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", executable),
                    arguments.Length > 0 ? new XElement(ns + "Arguments", arguments) : null,
                    new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(executable))))).ToString();
    }
}
