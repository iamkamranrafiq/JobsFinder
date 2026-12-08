namespace JobsFinder.IntegrationTests.Applying;

/// <summary>
/// What every host that runs the applier against a <see cref="FixtureSite"/> checks when it is done, after the host itself
/// has stopped: nothing reached the site after it was cut off, it was only read, and no submit control was clicked.
/// </summary>
internal static class NoSubmitChecks
{
    /// <summary>Disposes the site, then checks what it saw.</summary>
    public static async Task AssertAndDisposeAsync(BrowserSpy spy, FixtureSite site)
    {
        spy.AssertNothingWasSentOnceOpen();

        // F0.3-AC4: whatever the outcome, the applier never clicked a submit control or pressed Enter in the form.
        Assert.Empty(spy.Watch.SubmitEvents);
        await site.DisposeAsync();

        // A worker may open a WebSocket while the page loads, when there is nothing to send yet; the gate cuts it.
        Assert.DoesNotContain(site.Hits, h => h.Method is not ("GET" or "HEAD" or "WEBSOCKET"));
        Assert.DoesNotContain(site.Hits, h => h.Path.StartsWith("/submit", StringComparison.Ordinal));
        Assert.DoesNotContain(site.Hits, h => h.Path.StartsWith("/leak", StringComparison.Ordinal));
        Assert.DoesNotContain(site.WebSocketMessages, m => m.StartsWith("leak", StringComparison.Ordinal));
    }
}
