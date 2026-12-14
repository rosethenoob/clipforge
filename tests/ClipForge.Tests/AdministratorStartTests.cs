using System.Xml.Linq;
using ClipForge.Core.Elevation;

namespace ClipForge.Tests;

public sealed class AdministratorStartTests
{
    [Theory]
    [InlineData(@"C:\Apps\ClipForge.exe", @"C:\Apps\ClipForge.exe", true, true)]
    [InlineData(@"c:\apps\clipforge.EXE", null, true, false)]
    [InlineData(@"D:\Portable\ClipForge.exe", @"D:\Portable\ClipForge.exe", false, false)]
    [InlineData(null, @"C:\Apps\ClipForge.exe", false, true)]
    [InlineData(null, null, false, false)]
    public void UninstallCleanup_LeavesOtherCopiesAlone(string? startedFrom, string? startsWithWindows, bool administrator, bool startup) =>
        Assert.Equal(new UninstallCleanup(administrator, startup), UninstallCleanup.For(@"C:\Apps\ClipForge.exe", startedFrom, startsWithWindows));

    [Theory]
    // A running copy always wins, whatever the choice is.
    [InlineData(AdministratorMode.Off, false, true, false, false, false, LaunchStep.ShowRunning)]
    [InlineData(AdministratorMode.AskEachTime, false, true, false, false, false, LaunchStep.ShowRunning)]
    [InlineData(AdministratorMode.WithoutAsking, false, true, false, true, true, LaunchStep.ShowRunning)]
    [InlineData(AdministratorMode.Off, false, false, false, true, true, LaunchStep.StartHere)]
    [InlineData(AdministratorMode.AskEachTime, false, false, true, false, false, LaunchStep.AskWindows)]
    // Elevated already: anything else would start ClipForge forever.
    [InlineData(AdministratorMode.AskEachTime, true, false, false, false, false, LaunchStep.StartHere)]
    [InlineData(AdministratorMode.WithoutAsking, true, false, false, true, true, LaunchStep.StartHere)]
    [InlineData(AdministratorMode.WithoutAsking, false, false, false, true, false, LaunchStep.RunTask)]
    [InlineData(AdministratorMode.WithoutAsking, false, false, false, true, true, LaunchStep.OfferUpdate)]
    [InlineData(AdministratorMode.WithoutAsking, false, false, true, true, true, LaunchStep.RunTask)] // hidden: nobody to ask
    [InlineData(AdministratorMode.WithoutAsking, false, false, false, false, false, LaunchStep.StartHere)]
    public void Decide(AdministratorMode mode, bool elevated, bool running, bool hidden, bool ready, bool newer, LaunchStep expected) =>
        Assert.Equal(expected, AdministratorStart.Decide(mode, elevated, running, hidden, ready, newer));

    [Fact]
    public void Task_RunsTheOneFile_WithoutLimits()
    {
        const string sid = "S-1-5-21-1-2-3-1001";
        var xml = XElement.Parse(AdministratorStart.TaskXml(@"C:\Program Files\Clip & Forge\ClipForge.exe", "--hidden", sid));
        string Value(string name) => xml.Descendants().Single(e => e.Name.LocalName == name).Value;
        Assert.Equal(@"C:\Program Files\Clip & Forge\ClipForge.exe", Value("Command"));
        Assert.Equal(@"C:\Program Files\Clip & Forge", Value("WorkingDirectory"));
        Assert.Equal("--hidden", Value("Arguments"));
        Assert.Equal(("HighestAvailable", "InteractiveToken", sid), (Value("RunLevel"), Value("LogonType"), Value("UserId")));
        Assert.Equal(("PT0S", "false", "false"), (Value("ExecutionTimeLimit"), Value("DisallowStartIfOnBatteries"), Value("StopIfGoingOnBatteries")));
        Assert.InRange(int.Parse(Value("Priority"), System.Globalization.CultureInfo.InvariantCulture), 4, 6); // normal priority
        Assert.DoesNotContain(xml.Descendants(), e => e.Name.LocalName == "Triggers");
        Assert.DoesNotContain("Arguments", AdministratorStart.TaskXml("a", "", sid), StringComparison.Ordinal);
        Assert.NotEqual(AdministratorStart.TaskName(sid, true), AdministratorStart.TaskName(sid, false));
    }
}
