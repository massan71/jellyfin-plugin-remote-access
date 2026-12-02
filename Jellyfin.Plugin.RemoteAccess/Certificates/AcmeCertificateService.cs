using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using Jellyfin.Plugin.RemoteAccess.Configuration;
using Jellyfin.Plugin.RemoteAccess.Dns;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.RemoteAccess.Certificates;

/// <summary>
/// Ottiene e rinnova un certificato Let's Encrypt con la verifica DNS-01,
/// così non serve aprire la porta 80. Il certificato viene salvato in PKCS#12
/// e impostato come certificato HTTPS di Jellyfin.
/// </summary>
public class AcmeCertificateService
{
    private const string PfxFileName = "certificate.pfx";

    /// <summary>Rinnova quando mancano meno di 30 giorni alla scadenza.</summary>
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    /// <summary>Dopo un errore aspetta prima di riprovare, per restare nei limiti di Let's Encrypt.</summary>
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(6);

    private readonly DnsProviderFactory _providers;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly IServerApplicationHost _appHost;
    private readonly ILogger<AcmeCertificateService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AcmeCertificateService(
        DnsProviderFactory providers,
        IServerConfigurationManager serverConfig,
        IServerApplicationHost appHost,
        ILogger<AcmeCertificateService> logger)
    {
        _providers = providers;
        _serverConfig = serverConfig;
        _appHost = appHost;
        _logger = logger;
    }

    /// <summary>Percorso del file PFX gestito dal plugin.</summary>
    public static string PfxPath => Path.Combine(Plugin.Instance!.DataFolderPath, PfxFileName);

    /// <summary>Motivo per cui l'emissione non può partire, oppure null se è tutto configurato.</summary>
    public static string? MissingPrerequisite(PluginConfiguration config)
    {
        if (!config.EnableAcme)
        {
            return "Certificato automatico disattivato.";
        }

        if (!config.AcmeAcceptTerms)
        {
            return "Devi accettare i termini di Let's Encrypt.";
        }

        if (string.IsNullOrWhiteSpace(config.AcmeEmail))
        {
            return "Manca l'email per Let's Encrypt.";
        }

        if (config.DdnsProvider == DdnsProviders.None
            || string.IsNullOrWhiteSpace(config.DdnsHostname)
            || string.IsNullOrWhiteSpace(config.DdnsToken))
        {
            return "Serve un provider DNS configurato (DuckDNS o Cloudflare) per la verifica DNS-01.";
        }

        return null;
    }

    /// <summary>
    /// Emette o rinnova il certificato se serve. Con <paramref name="force"/> ignora
    /// la scadenza e l'attesa dopo un errore.
    /// </summary>
    /// <returns>true se è stato emesso un nuovo certificato.</returns>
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
            _logger.LogInformation("Emissione del certificato già in corso");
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
            _logger.LogInformation("Certificato per {Host} ottenuto, scade il {Expires:u}", config.DdnsHostname, expires);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Emissione del certificato Let's Encrypt fallita");
            config.LastAcmeError = ex is AcmeRequestException acme && acme.Error?.Detail is { } detail
                ? detail
                : ex.Message;
            plugin.SaveConfiguration();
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

        // Rinnova anche se il nome host è cambiato rispetto al certificato.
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
            ?? throw new InvalidOperationException("Provider DNS non configurato.");

        var server = config.AcmeUseStaging ? WellKnownServers.LetsEncryptStagingV2 : WellKnownServers.LetsEncryptV2;
        var acme = new AcmeContext(server, LoadOrCreateAccountKey(config.AcmeUseStaging));

        // Con una chiave già registrata Let's Encrypt restituisce l'account esistente.
        await acme.NewAccount(config.AcmeEmail.Trim(), termsOfServiceAgreed: true).ConfigureAwait(false);

        var order = await acme.NewOrder([host]).ConfigureAwait(false);
        var authorization = (await order.Authorizations().ConfigureAwait(false)).First();
        var challenge = await authorization.Dns().ConfigureAwait(false);
        var txtValue = acme.AccountKey.DnsTxt(challenge.Token);

        _logger.LogInformation("Pubblico il record TXT di verifica per {Host} tramite {Provider}", host, provider.Name);
        var handle = await provider.SetAcmeTxtAsync(host, txtValue, cancellationToken).ConfigureAwait(false);
        try
        {
            var visible = await _providers
                .WaitForTxtAsync("_acme-challenge." + host, txtValue, TimeSpan.FromMinutes(3), cancellationToken)
                .ConfigureAwait(false);
            if (!visible)
            {
                _logger.LogWarning("Il TXT non è ancora visibile dai resolver pubblici, provo comunque la verifica");
            }

            await challenge.Validate().ConfigureAwait(false);
            await WaitForAuthorizationAsync(authorization, challenge, cancellationToken).ConfigureAwait(false);

            // RSA 2048 per compatibilità con i client più vecchi (TV, box).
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
                _logger.LogWarning(ex, "Impossibile rimuovere il record TXT di verifica");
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
                        $"Let's Encrypt non ha validato il dominio ({resource.Status}): {detail ?? "nessun dettaglio"}");
            }
        }

        throw new TimeoutException("Let's Encrypt non ha completato la verifica entro 2 minuti.");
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

    /// <summary>Unisce certificato, catena intermedia e chiave privata in un PKCS#12.</summary>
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
            ?? throw new CryptographicException("Esportazione PKCS#12 fallita.");
    }

    private static DateTime SavePfx(byte[] pfx, string password)
    {
        WritePrivateFile(PfxPath, pfx);
        using var cert = X509CertificateLoader.LoadPkcs12(pfx, password);
        return cert.NotAfter.ToUniversalTime();
    }

    /// <summary>Scrive in modo atomico e, su Linux/macOS, leggibile solo dall'utente di Jellyfin.</summary>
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

    /// <summary>Attiva HTTPS in Jellyfin con il nuovo certificato e segnala che serve un riavvio.</summary>
    private void ApplyToJellyfin(string password)
    {
        var network = _serverConfig.GetNetworkConfiguration();
        network.CertificatePath = PfxPath;
        network.CertificatePassword = password;
        network.EnableHttps = true;
        _serverConfig.SaveConfiguration("network", network);

        // Kestrel carica il certificato solo all'avvio.
        _appHost.NotifyPendingRestart();
    }
}
