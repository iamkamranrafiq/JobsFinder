using System.Collections.Frozen;
using JobsFinder.Application.Auth;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>
/// F1.1-BR1: an offline breached-password list shipped with the app (see breached-passwords.LICENSE.txt), so a
/// password never leaves the server. Matching ignores case.
/// </summary>
internal sealed class EmbeddedBreachedPasswordList : IBreachedPasswordList
{
    internal const string ResourceName = "JobsFinder.Infrastructure.Identity.breached-passwords.txt";

    private static readonly Lazy<FrozenSet<string>> Passwords = new(Load);

    internal static int Count => Passwords.Value.Count;

    public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        return Task.FromResult(Passwords.Value.Contains(password.ToUpperInvariant()));
    }

    private static FrozenSet<string> Load()
    {
        using var stream = typeof(EmbeddedBreachedPasswordList).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);

        var set = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0)
            {
                set.Add(line.ToUpperInvariant());
            }
        }

        return set.ToFrozenSet(StringComparer.Ordinal);
    }
}
