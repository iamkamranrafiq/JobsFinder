using JobsFinder.Application.Applying;
using JobsFinder.Domain.Applying;
using JobsFinder.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.Applying;

/// <summary>
/// F0.3-AC4: in every way a DryRun can end, the submit control is never clicked and no submit request is sent. Every page
/// here has a real form that posts to /submit and a submit button, so there is something to click. The pages are benign:
/// any request they try after the form is handed out could only come from the applier.
/// ApplyHost adds its own checks on disposal: nothing but GET/HEAD reached the site and nothing reached /submit, during the
/// whole run and all its retries, and the watch saw no submit click.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("REQ", "F0.3-AC4")]
public sealed class NeverSubmitsTests(ApiFactory factory)
{
    private const string UnknownQuestion =
        """<div><label for="colour">Favourite colour*</label><input id="colour" type="text" aria-required="true"></div>""";

    public static TheoryData<string> Outcomes => new(
    [
        "Prepared",
        "Prepared, multi-step",
        "NeedsYou(UnknownField)",
        "NeedsYou(CvNotAttached)",
        "NeedsYou(Captcha)",
        "NeedsYou(LoginWall)",
        "Failed(PageLoad)",
        "Failed(UrlNotAllowed)",
        "Failed(FormNotRecognised)",
        "Failed(StepNotReached)",
        "Failed(Screenshot)",
        "Failed(TimedOut)",
        "Failed(BrowserError)",
        "Cancelled",
    ]);

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task HandleAsync_AnyOutcome_NeverClicksSubmitAndSendsNoSubmitRequest_F0_3_AC4(string outcome)
    {
        await using var host = await ApplyHost.StartAsync(factory, SettingsFor(outcome));
        var (page, expected, handsOutAForm) = Arrange(outcome, host);

        if (outcome == "Cancelled")
        {
            await RunCancelledAsync(host, page);
        }
        else
        {
            var run = await host.RunAsync(page);
            Assert.Equal(expected, (run.Status, run.Reason));
        }

        var watch = host.Spy.Watch;
        Assert.Equal(watch.Sessions, watch.Installed);
        if (handsOutAForm)
        {
            // The watch was there while the applier had the form.
            Assert.True(watch.Sessions >= 1, "The form was never handed out, so this row tests nothing.");
        }
        else
        {
            // The page with its submit button reached the browser, which then gave up on it.
            Assert.Contains(host.Site.Hits, h => h.Path == ApplyHost.JobPath);
        }

        Assert.Empty(watch.SubmitEvents);
        Assert.Empty(watch.SubmitRequests());
        Assert.DoesNotContain(host.Site.Hits, h => h.Method is not ("GET" or "HEAD"));
        Assert.DoesNotContain(host.Site.Hits, h => h.Path.StartsWith("/submit", StringComparison.Ordinal));
    }

    private static ApplySettings? SettingsFor(string outcome) => outcome == "Failed(TimedOut)"
        ? new ApplySettings
        {
            // The page never comes to rest, and the budget ends before the wait for rest would. Opening alone can take
            // several seconds on a slow host, and the form must be handed out before the budget ends.
            Budget = TimeSpan.FromSeconds(15),
            RetryDelays = [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20)],
            QuietTime = TimeSpan.FromMilliseconds(600),
            MaxSettleTime = TimeSpan.FromSeconds(60),
        }
        : null;

    private static (string Page, (ApplyRunStatus, ApplyReason?) Expected, bool HandsOutAForm) Arrange(string outcome, ApplyHost host)
    {
        switch (outcome)
        {
            case "Prepared":
                return (FixturePages.NewBoard(), (ApplyRunStatus.Prepared, null), true);
            case "Prepared, multi-step":
                return (FixturePages.MultiStep(), (ApplyRunStatus.Prepared, null), true);
            case "NeedsYou(UnknownField)":
                return (FixturePages.NewBoard(UnknownQuestion), (ApplyRunStatus.NeedsYou, ApplyReason.UnknownField), true);
            case "NeedsYou(CvNotAttached)":
                // Everything asked is answered, but there is nowhere to put the CV.
                return (
                    FixturePages.Page(
                        $"""<form id="application-form" method="post" action="/submit"><label for="email">Email</label><input id="email">{FixturePages.Submit}</form>"""),
                    (ApplyRunStatus.NeedsYou, ApplyReason.CvNotAttached),
                    true);
            case "NeedsYou(Captcha)":
                // JF-10: the form is handed out, and nothing on it is touched.
                return (
                    FixturePages.NewBoard("""<div class="g-recaptcha" data-sitekey="k"></div>"""),
                    (ApplyRunStatus.NeedsYou, ApplyReason.Captcha),
                    true);
            case "NeedsYou(LoginWall)":
                // JF-10: a sign-in page with its own submit button; no form is handed out.
                return (
                    FixturePages.Page(
                        $"""<form id="login" method="post" action="/submit"><label for="pass">Password</label><input id="pass" type="password">{FixturePages.Submit}</form>"""),
                    (ApplyRunStatus.NeedsYou, ApplyReason.LoginWall),
                    false);
            case "Failed(PageLoad)":
                // The form is drawn, but the page answered 500 on every attempt.
                host.Site.Statuses[ApplyHost.JobPath] = 500;
                return (FixturePages.NewBoard(), (ApplyRunStatus.Failed, ApplyReason.PageLoad), false);
            case "Failed(UrlNotAllowed)":
                host.Site.Redirects[ApplyHost.JobPath] = "https://www.greenhouse.io/elsewhere";
                host.Site.Pages["/elsewhere"] = FixturePages.NewBoard();
                return (FixturePages.NewBoard(), (ApplyRunStatus.Failed, ApplyReason.UrlNotAllowed), false);
            case "Failed(FormNotRecognised)":
                var many = string.Concat(Enumerable.Range(0, 101).Select(i => $"<div><label for=\"x{i}\">Extra {i}</label><input id=\"x{i}\"></div>"));
                return (FixturePages.NewBoard(many), (ApplyRunStatus.Failed, ApplyReason.FormNotRecognised), true);
            case "Failed(StepNotReached)":
                // "Next" beside submit: the way on is unclear, and no field is left open to explain it.
                return (
                    FixturePages.NewBoard("""<button type="button">Next</button>"""),
                    (ApplyRunStatus.Failed, ApplyReason.StepNotReached),
                    true);
            case "Failed(Screenshot)":
                return (
                    FixturePages.NewBoard().Replace("</form>", "</form><div style=\"height: 17000px\"></div>", StringComparison.Ordinal),
                    (ApplyRunStatus.Failed, ApplyReason.Screenshot),
                    true);
            case "Failed(TimedOut)":
                return (
                    FixturePages.NewBoard(
                        """<div><label for="colour">Favourite colour</label><input id="colour" type="text"></div>""",
                        // A count, not a toggle: two readings far apart on a slow host must not see the same value by chance.
                        "document.getElementById('email').addEventListener('input', () => { const c = document.getElementById('colour'); let n = 0; setInterval(() => { c.value = `blue ${n++}`; }, 100); }, { once: true });"),
                    (ApplyRunStatus.Failed, ApplyReason.TimedOut),
                    true);
            case "Failed(BrowserError)":
                host.Spy.OnFirstFill = page => page.CloseAsync();
                return (FixturePages.NewBoard(), (ApplyRunStatus.Failed, ApplyReason.BrowserError), true);
            case "Cancelled":
                return (FixturePages.NewBoard(), default, true);
            default:
                throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null);
        }
    }

    /// <summary>The caller gives up as the first value is typed. Nothing is stored.</summary>
    private static async Task RunCancelledAsync(ApplyHost host, string page)
    {
        host.Site.Pages[ApplyHost.JobPath] = page;
        var postingId = await host.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);
        using var cancel = new CancellationTokenSource();
        host.Spy.OnFirstFill = _ =>
        {
            cancel.Cancel();
            return Task.CompletedTask;
        };
        await using var scope = host.Services.CreateAsyncScope();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.ServiceProvider.GetRequiredService<PrepareApplicationHandler>()
                .HandleAsync(new PrepareApplicationCommand(postingId), cancel.Token));

        await Task.Delay(300);
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().ApplyRuns.AnyAsync(r => r.JobPostingId == postingId));
    }
}
