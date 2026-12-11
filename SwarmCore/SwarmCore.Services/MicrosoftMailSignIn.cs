using Microsoft.Identity.Client;

namespace SwarmCore.Services;

/// <summary>Delegated Exchange Online access for a single signed-in work mailbox.</summary>
public static class MicrosoftMailSignIn
{
    // The vault stores the MSAL token cache. Never pass this envelope to a mail server.
    private const string Prefix = "talavine-msal-mail-v1:";
    private static readonly string[] Scopes = ["https://outlook.office.com/IMAP.AccessAsUser.All", "https://outlook.office.com/SMTP.Send"];

    public static bool IsGrant(string? value) => value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    public static async Task<string> ConnectAsync(string clientId, string mailbox, Func<string, Task> showCode, CancellationToken ct)
    {
        var app = CreateClient(clientId);
        string? grant = null;
        BindCache(app, () => grant, updated => grant = updated);
        try
        {
            var result = await app.AcquireTokenWithDeviceCode(Scopes, code => showCode(code.UserCode)).ExecuteAsync(ct).ConfigureAwait(false);
            if (!string.Equals(mailbox, result.Account.Username, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sign in with the same Microsoft work address you entered for this mailbox.");
            return grant ?? throw new InvalidOperationException("Microsoft sign-in returned no saved connection.");
        }
        catch (MsalException)
        {
            throw new InvalidOperationException("Microsoft sign-in did not finish. Check the account, consent and organization sign-in settings, then try again.");
        }
    }

    public static async Task<(string AccessToken, string UpdatedGrant)> GetAccessAsync(
        string clientId, string mailbox, string savedGrant, CancellationToken ct)
    {
        if (!IsGrant(savedGrant)) throw new InvalidOperationException("Reconnect this mailbox with Microsoft.");
        var app = CreateClient(clientId);
        try
        {
            BindCache(app, () => savedGrant, updated => savedGrant = updated);
            var account = (await app.GetAccountsAsync().ConfigureAwait(false)).SingleOrDefault(a =>
                string.Equals(a.Username, mailbox, StringComparison.OrdinalIgnoreCase));
            if (account is null) throw new InvalidOperationException("Reconnect the Microsoft account for this mailbox.");
            var result = await app.AcquireTokenSilent(Scopes, account).ExecuteAsync(ct).ConfigureAwait(false);
            return (result.AccessToken, savedGrant);
        }
        catch (Exception ex) when (ex is MsalException or FormatException)
        {
            throw new InvalidOperationException("Microsoft could not renew this mailbox connection. Sign in again.");
        }
    }

    private static IPublicClientApplication CreateClient(string clientId) =>
        PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, AadAuthorityAudience.AzureAdMultipleOrgs)
            .Build();

    private static void BindCache(IPublicClientApplication app, Func<string?> read, Action<string> write)
    {
        app.UserTokenCache.SetBeforeAccess(args =>
        {
            if (read() is { } grant)
                args.TokenCache.DeserializeMsalV3(Convert.FromBase64String(grant[Prefix.Length..]), shouldClearExistingCache: true);
        });
        app.UserTokenCache.SetAfterAccess(args =>
        {
            if (args.HasStateChanged)
                write(Prefix + Convert.ToBase64String(args.TokenCache.SerializeMsalV3()));
        });
    }
}
