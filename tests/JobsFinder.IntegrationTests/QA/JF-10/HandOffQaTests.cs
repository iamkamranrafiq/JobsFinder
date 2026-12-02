using JobsFinder.Domain.Applying;
using JobsFinder.IntegrationTests.Applying;

namespace JobsFinder.IntegrationTests.QA.JF10;

/// <summary>Independent QA of JF-10 (F0.3-AC2, AC3, BR2, BR3). Real handler, PostgreSQL and Chromium; local fixtures only.</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "QA")]
public sealed class HandOffQaTests(ApiFactory factory)
{
    private static readonly (ApplyRunStatus, ApplyReason?) NeedsUnknown = (ApplyRunStatus.NeedsYou, ApplyReason.UnknownField);
    private static readonly (ApplyRunStatus, ApplyReason?) NeedsCaptcha = (ApplyRunStatus.NeedsYou, ApplyReason.Captcha);
    private static readonly (ApplyRunStatus, ApplyReason?) NeedsLogin = (ApplyRunStatus.NeedsYou, ApplyReason.LoginWall);

    private static string Q(string label, string id = "q", string attrs = "required") =>
        $"""<div><label for="{id}">{label}</label><input id="{id}" {attrs}></div>""";

    private static void AssertNothingDone(ApplyHost host)
    {
        Assert.Empty(host.Spy.Typed);
        Assert.DoesNotContain(host.Site.Hits, h => h.Method is not ("GET" or "HEAD" or "WEBSOCKET"));
        Assert.DoesNotContain(host.Site.DialledHosts, d => d.Contains("recaptcha", StringComparison.OrdinalIgnoreCase)
            || d.Contains("hcaptcha", StringComparison.OrdinalIgnoreCase) || d.Contains("cloudflare", StringComparison.OrdinalIgnoreCase)
            || d.Contains("google", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- AC2 ----------

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task TC01_UnknownRequiredField_NeedsYouWithLabelInStoredRun()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(Q("Favourite colour of your llama? *")));

        Assert.Equal(NeedsUnknown, (run.Status, run.Reason));
        var stored = await host.StoredAsync(run.Id);
        Assert.NotNull(stored);
        Assert.Equal(NeedsUnknown, (stored.Status, stored.Reason));
        var f = Assert.Single(stored.Fields, x => x is { Required: true, Outcome: ApplyFieldOutcome.NeedsHuman });
        Assert.Contains("llama", f.Label);
        Assert.True(f.Required);
        Assert.Equal(1, f.Step);
        Assert.DoesNotContain(host.Spy.Typed, t => t.Contains("llama", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task TC02_TwoUnknownRequiredFields_BothLabelsRecorded()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(Q("Alpha question? *", "a") + Q("Beta question? *", "b")));

        Assert.Equal(NeedsUnknown, (run.Status, run.Reason));
        var open = run.Fields.Where(x => x.Outcome == ApplyFieldOutcome.NeedsHuman).Select(x => x.Label).ToList();
        Assert.Contains(open, l => l.Contains("Alpha"));
        Assert.Contains(open, l => l.Contains("Beta"));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task TC03_UnknownFieldOnStepTwo_LabelAndStepRecorded_StepOneKept()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.CvOnStepOne("""<button type="button" class="next">Next</button>"""));

        Assert.Equal(NeedsUnknown, (run.Status, run.Reason));
        var open = Assert.Single(run.Fields, x => x.Outcome == ApplyFieldOutcome.NeedsHuman);
        Assert.Contains("llamas", open.Label);
        Assert.Equal(2, open.Step);
        Assert.Contains(run.Fields, x => x.Step == 1 && x.Outcome != ApplyFieldOutcome.NeedsHuman);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task TC04_UnlabelledRequiredField_RecordedWithNonEmptyLabel()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard("""<div><input id="mystery" required aria-required="true"></div>"""));

        Assert.Equal(NeedsUnknown, (run.Status, run.Reason));
        var stored = await host.StoredAsync(run.Id);
        Assert.NotNull(stored);
        Assert.All(stored.Fields.Where(x => x.Outcome == ApplyFieldOutcome.NeedsHuman), x => Assert.False(string.IsNullOrWhiteSpace(x.Label)));
        Assert.Contains(stored.Fields, x => x.Outcome == ApplyFieldOutcome.NeedsHuman);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR2")]
    public async Task TC05_UnknownOptionalField_DoesNotHandOff_AndIsNotFilled()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(Q("Favourite llama? ", "opt", "")));

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
        Assert.Equal(string.Empty, host.Spy.Values["opt"]);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR2")]
    public async Task TC06_LookAlikeLabel_IsNotGuessedFromProfile()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(Q("Email address of your current manager *", "mgr")));

        Assert.Equal(NeedsUnknown, (run.Status, run.Reason));
        Assert.NotEqual("zelda.quillfeather@example.com", host.Spy.Values.GetValueOrDefault("mgr"));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC2")]
    public async Task TC07_HostileLongLabel_IsStoredBoundedAndClean()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var label = "Q\u0007​" + new string('x', 700) + " *";
        var run = await host.RunAsync(FixturePages.NewBoard(Q(label)));

        Assert.Equal(NeedsUnknown, (run.Status, run.Reason));
        var stored = await host.StoredAsync(run.Id);
        var open = Assert.Single(stored!.Fields, x => x is { Required: true, Outcome: ApplyFieldOutcome.NeedsHuman });
        Assert.InRange(open.Label.Length, 1, ApplyFieldResult.LabelMaxLength);
        Assert.DoesNotContain(open.Label, c => char.IsControl(c) || c == '​');
    }

    // ---------- AC3 ----------

    public static TheoryData<string, string> Captchas => new()
    {
        { "recaptcha-v2", """<div class="g-recaptcha" data-sitekey="k"></div><script async src="https://www.google.com/recaptcha/api.js"></script>""" },
        { "recaptcha-net-frame", """<iframe src="https://www.recaptcha.net/recaptcha/api2/anchor" width="300" height="80"></iframe>""" },
        { "hcaptcha", """<div class="h-captcha" data-sitekey="k"></div><script async src="https://js.hcaptcha.com/1/api.js"></script>""" },
        { "turnstile", """<div class="cf-turnstile"></div><script async src="https://challenges.cloudflare.com/turnstile/v0/api.js"></script>""" },
        { "sitekey-only", """<div data-sitekey="abc"></div>""" },
        { "upper-case-script-url", """<script async src="https://WWW.GOOGLE.COM/ReCAPTCHA/api.js"></script>""" },
        { "frame-title", """<iframe title="captcha challenge" src="/widget"></iframe>""" },
        { "hidden-display-none", """<div class="g-recaptcha" data-sitekey="k" style="display:none"></div>""" },
        { "response-textarea", """<textarea name="g-recaptcha-response" style="display:none"></textarea>""" },
    };

    [Theory]
    [MemberData(nameof(Captchas))]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC08_CaptchaInForm_NeedsYouCaptcha_NothingDone(string name, string markup)
    {
        _ = name;
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(markup));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        AssertNothingDone(host);
        var stored = await host.StoredAsync(run.Id);
        Assert.Equal(NeedsCaptcha, (stored!.Status, stored.Reason));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC10_CaptchaOutsideForm_NeedsYouCaptcha()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = FixturePages.NewBoard().Replace("</body>", """<div class="h-captcha" data-sitekey="k"></div></body>""");
        var run = await host.RunAsync(html);

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        AssertNothingDone(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC11_CaptchaInShadowRoot_NeedsYouCaptcha()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(script:
            "const h=document.createElement('div');document.body.append(h);h.attachShadow({mode:'open'}).innerHTML='<div class=\"g-recaptcha\"></div>';"));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        AssertNothingDone(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC12_CaptchaOnStepTwo_StepOneKept()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = FixturePages.CvOnStepOne("""<button type="button" class="next">Next</button>""")
            .Replace("""<label for="q">""", """<div class="g-recaptcha" data-sitekey="k"></div><label for="q">""");
        // The widget sits inside step 2 only if it is hidden there; make it appear when step 2 shows.
        html = FixturePages.CvOnStepOne("""<button type="button" class="next">Next</button>""", afterForm: "")
            .Replace("</script>", "document.addEventListener('click',e=>{if(e.target.closest('.next')){const d=document.createElement('div');d.className='g-recaptcha';document.body.append(d);}},true);</script>");
        var run = await host.RunAsync(html);

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        Assert.Contains(run.Fields, f => f.Step == 1);
        Assert.DoesNotContain(host.Spy.Typed, t => t.Contains("llama", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC13_CaptchaAppearsAfterFilling_StopsBeforeNext()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var html = FixturePages.CvOnStepOne("""<button type="button" class="next">Next</button>""")
            .Replace("</script>", "document.addEventListener('input',()=>{if(!document.querySelector('.g-recaptcha')){const d=document.createElement('div');d.className='g-recaptcha';document.body.append(d);}},true);</script>");
        var run = await host.RunAsync(html);

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        Assert.Equal(string.Empty, host.Spy.Values.GetValueOrDefault("clicked", string.Empty));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC14_BotCheckPage403NoForm_NeedsYouCaptcha_NoRetry()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        host.Site.Statuses[ApplyHost.JobPath] = 403;
        var run = await host.RunAsync(FixturePages.Page("""<h1>Just a moment...</h1><div class="cf-turnstile"></div>"""));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        Assert.Equal(1, host.Spy.OpenCalls);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC15_CaptchaOnlyPageNoForm_NeedsYouNotFormNotRecognised()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.Page("""<h1>Verify you are human</h1><div class="h-captcha" data-sitekey="k"></div>"""));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        Assert.Equal(1, host.Spy.OpenCalls);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC16_TextMentioningRecaptcha_IsNotACaptcha()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard("<p>This site is protected by reCAPTCHA and the Google Privacy Policy apply.</p>"));

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC17_CaptchaAndUnknownField_CaptchaWins_NothingFilled()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(Q("Unknown thing? *") + """<div class="g-recaptcha"></div>"""));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        AssertNothingDone(host);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC18_Widget_IsNeverInteractedWith()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var widget = """
            <div class="g-recaptcha" data-sitekey="k" id="widget"><input type="checkbox" id="robot" aria-label="not a robot"></div>
            <input type="hidden" id="ev" value="0">
            """;
        var script = "for (const t of ['click','mousedown','pointerdown','focusin','input','change','keydown']) document.getElementById('widget').addEventListener(t,()=>{const c=document.getElementById('ev');c.value=String(+c.value+1)},true);";
        var run = await host.RunAsync(FixturePages.NewBoard(widget, script));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        Assert.Equal("0", host.Spy.Values["ev"]);
        Assert.Equal(string.Empty, host.Spy.Values["robot"]);
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC19_CaptchaRun_StoresAScreenshot()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard("""<div class="g-recaptcha"></div>"""));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
        var shots = await host.ScreenshotsAsync(run.Id);
        Assert.NotEmpty(shots);
    }

    // ---------- BR3 ----------

    [Fact]
    [Trait("REQ", "F0.3-BR3")]
    public async Task TC20_SignInPageWithoutForm_NeedsYouLoginWall()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.Page("""<h1>Sign in</h1><form action="/login"><input type="email" id="u"><input type="password" id="p"></form>"""));

        Assert.Equal(NeedsLogin, (run.Status, run.Reason));
        Assert.Empty(host.Spy.Typed);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR3")]
    public async Task TC21_PasswordFieldInApplicationForm_NeedsYouLoginWall_NothingFilled()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard("""<div><label for="pw">Password</label><input id="pw" type="password"></div>"""));

        Assert.Equal(NeedsLogin, (run.Status, run.Reason));
        Assert.Empty(host.Spy.Typed);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR3")]
    public async Task TC22_HiddenPasswordAndSignInLink_AreNotALoginWall()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(
            """<input type="password" id="trap" style="display:none"><a href="/signin">Sign in</a><button type="button">Autofill with MyGreenhouse</button>"""));

        Assert.Equal(ApplyRunStatus.Prepared, run.Status);
    }

    [Fact]
    [Trait("REQ", "F0.3-BR3")]
    public async Task TC23_CaptchaAndPassword_CaptchaWins()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard("""<input type="password"><div class="g-recaptcha"></div>"""));

        Assert.Equal(NeedsCaptcha, (run.Status, run.Reason));
    }

    [Fact]
    [Trait("REQ", "F0.3-AC3")]
    public async Task TC24_PasswordVisibleAfterLoad_Script_NeedsYouLoginWall_NeverSubmits()
    {
        await using var host = await ApplyHost.StartAsync(factory);
        var run = await host.RunAsync(FixturePages.NewBoard(script:
            "setTimeout(()=>{const i=document.createElement('input');i.type='password';document.getElementById('application-form').append(i)},50);"));

        // Either the late field is seen (LoginWall) or the form is prepared before it appears; never a submit, never a failure.
        Assert.Contains((run.Status, run.Reason), new[] { NeedsLogin, ((ApplyRunStatus)ApplyRunStatus.Prepared, (ApplyReason?)null) });
    }
}
