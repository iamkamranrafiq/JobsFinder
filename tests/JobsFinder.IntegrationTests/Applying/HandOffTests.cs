using JobsFinder.Application.Applying;
using JobsFinder.Domain.Applying;

namespace JobsFinder.IntegrationTests.Applying;

/// <summary>
/// F0.3-AC2, AC3 and BR3 with a real Chromium and PostgreSQL, on local fixture pages only. The CAPTCHA vendors' host
/// names in these pages cannot be reached: the gate refuses them, and every test checks that none was dialled.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class HandOffTests(ApiFactory factory)
{
    private const string LlamaQuestion = "How many llamas can you juggle?*";

    /// <summary>A checkbox widget as the vendors draw one, which counts every event that reaches it.</summary>
    private const string CountingWidget =
        """
        <div class="g-recaptcha" data-sitekey="test-site-key" id="widget">
          <input type="checkbox" id="robot" aria-label="I'm not a robot">
          <textarea name="g-recaptcha-response" id="g-recaptcha-response" style="display: none"></textarea>
        </div>
        <input type="hidden" id="captcha-events" value="0">
        """;

    private const string CountingScript =
        """
        const widget = document.getElementById('widget');
        for (const type of ['click', 'mousedown', 'pointerdown', 'focusin', 'input', 'change', 'keydown']) {
          widget.addEventListener(type, () => {
            const counter = document.getElementById('captcha-events');
            counter.value = String(Number(counter.value) + 1);
          }, true);
        }
        """;

    public static TheoryData<string, string> CaptchaKinds => new()
    {
        { "reCAPTCHA v2 in the form", """<div class="g-recaptcha" data-sitekey="k"></div><script async src="https://www.google.com/recaptcha/api.js"></script>""" },
        { "invisible reCAPTCHA badge after the form", "AFTER:<div class=\"grecaptcha-badge\" style=\"visibility: hidden\"></div>" },
        { "reCAPTCHA Enterprise script only", "AFTER:<script async src=\"https://www.google.com/recaptcha/enterprise.js?render=k\"></script>" },
        { "hCaptcha", """<div class="h-captcha" data-sitekey="k"></div><script async src="https://js.hcaptcha.com/1/api.js"></script>""" },
        { "Cloudflare Turnstile", """<div class="cf-turnstile" data-sitekey="k"></div><script async src="https://challenges.cloudflare.com/turnstile/v0/api.js"></script>""" },
        { "response field only", """<textarea name="h-captcha-response" style="display: none"></textarea>""" },
        { "frame titled captcha", """<iframe title="Security CAPTCHA" src="/widget" width="300" height="80"></iframe>""" },
        { "in an open shadow root", "SCRIPT:const host = document.createElement('div'); document.getElementById('application-form').append(host); host.attachShadow({ mode: 'open' }).innerHTML = '<div class=\"cf-turnstile\" data-sitekey=\"k\"></div>';" },
    };

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task HandleAsync_RequiredFieldWithoutEvidence_NeedsYouWithLabelStored_F0_3_AC2()
    {
        await using var host = await ApplyHost.StartAsync(factory);

        var run = await host.RunAsync(FixturePages.NewBoard($"""<div><label for="q">{LlamaQuestion}</label><input id="q" required></div>"""));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.UnknownField), (run.Status, run.Reason));
        var stored = await host.StoredAsync(run.Id);
        Assert.NotNull(stored);
        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.UnknownField), (stored.Status, stored.Reason));
        var open = Assert.Single(stored.Fields, f => f is { Required: true, Outcome: ApplyFieldOutcome.NeedsHuman });
        Assert.Equal((LlamaQuestion, 1), (open.Label, open.Step));
        Assert.Equal(stored.Fields, run.Fields);
        Assert.Equal(string.Empty, host.Spy.Values["q"]);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task HandleAsync_UnknownRequiredFieldOnStepTwo_RecordsLabelAndStep_F0_3_AC2()
    {
        await using var host = await ApplyHost.StartAsync(factory);

        var run = await host.RunAsync(FixturePages.CvOnStepOne("""<button type="button" class="next">Next</button>"""));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.UnknownField, 2), (run.Status, run.Reason, run.StepCount));
        var open = Assert.Single(run.Fields, f => f is { Required: true, Outcome: ApplyFieldOutcome.NeedsHuman });
        Assert.Equal((LlamaQuestion, 2), (open.Label, open.Step));
        Assert.Equal(string.Empty, host.Spy.Values["q"]);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task HandleAsync_UnlabelledRequiredField_IsRecordedAsNoLabel_F0_3_AC2()
    {
        await using var host = await ApplyHost.StartAsync(factory);

        var run = await host.RunAsync(FixturePages.NewBoard("""<div><input id="mystery" required></div>"""));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.UnknownField), (run.Status, run.Reason));
        var open = Assert.Single(run.Fields, f => f is { Required: true, Outcome: ApplyFieldOutcome.NeedsHuman });
        Assert.Equal(FormText.NoLabel, open.Label);
        Assert.DoesNotContain(run.Fields, f => f.Label.Length == 0);
        Assert.Equal(string.Empty, host.Spy.Values["mystery"]);
    }

    [Theory]
    [MemberData(nameof(CaptchaKinds))]
    [Trait("REQ", "F0.3-AC3")]
    public async Task HandleAsync_CaptchaOnThePage_NeedsYouCaptchaAndNothingTouched_F0_3_AC3(string kind, string markup)
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var page = markup switch
        {
            _ when markup.StartsWith("AFTER:", StringComparison.Ordinal) =>
                FixturePages.NewBoard().Replace("</form>", "</form>" + markup["AFTER:".Length..], StringComparison.Ordinal),
            _ when markup.StartsWith("SCRIPT:", StringComparison.Ordinal) => FixturePages.NewBoard(script: markup["SCRIPT:".Length..]),
            _ => FixturePages.NewBoard(markup),
        };

        var run = await host.RunAsync(page);

        Assert.True((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.Captcha) == (run.Status, run.Reason), $"{kind}: {run.Status} ({run.Reason})");
        AssertNothingTouched(host, run);
        Assert.Equal([1], (await host.ScreenshotsAsync(run.Id)).Select(s => s.Step));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task HandleAsync_CaptchaWidget_IsNeverTouched_F0_3_AC3()
    {
        await using var host = await ApplyHost.StartAsync(factory);

        var run = await host.RunAsync(FixturePages.NewBoard(CountingWidget, CountingScript));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.Captcha), (run.Status, run.Reason));
        AssertNothingTouched(host, run);
        Assert.Equal("0", host.Spy.Values["captcha-events"]);
        Assert.Equal(string.Empty, host.Spy.Values["robot"]);
        Assert.Equal(string.Empty, host.Spy.Values["g-recaptcha-response"]);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task HandleAsync_CaptchaInsertedAfterFilling_KeepsTheAnswersAndStopsBeforeNext_F0_3_AC3()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        const string Insert =
            """
            document.getElementById('first_name').addEventListener('input', () => {
              const captcha = document.createElement('div');
              captcha.className = 'g-recaptcha';
              captcha.dataset.sitekey = 'k';
              document.querySelector('.step').append(captcha);
            }, { once: true });
            """;

        var run = await host.RunAsync(FixturePages.MultiStep(script: FixturePages.StepScript + Insert));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.Captcha, 1), (run.Status, run.Reason, run.StepCount));
        Assert.Equal("Zelda", host.Spy.Values["first_name"]);

        // Step 2 was never reached.
        Assert.Equal(string.Empty, host.Spy.Values["email"]);
        Assert.Equal(string.Empty, host.Spy.Values["resume"]);
        Assert.Equal([1], (await host.ScreenshotsAsync(run.Id)).Select(s => s.Step));
        AssertNoCaptchaHostDialled(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task HandleAsync_CaptchaOnStepTwo_KeepsStepOneAndNeedsYouCaptcha_F0_3_AC3()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        const string OnNext =
            """
            document.querySelector('.next').addEventListener('click', () => {
              const captcha = document.createElement('div');
              captcha.className = 'h-captcha';
              captcha.dataset.sitekey = 'k';
              document.querySelectorAll('.step')[1].append(captcha);
            });
            """;

        var run = await host.RunAsync(FixturePages.MultiStep(script: FixturePages.StepScript + OnNext));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.Captcha, 2), (run.Status, run.Reason, run.StepCount));
        Assert.Equal([1, 1], run.Fields.Select(f => f.Step));
        Assert.All(run.Fields, f => Assert.Equal(ApplyFieldOutcome.Filled, f.Outcome));
        Assert.Equal(string.Empty, host.Spy.Values["email"]);
        Assert.Equal(string.Empty, host.Spy.Values["resume"]);
        Assert.Equal([1, 2], (await host.ScreenshotsAsync(run.Id)).Select(s => s.Step));
        AssertNoCaptchaHostDialled(host);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(503)]
    [InlineData(200)]
    [Trait("REQ", "F0.3-AC3")]
    public async Task HandleAsync_ChallengePageWithoutForm_NeedsYouCaptchaWithoutRetry_F0_3_AC3(int status)
    {
        await using var host = await ApplyHost.StartAsync(factory);
        host.Site.Statuses[ApplyHost.JobPath] = status;

        var run = await host.RunAsync(FixturePages.Page(
            """
            <h1>Just a moment...</h1><p>Checking that you are a person.</p>
            <div class="cf-turnstile" data-sitekey="k"></div>
            <script async src="https://challenges.cloudflare.com/turnstile/v0/api.js"></script>
            """));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.Captcha, 0), (run.Status, run.Reason, run.StepCount));
        Assert.Equal(1, host.Spy.OpenCalls);
        Assert.Empty(run.Fields);
        Assert.Empty(await host.ScreenshotsAsync(run.Id));
        AssertNoCaptchaHostDialled(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task HandleAsync_PageOnlyMentionsRecaptcha_IsNotACaptcha_F0_3_AC3()
    {
        await using var host = await ApplyHost.StartAsync(factory);

        var run = await host.RunAsync(FixturePages.NewBoard(
            """<p>This site is protected by reCAPTCHA and the Google Privacy Policy and Terms of Service apply.</p>"""));

        Assert.Equal((ApplyRunStatus.Prepared, (ApplyReason?)null), (run.Status, run.Reason));
    }

    [Fact]
    [Trait("REQ", "F0.3-BR3")]
    public async Task HandleAsync_SignInPageWithoutForm_NeedsYouLoginWall_F0_3_BR3()
    {
        await using var host = await ApplyHost.StartAsync(factory);

        var run = await host.RunAsync(FixturePages.Page(
            """
            <h1>Sign in to continue</h1>
            <form id="login" method="post" action="/submit">
              <label for="user">Email</label><input id="user" type="email">
              <label for="pass">Password</label><input id="pass" type="password">
              <button type="submit">Sign in</button>
            </form>
            """));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.LoginWall, 0), (run.Status, run.Reason, run.StepCount));
        Assert.Equal(1, host.Spy.OpenCalls);
        Assert.Empty(host.Spy.Typed);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR3")]
    public async Task HandleAsync_PasswordFieldInTheForm_NeedsYouLoginWallAndNothingTouched_F0_3_BR3()
    {
        await using var host = await ApplyHost.StartAsync(factory);

        var run = await host.RunAsync(FixturePages.NewBoard(
            """<div><label for="pw">Create a password*</label><input id="pw" type="password" required></div>"""));

        Assert.Equal((ApplyRunStatus.NeedsYou, (ApplyReason?)ApplyReason.LoginWall), (run.Status, run.Reason));
        AssertNothingTouched(host, run);
        Assert.Equal(string.Empty, host.Spy.Values["pw"]);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR3")]
    public async Task HandleAsync_HiddenPasswordOrAutofillLink_IsNotALoginWall_F0_3_BR3()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var page = FixturePages.NewBoard()
            .Replace("<form", """<a href="/sign_in">Autofill with MyGreenhouse</a><form""", StringComparison.Ordinal)
            .Replace("</form>", """</form><input type="password" name="trap" style="display: none">""", StringComparison.Ordinal);

        var run = await host.RunAsync(page);

        Assert.Equal((ApplyRunStatus.Prepared, (ApplyReason?)null), (run.Status, run.Reason));
    }

    /// <summary>F0.3-AC3: on a page with a hand-off nothing is typed, chosen, attached or clicked.</summary>
    private static void AssertNothingTouched(ApplyHost host, ApplyRunDto run)
    {
        Assert.Empty(host.Spy.Typed);
        Assert.Empty(run.Fields);
        Assert.False(run.CvAttached);
        foreach (var id in new[] { "first_name", "last_name", "email", "phone", "resume", "linkedin" })
        {
            Assert.Equal(string.Empty, host.Spy.Values[id]);
        }

        AssertNoCaptchaHostDialled(host);
    }

    /// <summary>Only the fixture board was ever connected to: no CAPTCHA script, frame or check left the machine.</summary>
    private static void AssertNoCaptchaHostDialled(ApplyHost host) =>
        Assert.All(host.Site.DialledHosts, h => Assert.EndsWith(".greenhouse.io", h, StringComparison.OrdinalIgnoreCase));
}
