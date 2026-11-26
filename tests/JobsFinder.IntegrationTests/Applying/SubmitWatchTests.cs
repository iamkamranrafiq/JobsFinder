using JobsFinder.BrowserAutomation;
using Microsoft.Playwright;

namespace JobsFinder.IntegrationTests.Applying;

/// <summary>
/// Negative controls for <see cref="SubmitWatch"/>: it does see a submit when one happens. Without these, a watch that
/// never reports anything would make the F0.3-AC4 checks pass for nothing. A plain Playwright browser, not the applier,
/// clicks here: the applier has no way to. No database is needed.
/// </summary>
[Trait("REQ", "F0.3-AC4")]
public sealed class SubmitWatchTests
{
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task SubmitWatch_SubmitClickedInAGuardedOfflinePage_IsSeen_F0_3_AC4()
    {
        await using var site = await FixtureSite.StartAsync();
        await using var browser = await OpenAsync(site, guarded: true);
        var watch = new SubmitWatch();
        await watch.AttachAsync(browser.Page, CancellationToken.None);
        await browser.Page.Context.SetOfflineAsync(true);

        // The page's own click is not the applier's, and does not count.
        await browser.Page.EvaluateAsync("() => document.querySelector('button[type=submit]').click()");
        await Task.Delay(300);
        Assert.Empty(watch.SubmitEvents);

        await browser.Page.ClickAsync("button[type=submit]");
        await browser.Page.Locator("#email").PressAsync("Enter");
        await WaitForAsync(() => watch.SubmitEvents.Count >= 2);

        Assert.Equal(1, watch.Installed);
        Assert.Contains(watch.SubmitEvents, e => e.StartsWith("click on button[type=submit]", StringComparison.Ordinal));
        Assert.Contains(watch.SubmitEvents, e => e.StartsWith("Enter in input#email", StringComparison.Ordinal));

        // The guard and the cut hide it from every request check: only the watch can tell that submit was clicked.
        Assert.Empty(watch.SubmitRequests());
        Assert.DoesNotContain(site.Hits, h => h.Path.StartsWith("/submit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SubmitWatch_SubmitClickedWithoutGuards_SeesTheRequest_F0_3_AC4()
    {
        await using var site = await FixtureSite.StartAsync();
        await using var browser = await OpenAsync(site, guarded: false);
        var watch = new SubmitWatch();
        await watch.AttachAsync(browser.Page, CancellationToken.None);

        await browser.Page.ClickAsync("button[type=submit]");
        await WaitForAsync(() => site.Hits.Any(h => h.Path == "/submit"));

        Assert.Contains(watch.SubmitEvents, e => e.StartsWith("click on button[type=submit]", StringComparison.Ordinal));
        Assert.Contains(watch.SubmitRequests(), r => r is { Method: "POST", Path: "/submit", IsNavigation: true });
        Assert.Contains(site.Hits, h => h is { Method: "POST", Path: "/submit" });
    }

    private static async Task<PlainBrowser> OpenAsync(FixtureSite site, bool guarded)
    {
        site.Pages[ApplyHost.JobPath] = FixturePages.NewBoard();
        site.Pages["/submit"] = "ok";
        var gate = EgressGate.Start(site.DialAsync);
        var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Proxy = new Proxy { Server = gate.Endpoint.ToString() },
        });
        var context = await browser.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = true });
        if (guarded)
        {
            await context.AddInitScriptAsync(Scripts.Load("page-guard.js"));
        }

        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(5000);
        await page.GotoAsync(FixtureSite.Host + ApplyHost.JobPath);
        await page.Locator("#email").WaitForAsync();
        return new PlainBrowser(gate, playwright, browser, page);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + ReportTimeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
    }

    private sealed class PlainBrowser(EgressGate gate, IPlaywright playwright, IBrowser browser, IPage page) : IAsyncDisposable
    {
        public IPage Page => page;

        public async ValueTask DisposeAsync()
        {
            await browser.CloseAsync();
            playwright.Dispose();
            await gate.DisposeAsync();
        }
    }
}
