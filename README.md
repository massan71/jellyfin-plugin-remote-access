# Remote Access Wizard — plugin Jellyfin

Rende Jellyfin raggiungibile da Internet con il minimo intervento dell'utente.
Destinazione: **Jellyfin 10.11** (.NET 9).

> Stato: **0.2.3**. Compila contro Jellyfin.Controller **10.11.0** (versione minima, tenuta fissa di
> proposito: compilare contro una 10.11.x più recente impedisce il caricamento sui server più vecchi).
> Collaudato su Jellyfin 10.11 (Linux): UPnP, DuckDNS e Let's Encrypt funzionano end-to-end. Cloudflare DNS non ancora provato.
> Nota: molti router non permettono di raggiungere l'IP pubblico dalla rete di casa (NAT loopback): prova l'accesso esterno da rete mobile.

## Cosa fa

| Funzione | File |
|---|---|
| Diagnosi: IP pubblico, router UPnP/NAT-PMP, CGNAT / doppio NAT, Docker, metodo consigliato | `Network/NetworkDiagnostics.cs` |
| Apertura e rinnovo automatico della porta sul router (sostituisce l'auto port forward rimosso in Jellyfin 10.11) | `Network/PortMappingService.cs` |
| DDNS: DuckDNS o Cloudflare DNS, aggiornato quando cambia l'IP (controllo ogni 5 minuti) | `Dns/`, `Services/DdnsUpdater.cs` |
| Certificato Let's Encrypt via DNS-01 (niente porta 80), RSA 2048, rinnovo 30 giorni prima della scadenza | `Certificates/AcmeCertificateService.cs` |
| Controlli di sicurezza: utenti senza password, nessun blocco dopo login falliti | `Services/SecurityAudit.cs` |
| Servizio in background che mantiene porta, DNS e certificato | `Services/RemoteAccessHostedService.cs` |
| API admin `/RemoteAccessWizard/{Diagnostics,Security,Status,Apply,Ddns/Update,Certificate/Issue}` | `Api/RemoteAccessController.cs` |
| Pagina nella dashboard con wizard in 5 passi | `Configuration/configPage.html` |

### Come funziona il certificato

1. Il plugin registra (o riusa) un account Let's Encrypt con una chiave salvata nella cartella dati del plugin.
2. Pubblica il record `_acme-challenge.<host>` tramite il provider DNS e aspetta fino a 3 minuti
   che sia visibile da un resolver pubblico (DNS-over-HTTPS di 1.1.1.1).
3. Let's Encrypt verifica il record; il plugin genera la chiave, ottiene il certificato e crea un
   PKCS#12 (`certificate.pfx`, permessi 600) con una password casuale.
4. Imposta in Jellyfin `CertificatePath`, `CertificatePassword` e `EnableHttps`, e segnala che serve
   un **riavvio**: Kestrel carica il certificato solo all'avvio.
5. Dopo un errore non riprova automaticamente per 6 ore, per restare nei limiti di Let's Encrypt.
   Per i test c'è l'opzione "Ambiente di prova" (staging).

### Provider DNS

- **DuckDNS**: gratuito, basta il token dal sito. Nome host `qualcosa.duckdns.org`.
- **Cloudflare DNS**: dominio proprio, API token con permesso *Zone → DNS → Edit*. Il record A viene
  sempre creato **senza proxy**: lo streaming attraverso il proxy Cloudflare viola i loro termini.

## Roadmap

**Fase 1 — rete con IP pubblico**
- [x] DDNS (DuckDNS, Cloudflare DNS)
- [x] Certificato Let's Encrypt via DNS-01 con rinnovo automatico
- [ ] Impostazione dell'URL pubblico pubblicato e applicazione del limite di bitrate per gli utenti remoti
- [ ] Test di raggiungibilità dall'esterno
- [ ] Blocco dell'apertura della porta se HTTPS è spento o ci sono utenti senza password
- [ ] Riavvio automatico opzionale dopo il rinnovo (oggi serve un riavvio manuale ogni ~60 giorni)

**Fase 2 — dietro CGNAT**
- [ ] Tailscale Funnel (processo figlio `tailscale`, porte 443/8443/10000, banda limitata)
- [ ] Relay su VPS (WireGuard o frp) con aggiunta dell'IP del relay ai `KnownProxies`
- Cloudflare Tunnel **escluso come metodo predefinito**: i termini Cloudflare vietano lo streaming video sui piani Free/Pro/Business.

## Compilazione

Serve l'SDK .NET 9 (la formula Homebrew non richiede la password di amministratore):

```bash
brew install dotnet@9
```

```bash
cd JellyfinRemoteAccess/Jellyfin.Plugin.RemoteAccess && DOTNET_ROOT=/opt/homebrew/opt/dotnet@9/libexec /opt/homebrew/opt/dotnet@9/bin/dotnet publish -c Release -o ../artifacts
```

## Installazione dal catalogo (consigliata)

1. Dashboard → **Catalogo** → ⚙️ Repository → **+** e aggiungi:
   - Nome: `Remote Access Wizard`
   - URL: `https://raw.githubusercontent.com/massan71/jellyfin-plugin-remote-access/main/manifest.json`
2. Nel catalogo installa **Remote Access Wizard** e riavvia Jellyfin.

Così Jellyfin riceve anche gli aggiornamenti, e la pagina del plugin non mostra più l'avviso
"Errore durante la costruzione dei dettagli del plugin" (appare per i plugin installati a mano,
che Jellyfin non trova in nessun repository).

## Installazione manuale

1. Copia in `<cartella dati Jellyfin>/plugins/RemoteAccessWizard_0.2.3.0/` i file dello zip della release:
   `Jellyfin.Plugin.RemoteAccess.dll`, `Mono.Nat.dll`, `Certes.dll`, `BouncyCastle.Cryptography.dll`.
2. Riavvia Jellyfin.
3. Dashboard → Plugin → **Remote Access Wizard**.

Con Docker, l'UPnP funziona solo con `network_mode: host`.

## Licenza

[GPL-3.0](LICENSE), come gli altri plugin Jellyfin.
