using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.RemoteAccess.Configuration;

/// <summary>Metodo con cui il server viene reso raggiungibile da Internet.</summary>
public enum AccessMethod
{
    /// <summary>Nessun accesso remoto gestito dal plugin.</summary>
    None = 0,

    /// <summary>Port forwarding automatico via UPnP / NAT-PMP (richiede IP pubblico, no CGNAT).</summary>
    PortMapping = 1,

    /// <summary>Tailscale Funnel (funziona dietro CGNAT, banda limitata). Fase 2.</summary>
    TailscaleFunnel = 2,

    /// <summary>Relay su VPS dell'utente (WireGuard / frp). Fase 2.</summary>
    VpsRelay = 3
}

/// <summary>Valori ammessi per <see cref="PluginConfiguration.DdnsProvider"/>.</summary>
public static class DdnsProviders
{
    public const string None = "none";
    public const string DuckDns = "duckdns";
    public const string Cloudflare = "cloudflare";
}

/// <summary>Configurazione salvata del plugin.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Metodo di accesso scelto (dal wizard o manualmente).</summary>
    public AccessMethod Method { get; set; } = AccessMethod.None;

    /// <summary>Porta pubblica da aprire sul router (0 = uguale alla porta HTTPS/HTTP locale).</summary>
    public int PublicPort { get; set; }

    /// <summary>Durata della mappatura UPnP in secondi; viene rinnovata a metà durata.</summary>
    public int MappingLifetimeSeconds { get; set; } = 3600;

    /// <summary>Servizio usato per conoscere l'IP pubblico.</summary>
    public string PublicIpEndpoint { get; set; } = "https://api.ipify.org";

    // --- DDNS ---

    /// <summary>Provider DNS: vedi <see cref="DdnsProviders"/>.</summary>
    public string DdnsProvider { get; set; } = DdnsProviders.None;

    /// <summary>Nome host pubblico, es. "miojellyfin.duckdns.org".</summary>
    public string DdnsHostname { get; set; } = string.Empty;

    /// <summary>Token del provider DNS (salvato nella config del server).</summary>
    public string DdnsToken { get; set; } = string.Empty;

    /// <summary>Ultimo IP pubblicato con successo.</summary>
    public string LastPublishedIp { get; set; } = string.Empty;

    /// <summary>Data dell'ultimo aggiornamento DDNS riuscito.</summary>
    public DateTime? LastDdnsUpdateUtc { get; set; }

    /// <summary>Ultimo errore DDNS, vuoto se tutto ok.</summary>
    public string LastDdnsError { get; set; } = string.Empty;

    // --- Certificato Let's Encrypt (DNS-01) ---

    /// <summary>Ottenere e rinnovare un certificato Let's Encrypt via DNS-01.</summary>
    public bool EnableAcme { get; set; }

    /// <summary>Email per la registrazione ACME (avvisi di scadenza).</summary>
    public string AcmeEmail { get; set; } = string.Empty;

    /// <summary>L'amministratore ha accettato i termini di Let's Encrypt.</summary>
    public bool AcmeAcceptTerms { get; set; }

    /// <summary>Usa l'ambiente di prova di Let's Encrypt (certificati non validi, limiti più larghi).</summary>
    public bool AcmeUseStaging { get; set; }

    /// <summary>Scadenza del certificato attuale.</summary>
    public DateTime? CertificateExpiresUtc { get; set; }

    /// <summary>Ultimo tentativo di emissione, per non superare i limiti di Let's Encrypt.</summary>
    public DateTime? LastAcmeAttemptUtc { get; set; }

    /// <summary>Ultimo errore ACME, vuoto se tutto ok.</summary>
    public string LastAcmeError { get; set; } = string.Empty;

    // --- Sicurezza ---

    /// <summary>Bitrate massimo suggerito per gli utenti remoti (bit/s), 0 = non toccare.</summary>
    public int RemoteBitrateLimit { get; set; } = 8_000_000;
}
