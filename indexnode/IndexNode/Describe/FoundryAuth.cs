using Azure.Core;
using Azure.Identity;

namespace IndexNode;

/// <summary>
/// 0.13.177: Entra tokens for Azure OpenAI / AI Foundry (the describe fix-up on wupeter3 gpt-6.2-sol-1 by default, called directly, not through a gateway). The token is fetched at run time from the
/// machine's Azure sign-in (DefaultAzureCredential: environment, managed identity, Azure CLI, ...); no key is stored or printed. Cached until five minutes before it expires.
/// </summary>
public static class FoundryAuth
{
    public const string Scope = "https://cognitiveservices.azure.com/.default";
    /// <summary>0.13.177 (owner 2026-12-09 ~10 PM PT): the default reviewer endpoint, Azure OpenAI wupeter3 (deployment gpt-6.2-sol-1).</summary>
    public const string DefaultBaseUrl = "https://wupeter-wus3-resource.openai.azure.com/openai/v1";
    /// <summary>Foundry gpt-6.1-sol, kept as a config choice: --fixup-base-url this --fixup-model gpt-6.1-sol.</summary>
    public const string Foundry61BaseUrl = "https://dakhalif-test.services.ai.azure.com/openai/v1";

    /// <summary>True for an Azure OpenAI / Foundry endpoint (where an empty key means Entra).</summary>
    public static bool IsFoundry(string? baseUrl) => Uri.TryCreate(baseUrl, UriKind.Absolute, out var u)
        && (u.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase));

    static readonly Lazy<TokenCredential> credential = new(() => new DefaultAzureCredential(new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true }));
    /// <summary>The credential type DefaultAzureCredential selected ("AzureCliCredential", ...), read from the Azure.Identity event "... credential selected"; null until a token was fetched, or when the events were not seen.</summary>
    public static string? SelectedCredential { get; private set; }
    static readonly Azure.Core.Diagnostics.AzureEventSourceListener listener = new((e, m) =>
    {
        if (e.EventSource.Name == "Azure-Identity" && m.Contains("credential selected", StringComparison.OrdinalIgnoreCase)) SelectedCredential = m.Length > 160 ? m[..160] : m;
    }, System.Diagnostics.Tracing.EventLevel.Informational);
    static readonly SemaphoreSlim gate = new(1, 1);
    static AccessToken cached;

    /// <summary>Tests swap the credential source.</summary>
    public static Func<CancellationToken, ValueTask<AccessToken>>? Source { get; set; }

    public static async ValueTask<string> TokenAsync(CancellationToken ct)
    {
        if (cached.Token != null && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5)) return cached.Token;
        await gate.WaitAsync(ct);
        try
        {
            if (cached.Token != null && cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5)) return cached.Token;
            cached = Source != null ? await Source(ct) : await credential.Value.GetTokenAsync(new TokenRequestContext([Scope]), ct);
            return cached.Token;
        }
        finally { gate.Release(); }
    }

    /// <summary>Tests: forget the cached token.</summary>
    public static void Reset() => cached = default;
}
