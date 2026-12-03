using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Dns;
using Jellyfin.Plugin.RemoteAccess.Notifications;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Certificates;

/// <summary>
/// Obtains and renews a Let's Encrypt certificate with the DNS-01 challenge,
/// so port 80 does not need to be opened. The certificate is saved as PKCS#12
/// and set as Jellyfin's HTTPS certificate.
/// </summary>
public class AcmeCertificateService
{
    private const string PfxFileName = "certificate.pfx";

    /// <summary>Renew when less than 30 days are left before expiry.</summary>
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    /// <summary>After a failure, wait before retrying to stay within Let's Encrypt rate limits.</summary>
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(6);

    private readonly DnsProviderFactory _providers;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly IServerApplicationHost _appHost;
    private readonly NtfyNotifier _ntfy;
    private readonly ILogger<AcmeCertificateService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AcmeCertificateService(
        DnsProviderFactory providers,
        IServerConfigurationManager serverConfig,
        IServerApplicationHost appHost,
        NtfyNotifier ntfy,
        ILogger<AcmeCertificateService> logger)
    {
        _providers = providers;
        _serverConfig = serverConfig;
        _appHost = appHost;
        _ntfy = ntfy;
        _logger = logger;
    }

    /// <summary>Path of the PFX file managed by the plugin.</summary>
    public static string PfxPath => Path.Combine(Plugin.Instance!.DataFolderPath, PfxFileName);

    /// <summary>Why issuance cannot start, or null if everything is configured.</summary>
    public static string? MissingPrerequisite(PluginConfiguration config)
    {
        if (!config.EnableAcme)
        {
            return "Automatic certificate is disabled.";
        }

        if (!config.AcmeAcceptTerms)
        {
            return "You must accept the Let's Encrypt terms.";
        }

        if (string.IsNullOrWhiteSpace(config.AcmeEmail))
        {
            return "The email address for Let's Encrypt is missing.";
        }

        if (config.DdnsProvider == DdnsProviders.None
            || string.IsNullOrWhiteSpace(config.DdnsHostname)
            || string.IsNullOrWhiteSpace(config.DdnsToken))
        {
            return "A DNS provider (DuckDNS or Cloudflare) must be configured for the DNS-01 challenge.";
        }

        return null;
    }

    /// <summary>
    /// Issues or renews the certificate if needed. With <paramref name="force"/> it ignores
    /// the expiry date and the wait after a failure.
    /// </summary>
    /// <returns>true if a new certificate was issued.</returns>
    public async Task<bool> EnsureCertificateAsync(bool force, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        var config = plugin.Configuration;
        if (MissingPrerequisite(config) is not null)
        {
            return false;
        }

        if (!force && !NeedsRenewal(config))
        {
            return false;
        }

        if (!force
            && !string.IsNullOrEmpty(config.LastAcmeError)
            && config.LastAcmeAttemptUtc is { } lastAttempt
            && DateTime.UtcNow - lastAttempt < RetryAfterFailure)
        {
            return false;
        }

        if (!await _lock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Certificate issuance already in progress");
            return false;
        }

        try
        {
            config.LastAcmeAttemptUtc = DateTime.UtcNow;
            plugin.SaveConfiguration();

            var password = RandomNumberGenerator.GetHexString(32);
            var pfx = await IssueAsync(config, password, cancellationToken).ConfigureAwait(false);
            var expires = SavePfx(pfx, password);

            config.CertificateExpiresUtc = expires;
            config.LastAcmeError = string.Empty;
            plugin.SaveConfiguration();

            ApplyToJellyfin(password);
            config.CertificateRestartPending = true;
            plugin.SaveConfiguration();
            _logger.LogInformation("Certificate for {Host} issued, expires on {Expires:u}", config.DdnsHostname, expires);
            await _ntfy.SendAsync(
                "Jellyfin: new HTTPS certificate",
                $"Certificate for {config.DdnsHostname} valid until {expires:yyyy-MM-dd}. "
                    + (config.AutoRestartForCertificate
                        ? "Jellyfin will restart by itself between 3 and 6 AM, when nobody is watching."
                        : "Restart Jellyfin to start using it."),
                3,
                ["lock"],
                [],
                CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Let's Encrypt certificate issuance failed");
            config.LastAcmeError = ex is AcmeRequestException acme && acme.Error?.Detail is { } detail
                ? detail
                : ex.Message;
            plugin.SaveConfiguration();
            await _ntfy.SendAsync(
                "Jellyfin: certificate renewal failed",
                $"{config.LastAcmeError}\nNext automatic attempt in {RetryAfterFailure.TotalHours:0} hours."
                    + (config.CertificateExpiresUtc is { } exp ? $" The current certificate expires on {exp:yyyy-MM-dd}." : string.Empty),
                4,
                ["warning"],
                [],
                CancellationToken.None).ConfigureAwait(false);
            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    private bool NeedsRenewal(PluginConfiguration config)
    {
        if (!File.Exists(PfxPath) || config.CertificateExpiresUtc is not { } expires)
        {
            return true;
        }

        // Also renew if the hostname no longer matches the certificate.
        try
        {
            var password = _serverConfig.GetNetworkConfiguration().CertificatePassword;
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(PfxPath, password);
            var name = cert.GetNameInfo(X509NameType.DnsName, false);
            if (!string.Equals(name, config.DdnsHostname.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch (CryptographicException)
        {
            return true;
        }

        return expires - DateTime.UtcNow < RenewBefore;
    }

    private async Task<byte[]> IssueAsync(PluginConfiguration config, string password, CancellationToken cancellationToken)
    {
        var host = config.DdnsHostname.Trim().TrimEnd('.').ToLowerInvariant();
        var provider = _providers.Create(config)
            ?? throw new InvalidOperationException("DNS provider is not configured.");

        var server = config.AcmeUseStaging ? WellKnownServers.LetsEncryptStagingV2 : WellKnownServers.LetsEncryptV2;
        var acme = new AcmeContext(server, LoadOrCreateAccountKey(config.AcmeUseStaging));

        // With an already registered key, Let's Encrypt returns the existing account.
        await acme.NewAccount(config.AcmeEmail.Trim(), termsOfServiceAgreed: true).ConfigureAwait(false);

        var order = await acme.NewOrder([host]).ConfigureAwait(false);
        var authorization = (await order.Authorizations().ConfigureAwait(false)).First();
        var challenge = await authorization.Dns().ConfigureAwait(false);
        var txtValue = acme.AccountKey.DnsTxt(challenge.Token);

        _logger.LogInformation("Publishing the validation TXT record for {Host} via {Provider}", host, provider.Name);
        var handle = await provider.SetAcmeTxtAsync(host, txtValue, cancellationToken).ConfigureAwait(false);
        try
        {
            var visible = await _providers
                .WaitForTxtAsync("_acme-challenge." + host, txtValue, TimeSpan.FromMinutes(3), cancellationToken)
                .ConfigureAwait(false);
            if (!visible)
            {
                _logger.LogWarning("The TXT record is not yet visible to public resolvers, trying validation anyway");
            }

            await challenge.Validate().ConfigureAwait(false);
            await WaitForAuthorizationAsync(authorization, challenge, cancellationToken).ConfigureAwait(false);

            // RSA 2048 for compatibility with older clients (TVs, set-top boxes).
            var certKey = KeyFactory.NewKey(KeyAlgorithm.RS256);
            var chain = await order.Generate(new CsrInfo { CommonName = host }, certKey).ConfigureAwait(false);
            return BuildPfx(chain.ToPem(), certKey.ToPem(), password);
        }
        finally
        {
            try
            {
                await provider.ClearAcmeTxtAsync(host, handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove the validation TXT record");
            }
        }
    }

    private static async Task WaitForAuthorizationAsync(
        IAuthorizationContext authorization,
        IChallengeContext challenge,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var resource = await authorization.Resource().ConfigureAwait(false);
            switch (resource.Status)
            {
                case AuthorizationStatus.Valid:
                    return;
                case AuthorizationStatus.Pending:
                    await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
                    continue;
                default:
                    var detail = (await challenge.Resource().ConfigureAwait(false)).Error?.Detail;
                    throw new InvalidOperationException(
                        $"Let's Encrypt did not validate the domain ({resource.Status}): {detail ?? "no details"}");
            }
        }

        throw new TimeoutException("Let's Encrypt did not complete validation within 2 minutes.");
    }

    private static IKey LoadOrCreateAccountKey(bool staging)
    {
        var path = Path.Combine(Plugin.Instance!.DataFolderPath, staging ? "acme-account-staging.pem" : "acme-account.pem");
        if (File.Exists(path))
        {
            return KeyFactory.FromPem(File.ReadAllText(path));
        }

        var key = KeyFactory.NewKey(KeyAlgorithm.ES256);
        WritePrivateFile(path, System.Text.Encoding.ASCII.GetBytes(key.ToPem()));
        return key;
    }

    /// <summary>Combines certificate, intermediate chain and private key into a PKCS#12.</summary>
    internal static byte[] BuildPfx(string chainPem, string keyPem, string password)
    {
        var all = new X509Certificate2Collection();
        all.ImportFromPem(chainPem);

        using var leaf = X509Certificate2.CreateFromPem(chainPem, keyPem);
        var export = new X509Certificate2Collection { leaf };
        foreach (var intermediate in all.Skip(1))
        {
            export.Add(intermediate);
        }

        return export.Export(X509ContentType.Pkcs12, password)
            ?? throw new CryptographicException("PKCS#12 export failed.");
    }

    private static DateTime SavePfx(byte[] pfx, string password)
    {
        WritePrivateFile(PfxPath, pfx);
        using var cert = X509CertificateLoader.LoadPkcs12(pfx, password);
        return cert.NotAfter.ToUniversalTime();
    }

    /// <summary>Writes atomically and, on Linux/macOS, readable only by the Jellyfin user.</summary>
    private static void WritePrivateFile(string path, byte[] content)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Enables HTTPS in Jellyfin with the new certificate and flags that a restart is needed.</summary>
    private void ApplyToJellyfin(string password)
    {
        var network = _serverConfig.GetNetworkConfiguration();
        network.CertificatePath = PfxPath;
        network.CertificatePassword = password;
        network.EnableHttps = true;
        _serverConfig.SaveConfiguration("network", network);

        // Kestrel only loads the certificate at startup.
        _appHost.NotifyPendingRestart();
    }
}
