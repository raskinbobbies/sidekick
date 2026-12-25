using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace Sidekick.Tests;

public class NavigationTests
{
    private static readonly ThreadRow First = new("Polish the editor", "Notes", "Working", true);
    private static readonly ThreadRow Second = new("Review the footer", "Website", "Done");
    private static readonly ThreadRow Third = new("Export a notebook", "Notes", "No status");

    [Fact]
    public void CyclingUsesTheWholeSidebarAndWrapsInBothDirections()
    {
        ThreadRow[] rows = [First, Second, Third];
        Assert.Equal(1, Sidebar.Choose(rows, 1, null, null));
        Assert.Equal(2, Sidebar.Choose(rows, -1, null, null));
        rows[0] = First with { Active = false };
        rows[2] = Third with { Active = true };
        Assert.Equal(0, Sidebar.Choose(rows, 1, null, null));
        Assert.Equal(1, Sidebar.Choose(rows, -1, null, null));
    }

    [Fact]
    public void AmbiguousOrAbsentRowsCannotRedirectNavigation()
    {
        ThreadRow[] duplicates = [First, Second, Second with { Status = "Input" }];
        Assert.Throws<InvalidOperationException>(() => Sidebar.Choose(duplicates, 0, Second.Key, null));
        Assert.Throws<InvalidOperationException>(() => Sidebar.Choose(duplicates, 0, Third.Key, null));
        Assert.Throws<InvalidOperationException>(() => Sidebar.Choose([Second, Third], 1, null, null));
    }

    [Theory]
    [InlineData("Input", true)]
    [InlineData("Needs you", true)]
    [InlineData("Approval", true)]
    [InlineData("Failed", true)]
    [InlineData("Working", false)]
    [InlineData("Waiting", false)]
    [InlineData("Done", false)]
    public void StatusDoesNotChangeThreadIdentity(string state, bool important)
    {
        var row = ThreadRow.Parse($"Export, import and save, {state}, Notes", true);
        Assert.Equal("Export, import and save", row.Title);
        Assert.Equal("Notes", row.Project);
        Assert.Equal(important, row.NeedsAttention);
        Assert.Equal(ThreadRow.Parse("Export, import and save, Notes", false).Key, row.Key);
    }

    [Fact]
    public void HeldKeysNeverRepeatOrFireOnFocusEntry()
    {
        var events = new List<Signal>();
        var edges = new AssistEdges();
        void Send(Signal signal, nint value) => events.Add(signal);
        void Sample(bool next, bool previous) =>
            edges.Sample(true, false, false, null, 0, Send, next, previous);

        Sample(true, false);
        Sample(false, false);
        Sample(true, false);
        Sample(true, false);
        Sample(false, false);
        Sample(false, true);
        Sample(false, true);
        Sample(false, false);
        Sample(true, true);
        Assert.Equal(new[] { Signal.NextKey, Signal.PreviousKey }, events);
    }

    [Fact]
    public void SwitchingNeverSendsAnActiveMicTest()
    {
        var run = new DryRun();
        run.Enable(true, 0);
        run.Input(Gesture.Toggle, 1, 1, false);
        run.Input(Gesture.Next, 600, 1, false);
        run.Input(Gesture.Previous, 900, 1, false);
        Assert.True(run.Listening);
        Assert.Equal(0, run.Sends);
    }

    [Fact]
    public void DiscussionPrefersOneExactTitleAndRejectsAmbiguousReferences()
    {
        ThreadRow[] rows = [First, Second, Third];
        Assert.Equal(Second.Key, Discussion.MatchName("How is the website doing?", rows));
        Assert.Equal(First.Key, Discussion.MatchName("In Notes, polish the editor.", rows));
        Assert.Null(Discussion.MatchName("Check Notes", rows));
        Assert.Null(Discussion.MatchName("Review the footer and export a notebook", rows));
        Assert.Null(Discussion.MatchName("Check Notes", [First, First]));
        Assert.Null(Discussion.MatchName("Websites", rows));
    }

    [Fact]
    public async Task ALocalLinkWinsButForeignOrMultipleLinksNeverSwitch()
    {
        string env = Guid.NewGuid().ToString();
        string id = Guid.NewGuid().ToString();
        string link = $"https://app.t3.codes/threads/{env}/{id}";
        ThreadRow[] rows = [First, Second with { Id = id, EnvironmentId = env }];
        Assert.Equal(Second.Key, await Discussion.Resolve($"{First.Title} [{Second.Title}]({link})", env, rows, default));
        Assert.Null(await Discussion.Resolve(link, Guid.NewGuid().ToString(), rows, default));
        Assert.Null(await Discussion.Resolve($"{link} {link.Replace(id, Guid.NewGuid().ToString())}", env, rows, default));
        Assert.Null(Discussion.ParseLink(link + "?prompt=test"));
        Assert.Null(Discussion.ParseLink(link.Replace("app.t3.codes", "example.org")));
    }

    [Fact]
    public void DiscussionHasPriorityAndManualNavigationHoldsForTwentySeconds()
    {
        var follow = new FollowPolicy();
        follow.Offer("old alert", false, 1);
        follow.Manual(100);
        follow.Offer("discussion", true, 200);
        follow.Offer("new alert", false, 300);
        Assert.Null(follow.Take(20099, true));
        Assert.Null(follow.Take(20100, false));
        Assert.Equal("discussion", follow.Take(20101, true)?.Key);
        Assert.Null(follow.Take(41000, true));
    }

    [Fact]
    public void DeferredRequestsExpireOrAreCancelled()
    {
        var follow = new FollowPolicy();
        follow.Offer("approval", false, 1);
        Assert.Null(follow.Take(90001, true));
        follow.Offer("discussion", true, 90002);
        follow.Reset();
        Assert.Null(follow.Take(90003, true));
    }

    [Fact]
    public void BaselineIsQuietAndAnImportantChangeWinsOverCompletion()
    {
        var feed = new Attention();
        Assert.Null(feed.Observe([First, Second, Third]));
        Assert.Empty(feed.Inbox);
        ThreadRow[] updates = [First with { Status = "Done" }, Second, Third with { Status = "Approval" }];
        Assert.Equal(Third.Key, feed.Observe(updates)?.Key);
        Assert.Null(feed.Observe(updates));
        Assert.Equal(2, feed.Inbox.Count);
    }

    [Fact]
    public void PendingRequestsAreVisibleButNotReplayedOnConnect()
    {
        var feed = new Attention();
        var blocked = First with { Status = "Input" };
        Assert.Null(feed.Observe([blocked]));
        Assert.Single(feed.Inbox);
        Assert.Null(feed.Observe([blocked]));
        Assert.Single(feed.Inbox);
    }

    [Fact]
    public void InboxRetainsOnlyTheLatestFiftyEvents()
    {
        var feed = new Attention();
        for (int i = 0; i < 64; i++)
            feed.Observe([First with { Status = "Failed", Run = i.ToString() }]);
        Assert.Equal(50, feed.Inbox.Count);
        Assert.Equal("63", feed.Inbox[0].Row.Run);
    }

    [Fact]
    public void ReadOnlyAdapterRejectsChildAndArchivedRowsAndHonorsPendingRequests()
    {
        static ThreadRow? Decode(object o) => T3Monitor.Decode(JsonSerializer.SerializeToElement(o), "Notes", "local");
        Assert.Null(Decode(new { threadId = "child", parentThreadId = "root" }));
        Assert.Null(Decode(new { threadId = "old", archived = true }));
        var row = Decode(new { threadId = "root", status = "running", pendingRequestCount = 1 });
        Assert.True(row!.NeedsAttention);
        Assert.Equal("local/root", row.Identity);
    }
}
