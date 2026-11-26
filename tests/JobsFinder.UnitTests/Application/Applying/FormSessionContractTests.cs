using System.Reflection;
using JobsFinder.Application.Applying;
using JobsFinder.Domain.Applying;

namespace JobsFinder.UnitTests.Application.Applying;

/// <summary>
/// F0.3-BR1: what the applier may ask of a browser has no way to submit. A new operation fails here until someone changes
/// this list on purpose (F3.5 will have to). The browser project itself is checked in NoSubmitPathTests.
/// </summary>
[Trait("REQ", "F0.3-BR1")]
public sealed class FormSessionContractTests
{
    private const BindingFlags Everything =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly string[] Forbidden = ["Submit", "Click", "Press", "Navigate", "Goto", "Keyboard", "Mouse"];

    [Fact]
    public void FormSession_OffersNoWayToSubmit_F0_3_BR1()
    {
        Assert.Equal(
            ["AttachCvAsync", "CaptureAsync", "FillAsync", "FindLostAnswersAsync", "GoToNextStepAsync", "ReadStepAsync", "SelectOptionAsync"],
            typeof(IFormSession).GetMembers().Select(m => m.Name).Order());
        Assert.Equal([typeof(IAsyncDisposable)], typeof(IFormSession).GetInterfaces());

        Assert.Equal(["OpenAsync"], typeof(IBrowserAutomationService).GetMembers().Select(m => m.Name));
        Assert.Empty(typeof(IBrowserAutomationService).GetInterfaces());
    }

    [Fact]
    public void DomainAndApplication_HaveNoSubmitMember_F0_3_BR1()
    {
        var names = new[] { typeof(ApplyRun).Assembly, typeof(IFormSession).Assembly }
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetMembers(Everything).Select(m => $"{t.FullName}.{m.Name}").Prepend(t.FullName!));

        Assert.DoesNotContain(names, n => Forbidden.Any(f => n.Contains(f, StringComparison.Ordinal)));
    }
}
