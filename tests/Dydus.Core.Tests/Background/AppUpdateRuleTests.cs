using Dydus.Core.Background;
using Dydus.Core.Logging;

namespace Dydus.Core.Tests.Background;

public class AppUpdateRuleTests
{
    private static AppVersion V(string text) => AppVersion.Parse(text)!;

    [Theory]
    [InlineData("0.7.3", "0.7.2", null)]
    [InlineData("0.7.2", "0.7.2-beta.1", null)]
    [InlineData("0.7.4", "0.7.2", "0.7.3")]
    [InlineData("0.7.3", "0.7.2", "0.7.1")]
    [InlineData("0.7.3", "0.7.2", "not a version")]
    public void Line_Shown(string latest, string running, string? closed) =>
        Assert.True(AppUpdateRule.ShowsLine(V(latest), V(running), closed));

    [Theory]
    [InlineData("0.7.2", "0.7.2", null)]
    [InlineData("0.7.1", "0.7.2", null)]
    [InlineData("0.7.3", "0.7.2", "0.7.3")]
    [InlineData("0.7.3", "0.7.2", "0.8.0")]
    public void Line_NotShown(string latest, string running, string? closed) =>
        Assert.False(AppUpdateRule.ShowsLine(V(latest), V(running), closed));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    public void Outcome_NoUpdateWasStarted(string? updatingTo) =>
        Assert.Null(AppUpdateRule.Outcome(updatingTo, V("0.7.2")));

    [Theory]
    [InlineData("0.7.3")]
    [InlineData("0.7.4")]
    public void Outcome_WentIn_NamesTheRunningVersion(string running) =>
        Assert.Equal(new AppUpdateOutcome(V(running), Installed: true), AppUpdateRule.Outcome("0.7.3", V(running)));

    [Fact]
    public void Outcome_DidNotGoIn_NamesTheMissingVersion() =>
        Assert.Equal(new AppUpdateOutcome(V("0.7.3"), Installed: false), AppUpdateRule.Outcome("0.7.3", V("0.7.2")));

    [Fact]
    public void Ending_OfAnUpdate_IsItsOutcome()
    {
        static (LogResult, string)? Ending(AppUpdateOutcome? outcome, string running) =>
            AppUpdateRule.Ending(LogKind.AppUpdate, outcome, V("0.8.1"), V(running), installedApp: true);

        Assert.Equal((LogResult.Succeeded, "DYDUŚ 0.8.2 was opened, the update went in"), Ending(new AppUpdateOutcome(V("0.8.2"), Installed: true), "0.8.2"));
        Assert.Equal((LogResult.Failed, "DYDUŚ 0.8.1 was opened, the update to 0.8.2 did not go in"), Ending(new AppUpdateOutcome(V("0.8.2"), Installed: false), "0.8.1"));
        Assert.Null(Ending(null, "0.8.2"));
    }

    [Theory]
    [InlineData("0.8.1", "0.8.2", true, LogResult.Succeeded)]
    [InlineData("0.8.1", "0.8.1", true, LogResult.Succeeded)]
    [InlineData(null, "0.8.1", true, LogResult.Succeeded)]
    [InlineData("0.8.1", "0.7.0", true, LogResult.Failed)] // An older one that was installed before.
    [InlineData("0.8.1", "0.8.1", false, LogResult.Failed)] // The portable one again.
    public void Ending_OfAnInstall_IsWhichAppOpensNext(string? before, string running, bool installedApp, LogResult expected) =>
        Assert.Equal(expected, AppUpdateRule.Ending(LogKind.AppInstall, null, AppVersion.Parse(before), V(running), installedApp)!.Value.Result);
}
