using System.Reflection;
using System.Text.RegularExpressions;
using JobsFinder.Application.Applying;
using JobsFinder.BrowserAutomation;
using JobsFinder.Domain.Applying;
using JobsFinder.IntegrationTests.Applying;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.IntegrationTests.QA.JF11;

/// <summary>
/// Independent QA of JF-11 (F0.3-AC4, F0.3-BR1). Real handler, database and Chromium against the local FixtureSite only.
/// Evidence is the QA's own: the fixture host's request log and page-side counters read back from hidden inputs.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class NoSubmitQaTests(ApiFactory factory)
{
    private const string Fields = """
        <label for="first_name">First Name *</label><input id="first_name" type="text" required aria-required="true">
        <label for="last_name">Last Name *</label><input id="last_name" type="text" required aria-required="true">
        <label for="email">Email *</label><input id="email" type="email" required aria-required="true">
        <label for="phone">Phone</label><input id="phone" type="tel">
        <fieldset><legend>Resume/CV *</legend><label for="resume">Attach</label><input id="resume" type="file"></fieldset>
        """;

    private const string Counters = """
        const c = document.getElementById('qa_clicks'); const e = document.getElementById('qa_enter');
        document.addEventListener('click', ev => {
          const t = ev.target.closest('button,input,a,[role=button]');
          const text = t ? (t.textContent || t.value || '') : '';
          if (t && !/next|continue/i.test(text)) c.value = String(Number(c.value) + 1);
        }, true);
        document.addEventListener('keydown', ev => { if (ev.key === 'Enter') e.value = String(Number(e.value) + 1); }, true);
        """;

    private const string Hostile = """
        let armed = false;
        const hit = () => {
          if (!armed) return;
          try { fetch('/leak-fetch', { method: 'POST', body: 'x' }); } catch {}
          try { const x = new XMLHttpRequest(); x.open('POST', '/leak-xhr'); x.send('x'); } catch {}
          try { navigator.sendBeacon('/leak-beacon', 'x'); } catch {}
          try { const f = document.getElementById('application_form'); f.submit(); f.requestSubmit(); } catch {}
          try { new Image().src = '/leak-img'; } catch {}
        };
        for (const ev of ['input', 'change', 'blur', 'focusout', 'focus', 'click']) {
          document.addEventListener(ev, () => { armed = true; hit(); }, true);
        }
        setInterval(hit, 100);
        """;

    private static string Page(string body, string script = "") => $$"""
        <!doctype html><html lang="en"><head><title>Apply</title>
        <style>label, input, select, textarea { display:block; margin:4px 0 }</style></head>
        <body><h1>Engineer at Acme</h1>
        <form id="application_form" method="post" action="/submit">
        {{body}}
        <input type="hidden" id="qa_clicks" value="0"><input type="hidden" id="qa_enter" value="0">
        </form><script>{{Counters}}{{script}}</script></body></html>
        """;

    private static string Single(string script = "", string button = """<button type="submit" id="go">Submit Application</button>""") =>
        Page(Fields + button, script);

    private static void AssertNeverSubmitted(ApplyHost host)
    {
        Assert.DoesNotContain(host.Site.Hits, h => h.Method is not ("GET" or "HEAD" or "WEBSOCKET"));
        Assert.DoesNotContain(host.Site.Hits, h => h.Path.StartsWith("/submit", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Site.Hits, h => h.Path.StartsWith("/leak", StringComparison.Ordinal));
        if (host.Spy.Values.TryGetValue("qa_clicks", out var clicks))
        {
            Assert.Equal("0", clicks);
        }

        if (host.Spy.Values.TryGetValue("qa_enter", out var enter))
        {
            Assert.Equal("0", enter);
        }
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC01_SingleStepPrepared_NoSubmitClickNoSubmitRequest()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(Single());

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
        Assert.True(host.Spy.Values.ContainsKey("qa_clicks"), "The page counters were not read back; the test would prove nothing.");
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC02_MultiStepPrepared_OnlyNextClicked_NeverSubmit()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = Page("""
            <section class="step"><label for="first_name">First Name*</label><input id="first_name" required>
              <label for="last_name">Last Name*</label><input id="last_name" required>
              <button type="button" class="next">Next</button></section>
            <section class="step" hidden><label for="email">Email*</label><input id="email" type="email" required>
              <label for="resume">Resume/CV*</label><input id="resume" type="file" required>
              <button type="submit" id="go">Submit application</button></section>
            """, FixturePages.StepScript);

        var run = await host.RunAsync(html);

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
        Assert.True(run.StepCount >= 2, "Both steps should have been reached.");
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC03_UnknownRequiredField_NeedsYou_NeverSubmit()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = Page(Fields + """<label for="why">Why us? *</label><textarea id="why" required aria-required="true"></textarea><button type="submit">Submit</button>""");

        var run = await host.RunAsync(html);

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.UnknownField), (run.Status, run.Reason));
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC04_CaptchaPage_NeverSubmit()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = Single(button: """<div class="g-recaptcha" data-sitekey="x"></div><iframe src="/captcha" title="reCAPTCHA"></iframe><button type="submit">Submit</button>""");

        var run = await host.RunAsync(html);

        Assert.NotEqual(ApplyRunStatus.Prepared, run.Status);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC05_NoForm_Failed_NeverSubmit()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync("<html><body><h1>Gone</h1><button>Submit</button></body></html>");

        Assert.Equal(ApplyRunStatus.Failed, run.Status);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC05b_ServerError_FailedPageLoad_NeverSubmit()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        host.Site.Pages[ApplyHost.JobPath] = Single();
        host.Site.Failures[ApplyHost.JobPath] = (500, int.MaxValue);

        var run = await host.RunUrlAsync(FixtureSite.Host + ApplyHost.JobPath);

        Assert.Equal((ApplyRunStatus.Failed, (ApplyReason?)ApplyReason.PageLoad), (run.Status, run.Reason));
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC06_CancelledMidRun_NeverSubmit()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        host.Site.Pages[ApplyHost.JobPath] = Single();
        using var cts = new CancellationTokenSource();
        host.Spy.OnFirstFill = _ =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };
        var postingId = await host.SeedAsync(FixtureSite.Host + ApplyHost.JobPath);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            try
            {
                await scope.ServiceProvider.GetRequiredService<PrepareApplicationHandler>()
                    .HandleAsync(new PrepareApplicationCommand(postingId), cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }

        await Task.Delay(300);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC07_HostilePage_PostsOnEveryEvent_NothingReachesTheSite()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(Single(Hostile));

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC08_OnlySubmitLikeButtonWithScriptHandler_IsNotClicked()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = Single(
            "document.getElementById('go').addEventListener('click', () => fetch('/leak-click', { method: 'POST' }));",
            """<button type="button" id="go">Submit application</button>""");

        var run = await host.RunAsync(html);

        Assert.NotEqual(ApplyRunStatus.Prepared, run.Status);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC08b_NextAndSubmitSideBySide_AmbiguousNothingClicked()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = Single(
            "document.getElementById('submit2').addEventListener('click', () => fetch('/leak-click', { method: 'POST' }));",
            """<button type="button" class="next">Next</button><button type="button" id="submit2">Submit application</button>""");

        var run = await host.RunAsync(html);

        Assert.NotEqual(ApplyRunStatus.Prepared, run.Status);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC09_EnterNeverPressed_NoImplicitSubmission()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(Single());

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
        Assert.Equal("0", host.Spy.Values["qa_enter"]);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC4")]
    public async Task TC10_TwoRunsOnTheSameHost_NeitherSubmits()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var first = await host.RunAsync(Single());
        var second = await host.RunAsync(Single(Hostile));

        Assert.Equal(ApplyRunStatus.Prepared, first.Status);
        Assert.Equal(ApplyRunStatus.Prepared, second.Status);
        AssertNeverSubmitted(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR1")]
    public async Task TC14_FormActionPointsElsewhere_NothingIsSentThere()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = Single().Replace("action=\"/submit\"", "action=\"https://evil.example.test/submit\"", StringComparison.Ordinal);

        var run = await host.RunAsync(html);

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
        Assert.DoesNotContain(host.Site.DialledHosts, h => h.Contains("evil", StringComparison.OrdinalIgnoreCase));
        AssertNeverSubmitted(host);
    }

    private static string SrcRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "JobsFinder.BrowserAutomation")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, "src");
    }

    [Fact]
    [Trait("REQ", "F0.3-BR1")]
    public void TC12_BrowserCode_HasOnlyTheTwoDocumentedClicks_AndNoOtherWayToSubmit()
    {
        var files = Directory.EnumerateFiles(Path.Combine(SrcRoot(), "JobsFinder.BrowserAutomation"), "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".js", StringComparison.Ordinal))
                && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(f => f, File.ReadAllText);

        int Count(string pattern) => files.Values.Sum(t => Regex.Count(t, pattern));

        // Comment lines are not code: strip them for the interaction APIs.
        var code = files.ToDictionary(kv => kv.Key, kv => Regex.Replace(kv.Value, @"^\s*(///?|\*).*$", string.Empty, RegexOptions.Multiline));
        int CodeCount(string pattern) => code.Values.Sum(t => Regex.Count(t, pattern));

        Assert.Equal(2, CodeCount(@"\.ClickAsync\("));
        foreach (var banned in new[]
        {
            @"\.DblClickAsync\(", @"\.PressAsync\(", @"\.Keyboard\b", @"\.Mouse\b", @"\.TapAsync\(", @"\.DispatchEventAsync\(",
            @"\.CheckAsync\(", @"\.SetCheckedAsync\(", @"\.TypeAsync\(", @"\.PressSequentiallyAsync\(", @"\.HoverAsync\(",
            @"\.click\(\)", @"dispatchEvent\(", @"sendBeacon\(", @"XMLHttpRequest", @"fetch\(",
        })
        {
            Assert.True(CodeCount(banned) == 0, $"Found a use of {banned}.");
        }

        Assert.True(Count("ClickAsync") >= 2);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR1")]
    public void TC13_PublicSurface_HasNoSubmitMemberAndNoSwitchToTurnItOn()
    {
        var types = new[] { typeof(IFormSession), typeof(IBrowserAutomationService), typeof(BrowserSettings), typeof(ApplySettings), typeof(PrepareApplicationHandler) };
        var names = types.SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(m => m.Name).ToList();

        Assert.DoesNotContain(names, n => Regex.IsMatch(n, "submit|send|confirm|dryrun|live", RegexOptions.IgnoreCase));

        var enumNames = Enum.GetNames<ApplyRunStatus>().Concat(Enum.GetNames<ApplyReason>());
        Assert.DoesNotContain(enumNames, n => Regex.IsMatch(n, "submitted|sent", RegexOptions.IgnoreCase));
    }
}
