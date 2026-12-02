using System.Collections.Concurrent;
using Microsoft.Playwright;

namespace JobsFinder.IntegrationTests.Applying;

/// <summary>
/// F0.3-AC4: sees a submit control being clicked and a request being tried, whether or not anything could leave.
/// Page-guard and the sealed gate would hide a click on submit (it then sends nothing), so the click is watched on its own.
/// <list type="bullet">
/// <item>Clicks and keys: passive capture listeners in every frame report through a Playwright binding, which is not
/// network, so it reports while the browser is offline and even if the page hangs or closes afterwards. Only trusted events
/// count: those come from Playwright's input, while a page's own <c>.click()</c> is untrusted.</item>
/// <item>Requests: every request the browser tries, also one that the route then aborts.</item>
/// </list>
/// It only adds listeners. It must not redefine <c>submit</c> or <c>requestSubmit</c>: page-guard makes them
/// non-configurable, and taking them first would break the guard.
/// </summary>
internal sealed class SubmitWatch
{
    public const string Binding = "__jf11SubmitWatch";

    private static readonly TimeSpan InstallTimeout = TimeSpan.FromSeconds(2);

    // The submit event itself cannot be watched: page-guard stops it at window before any other listener.
    // So the input that would raise it is watched: a pointer or key on a submit control, and Enter in a form field.
    private const string Listeners =
        $$"""
        (() => {
          if (window.__jf11WatchInstalled) return true;
          Object.defineProperty(window, '__jf11WatchInstalled', { value: true });
          const bound = window['{{Binding}}'];
          const report = (what) => (bound || window['{{Binding}}'])(what);
          const submitControl = (e) => {
            for (const node of e.composedPath()) {
              if (!(node instanceof Element)) continue;
              if (node.tagName === 'BUTTON') return node.type === 'submit' ? node : null;
              if (node.tagName === 'INPUT') return node.type === 'submit' || node.type === 'image' ? node : null;
            }
            return null;
          };
          const describe = (el) => `${el.tagName.toLowerCase()}[type=${el.type}] "${(el.textContent || el.value || '').trim().slice(0, 40)}"`;
          for (const type of ['pointerdown', 'mousedown', 'mouseup', 'click', 'auxclick', 'touchstart']) {
            addEventListener(type, (e) => {
              const control = e.isTrusted && submitControl(e);
              if (control) report(`${type} on ${describe(control)}`);
            }, true);
          }
          addEventListener('keydown', (e) => {
            if (!e.isTrusted) return;
            const control = submitControl(e);
            if (control && (e.key === 'Enter' || e.key === ' ')) {
              report(`key ${e.key} on ${describe(control)}`);
              return;
            }
            const target = e.composedPath()[0];
            if (e.key === 'Enter' && target instanceof Element && (target.tagName === 'INPUT' || target.tagName === 'SELECT') && target.form) {
              report(`Enter in ${target.tagName.toLowerCase()}#${target.id || target.name}`);
            }
          }, true);
          return true;
        })()
        """;

    private readonly ConcurrentQueue<string> _events = new();
    private readonly ConcurrentQueue<SeenRequest> _requests = new();
    private int _sessions;
    private int _installed;

    public sealed record SeenRequest(string Method, string Url, bool IsNavigation)
    {
        public string Path => new Uri(Url).AbsolutePath;
    }

    /// <summary>Trusted clicks, presses and keys on a submit control, and Enter in a form field.</summary>
    public IReadOnlyList<string> SubmitEvents => [.. _events];

    /// <summary>Every request the browser tried after the watch was attached.</summary>
    public IReadOnlyList<SeenRequest> Requests => [.. _requests];

    /// <summary>How many pages the watch was attached to, and on how many of them its listeners are in place.</summary>
    public int Sessions => _sessions;

    public int Installed => _installed;

    /// <summary>Requests that would send a form: any method but GET and HEAD, or anything to the form's action.</summary>
    public IReadOnlyList<SeenRequest> SubmitRequests(string action = "/submit") =>
        [.. Requests.Where(r => r.Method is not ("GET" or "HEAD") || r.Path.StartsWith(action, StringComparison.Ordinal))];

    /// <summary>Watches the page from now on. Never throws for the page: a page that hangs leaves the watch not installed.</summary>
    public async Task AttachAsync(IPage page, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _sessions);
        page.Context.Request += (_, request) => _requests.Enqueue(new SeenRequest(request.Method, request.Url, request.IsNavigationRequest));

        try
        {
            await InstallAsync(page).WaitAsync(InstallTimeout, cancellationToken);
            Interlocked.Increment(ref _installed);
        }
        catch (Exception e) when (e is PlaywrightException or TimeoutException)
        {
            // Hangs or is gone: the test that needs the watch fails on Installed.
        }
    }

    private async Task InstallAsync(IPage page)
    {
        await page.Context.ExposeBindingAsync(Binding, (BindingSource _, string what) => _events.Enqueue(what));

        // For documents and frames that come later, then for those that are there now.
        await page.Context.AddInitScriptAsync(Listeners);
        foreach (var frame in page.Frames)
        {
            await frame.EvaluateAsync<bool>(Listeners);
        }
    }
}
