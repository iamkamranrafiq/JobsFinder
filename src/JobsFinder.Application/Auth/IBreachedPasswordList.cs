namespace JobsFinder.Application.Auth;

/// <summary>F1.1-BR1: passwords known from data breaches are refused.</summary>
public interface IBreachedPasswordList
{
    Task<bool> ContainsAsync(string password, CancellationToken cancellationToken);
}
