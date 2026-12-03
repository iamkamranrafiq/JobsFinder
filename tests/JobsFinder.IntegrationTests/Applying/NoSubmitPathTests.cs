using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using JobsFinder.Application.Applying;
using JobsFinder.BrowserAutomation;
using JobsFinder.Domain.Applying;
using JobsFinder.Infrastructure.Persistence;

namespace JobsFinder.IntegrationTests.Applying;

/// <summary>
/// F0.3-BR1: code paths that could submit do not exist. These read the compiled browser project, so a new way to act on a
/// page fails here until someone changes this list on purpose (F3.5 will have to). No database or browser is needed.
/// </summary>
[Trait("REQ", "F0.3-BR1")]
public sealed partial class NoSubmitPathTests
{
    private const string PlaywrightNamespace = "Microsoft.Playwright";
    private const string ClickAsync = "Microsoft.Playwright.IElementHandle.ClickAsync";

    /// <summary>Every Playwright member the browser project uses today. Overloads share one entry.</summary>
    private static readonly string[] AllowedPlaywrightMembers =
    [
        "Microsoft.Playwright.BrowserNewContextOptions..ctor",
        "Microsoft.Playwright.BrowserNewContextOptions.set_AcceptDownloads",
        "Microsoft.Playwright.BrowserNewContextOptions.set_IgnoreHTTPSErrors",
        "Microsoft.Playwright.BrowserNewContextOptions.set_Locale",
        "Microsoft.Playwright.BrowserNewContextOptions.set_ServiceWorkers",
        "Microsoft.Playwright.BrowserNewContextOptions.set_ViewportSize",
        "Microsoft.Playwright.BrowserTypeLaunchOptions..ctor",
        "Microsoft.Playwright.BrowserTypeLaunchOptions.set_Args",
        "Microsoft.Playwright.BrowserTypeLaunchOptions.set_ChromiumSandbox",
        "Microsoft.Playwright.BrowserTypeLaunchOptions.set_Headless",
        "Microsoft.Playwright.BrowserTypeLaunchOptions.set_Proxy",
        "Microsoft.Playwright.FilePayload..ctor",
        "Microsoft.Playwright.FilePayload.set_Buffer",
        "Microsoft.Playwright.FilePayload.set_MimeType",
        "Microsoft.Playwright.FilePayload.set_Name",
        "Microsoft.Playwright.IBrowser.CloseAsync",
        "Microsoft.Playwright.IBrowser.get_IsConnected",
        "Microsoft.Playwright.IBrowser.NewContextAsync",
        "Microsoft.Playwright.IBrowserContext.add_Page",
        "Microsoft.Playwright.IBrowserContext.AddInitScriptAsync",
        "Microsoft.Playwright.IBrowserContext.NewPageAsync",
        "Microsoft.Playwright.IBrowserContext.RouteAsync",
        "Microsoft.Playwright.IBrowserContext.SetDefaultTimeout",
        "Microsoft.Playwright.IBrowserContext.SetOfflineAsync",
        "Microsoft.Playwright.IBrowserType.LaunchAsync",
        "Microsoft.Playwright.IElementHandle.ClickAsync",
        "Microsoft.Playwright.IElementHandle.FillAsync",
        "Microsoft.Playwright.IElementHandle.GetAttributeAsync",
        "Microsoft.Playwright.IElementHandle.InnerTextAsync",
        "Microsoft.Playwright.IElementHandle.InputValueAsync",
        "Microsoft.Playwright.IElementHandle.IsVisibleAsync",
        "Microsoft.Playwright.IElementHandle.QuerySelectorAllAsync",
        "Microsoft.Playwright.IElementHandle.SelectOptionAsync",
        "Microsoft.Playwright.IElementHandle.SetInputFilesAsync",
        "Microsoft.Playwright.IJSHandle.AsElement",
        "Microsoft.Playwright.IJSHandle.EvaluateAsync",
        "Microsoft.Playwright.IJSHandle.GetPropertiesAsync",
        "Microsoft.Playwright.IJSHandle.GetPropertyAsync",
        "Microsoft.Playwright.IJSHandle.JsonValueAsync",
        "Microsoft.Playwright.IPage.add_Request",
        "Microsoft.Playwright.IPage.CloseAsync",
        "Microsoft.Playwright.IPage.EvaluateAsync",
        "Microsoft.Playwright.IPage.EvaluateHandleAsync",
        "Microsoft.Playwright.IPage.get_Context",
        "Microsoft.Playwright.IPage.get_IsClosed",
        "Microsoft.Playwright.IPage.get_MainFrame",
        "Microsoft.Playwright.IPage.get_Url",
        "Microsoft.Playwright.IPage.GotoAsync",
        "Microsoft.Playwright.IPage.ScreenshotAsync",
        "Microsoft.Playwright.IPage.WaitForLoadStateAsync",
        "Microsoft.Playwright.IPlaywright.get_Chromium",
        "Microsoft.Playwright.IRequest.get_Frame",
        "Microsoft.Playwright.IRequest.get_IsNavigationRequest",
        "Microsoft.Playwright.IRequest.get_Method",
        "Microsoft.Playwright.IRequest.get_Url",
        "Microsoft.Playwright.IResponse.get_Status",
        "Microsoft.Playwright.IRoute.AbortAsync",
        "Microsoft.Playwright.IRoute.ContinueAsync",
        "Microsoft.Playwright.IRoute.get_Request",
        "Microsoft.Playwright.PageGotoOptions..ctor",
        "Microsoft.Playwright.PageGotoOptions.set_Timeout",
        "Microsoft.Playwright.PageGotoOptions.set_WaitUntil",
        "Microsoft.Playwright.PageScreenshotOptions..ctor",
        "Microsoft.Playwright.PageScreenshotOptions.set_Animations",
        "Microsoft.Playwright.PageScreenshotOptions.set_FullPage",
        "Microsoft.Playwright.PageScreenshotOptions.set_Quality",
        "Microsoft.Playwright.PageScreenshotOptions.set_Scale",
        "Microsoft.Playwright.PageScreenshotOptions.set_Timeout",
        "Microsoft.Playwright.PageScreenshotOptions.set_Type",
        "Microsoft.Playwright.PageWaitForLoadStateOptions..ctor",
        "Microsoft.Playwright.PageWaitForLoadStateOptions.set_Timeout",
        "Microsoft.Playwright.Playwright.CreateAsync",
        "Microsoft.Playwright.Proxy..ctor",
        "Microsoft.Playwright.Proxy.set_Server",
        "Microsoft.Playwright.SelectOptionValue..ctor",
        "Microsoft.Playwright.SelectOptionValue.set_Index",
        "Microsoft.Playwright.ViewportSize..ctor",
        "Microsoft.Playwright.ViewportSize.set_Height",
        "Microsoft.Playwright.ViewportSize.set_Width",
    ];

    /// <summary>Ways to click, press, type or send that must never appear; named so that a failure says why.</summary>
    private static readonly string[] Forbidden =
    [
        "Microsoft.Playwright.IPage.ClickAsync", "Microsoft.Playwright.IFrame.ClickAsync", "Microsoft.Playwright.ILocator.ClickAsync",
        "Microsoft.Playwright.IPage.DblClickAsync", "Microsoft.Playwright.IFrame.DblClickAsync", "Microsoft.Playwright.ILocator.DblClickAsync",
        "Microsoft.Playwright.IElementHandle.DblClickAsync", "Microsoft.Playwright.IPage.TapAsync", "Microsoft.Playwright.IFrame.TapAsync",
        "Microsoft.Playwright.ILocator.TapAsync", "Microsoft.Playwright.IElementHandle.TapAsync", "Microsoft.Playwright.IPage.PressAsync",
        "Microsoft.Playwright.IFrame.PressAsync", "Microsoft.Playwright.ILocator.PressAsync", "Microsoft.Playwright.IElementHandle.PressAsync",
        "Microsoft.Playwright.ILocator.PressSequentiallyAsync", "Microsoft.Playwright.IPage.TypeAsync", "Microsoft.Playwright.IFrame.TypeAsync",
        "Microsoft.Playwright.ILocator.TypeAsync", "Microsoft.Playwright.IElementHandle.TypeAsync", "Microsoft.Playwright.IPage.CheckAsync",
        "Microsoft.Playwright.ILocator.CheckAsync", "Microsoft.Playwright.IElementHandle.CheckAsync", "Microsoft.Playwright.IPage.SetCheckedAsync",
        "Microsoft.Playwright.ILocator.SetCheckedAsync", "Microsoft.Playwright.IElementHandle.SetCheckedAsync",
        "Microsoft.Playwright.IPage.DispatchEventAsync", "Microsoft.Playwright.IFrame.DispatchEventAsync",
        "Microsoft.Playwright.ILocator.DispatchEventAsync", "Microsoft.Playwright.IElementHandle.DispatchEventAsync",
        "Microsoft.Playwright.IPage.get_Keyboard", "Microsoft.Playwright.IPage.get_Mouse", "Microsoft.Playwright.IPage.get_Touchscreen",
        "Microsoft.Playwright.IPage.get_APIRequest", "Microsoft.Playwright.IBrowserContext.get_APIRequest",
        "Microsoft.Playwright.IPlaywright.get_APIRequest", "Microsoft.Playwright.IRoute.FulfillAsync", "Microsoft.Playwright.IRoute.FallbackAsync",
        "Microsoft.Playwright.IRoute.FetchAsync",

        // A request that is let through cannot be changed into another one (method, body, URL).
        "Microsoft.Playwright.RouteContinueOptions..ctor",
    ];

    private static readonly string[] ForbiddenTypes =
    [
        "Microsoft.Playwright.IKeyboard", "Microsoft.Playwright.IMouse", "Microsoft.Playwright.ITouchscreen",
        "Microsoft.Playwright.IAPIRequest", "Microsoft.Playwright.IAPIRequestContext", "System.Net.Http.HttpClient", "System.Net.Http.HttpMessageInvoker",
        "System.Net.Http.SocketsHttpHandler", "System.Net.WebClient", "System.Net.HttpWebRequest", "System.Net.WebRequest",
    ];

    private static readonly Assembly Browser = typeof(EgressGate).Assembly;

    [Fact]
    public void BrowserAutomation_ReferencesOnlyAllowedPlaywrightMembers_F0_3_BR1()
    {
        using var pe = Open();
        var used = MemberReferences(pe.GetMetadataReader())
            .Select(m => m.Name)
            .Where(n => n.StartsWith(PlaywrightNamespace + ".", StringComparison.Ordinal))
            .ToHashSet();

        Assert.Empty(used.Intersect(Forbidden).Order());
        Assert.Equal(AllowedPlaywrightMembers.Order(), used.Order());
    }

    [Fact]
    public void BrowserAutomation_UsesNoTypeToPressTypeOrSend_F0_3_BR1()
    {
        using var pe = Open();
        var reader = pe.GetMetadataReader();
        var types = reader.TypeReferences.Select(t => FullName(reader, t)).ToHashSet();

        Assert.Empty(types.Intersect(ForbiddenTypes).Order());
        Assert.DoesNotContain(types, t => t.StartsWith("System.Net.Http.", StringComparison.Ordinal));
    }

    /// <summary>The two clicks of JF-9, and no other: a list option it opened itself, and the one plain "next".</summary>
    [Fact]
    public void BrowserAutomation_ClicksOnlyInNextAndListOption_F0_3_BR1()
    {
        using var pe = Open();
        var reader = pe.GetMetadataReader();
        var clicks = MemberReferences(reader).Where(m => m.Name == ClickAsync).Select(m => m.Token).ToList();
        Assert.NotEmpty(clicks);

        var callers = new List<string>();
        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0)
            {
                continue;
            }

            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
            var name = $"{FullName(reader, method.GetDeclaringType())}.{reader.GetString(method.Name)}";
            callers.AddRange(clicks.SelectMany(token => Enumerable.Repeat(name, Count(il, token))));
        }

        Assert.Equal(2, callers.Count);
        Assert.Single(callers, c => c.Contains("<GoToNextStepAsync>", StringComparison.Ordinal));
        Assert.Single(callers, c => c.Contains("<SelectFromListAsync>", StringComparison.Ordinal));
    }

    /// <summary>Script handed to a page: every string literal of the project and every embedded script.</summary>
    [Fact]
    public void BrowserAutomation_ScriptsAndStringsHaveNoSubmitCall_F0_3_BR1()
    {
        using var pe = Open();
        var reader = pe.GetMetadataReader();
        var texts = new List<string>();
        if (reader.GetHeapSize(HeapIndex.UserString) > 1)
        {
            for (var h = MetadataTokens.UserStringHandle(1); !h.IsNil; h = reader.GetNextHandle(h))
            {
                texts.Add(reader.GetUserString(h));
            }
        }

        var scripts = Browser.GetManifestResourceNames().Where(n => n.EndsWith(".js", StringComparison.Ordinal)).ToList();
        Assert.Contains("page-guard.js", scripts);
        Assert.Contains("read-step.js", scripts);
        texts.AddRange(scripts.Select(Scripts.Load));

        Assert.Empty(texts.Where(t => SubmitCall().IsMatch(t)).Select(t => SubmitCall().Match(t).Value));

        // The check itself finds what it is meant to find.
        Assert.All(
            ["el.click()", "form.submit ()", "f.requestSubmit(b)", "x.dispatchEvent(e)", "new MouseEvent('click')", "new SubmitEvent('submit')",
             "HTMLFormElement.prototype.submit.call(f)", "b.click.apply(b)"],
            t => Assert.Matches(SubmitCall(), t));
        Assert.All(
            ["Object.defineProperty(HTMLFormElement.prototype, 'submit', ignore)", "'requestSubmit'", "type === 'submit'"],
            t => Assert.DoesNotMatch(SubmitCall(), t));
    }

    [Fact]
    public void Solution_OnlyBrowserAutomationReferencesPlaywright_F0_3_BR1()
    {
        Assert.Contains(Browser.GetReferencedAssemblies(), a => a.Name == "Microsoft.Playwright");
        Assert.All(
            [typeof(ApplyRun).Assembly, typeof(IFormSession).Assembly, typeof(AppDbContext).Assembly, typeof(Program).Assembly],
            assembly => Assert.DoesNotContain(
                assembly.GetReferencedAssemblies(), a => a.Name is "Microsoft.Playwright" or "JobsFinder.BrowserAutomation"));
    }

    /// <summary>
    /// JF-12: the worker host composes the browser project but drives no page itself, and the API references neither.
    /// </summary>
    [Fact]
    [Trait("REQ", "F0.4-BR1")]
    public void Worker_UsesBrowserAutomationOnlyThroughItsRegistration_F0_3_BR1()
    {
        var worker = typeof(JobsFinder.Worker.CycleWorkerSettings).Assembly;

        Assert.DoesNotContain(worker.GetReferencedAssemblies(), a => a.Name == "Microsoft.Playwright");
        Assert.DoesNotContain(typeof(Program).Assembly.GetReferencedAssemblies(), a => a.Name == "JobsFinder.Worker");
    }

    [GeneratedRegex(
        @"\.(click|submit|requestSubmit)\s*(\(|\.\s*(call|apply)\s*\()|\bdispatchEvent\s*\(|\bnew\s+(Mouse|Pointer|Keyboard|Submit|Touch|Input|Focus)Event\s*\(",
        RegexOptions.CultureInvariant)]
    private static partial Regex SubmitCall();

    private static PEReader Open() => new(File.OpenRead(Browser.Location));

    private static IEnumerable<(string Name, int Token)> MemberReferences(MetadataReader reader)
    {
        foreach (var handle in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(handle);
            var parent = member.Parent.Kind switch
            {
                HandleKind.TypeReference => FullName(reader, (TypeReferenceHandle)member.Parent),
                HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)member.Parent)
                    .DecodeSignature(new TypeNames(reader), null),
                _ => string.Empty,
            };
            yield return ($"{parent}.{reader.GetString(member.Name)}", MetadataTokens.GetToken(handle));
        }
    }

    private static string FullName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var outer = type.ResolutionScope.Kind == HandleKind.TypeReference
            ? FullName(reader, (TypeReferenceHandle)type.ResolutionScope) + "+"
            : reader.GetString(type.Namespace) is { Length: > 0 } ns ? ns + "." : string.Empty;
        return outer + reader.GetString(type.Name);
    }

    private static string FullName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var outer = type.GetDeclaringType() is { IsNil: false } declaring
            ? FullName(reader, declaring) + "+"
            : reader.GetString(type.Namespace) is { Length: > 0 } ns ? ns + "." : string.Empty;
        return outer + reader.GetString(type.Name);
    }

    /// <summary>How often the token is the operand of a call, callvirt, newobj, ldftn or ldvirtftn.</summary>
    private static int Count(byte[] il, int token)
    {
        var count = 0;
        for (var i = 1; i + 4 < il.Length; i++)
        {
            if (BitConverter.ToInt32([il[i], il[i + 1], il[i + 2], il[i + 3]]) != token)
            {
                continue;
            }

            var op = il[i - 1];
            if (op is 0x28 or 0x6F or 0x73 || (i >= 2 && il[i - 2] == 0xFE && op is 0x06 or 0x07))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>Names of the types in a signature; a generic instance is named by its definition.</summary>
    private sealed class TypeNames(MetadataReader reader) : ISignatureTypeProvider<string, object?>
    {
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[,]";

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType;

        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";

        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

        public string GetPinnedType(string elementType) => elementType;

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(MetadataReader metadataReader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            FullName(reader, handle);

        public string GetTypeFromReference(MetadataReader metadataReader, TypeReferenceHandle handle, byte rawTypeKind) =>
            FullName(reader, handle);

        public string GetTypeFromSpecification(MetadataReader metadataReader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}
