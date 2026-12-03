# Remote Access Wizard — Jellyfin plugin

![Remote Access Wizard](images/icon.png)

Makes Jellyfin reachable from the Internet with minimal setup.
Target: **Jellyfin 10.11** (.NET 9).

> Status: **0.2.4**. Built against Jellyfin.Controller **10.11.0** (the minimum version, pinned on
> purpose: building against a newer 10.11.x prevents the plugin from loading on older servers).
> Tested on Jellyfin 10.11 (Linux): UPnP, DuckDNS and Let's Encrypt work end-to-end. Cloudflare DNS not tested yet.
> Note: many routers do not let you reach the public IP from inside the home network (no NAT loopback):
> test external access from a mobile network.

## Features

| Feature | File |
|---|---|
| Diagnostics: public IP, UPnP/NAT-PMP router, CGNAT / double NAT, Docker, recommended method | `Network/NetworkDiagnostics.cs` |
| Automatic port opening and renewal on the router (replaces the auto port forwarding removed in Jellyfin 10.11) | `Network/PortMappingService.cs` |
| DDNS: DuckDNS or Cloudflare DNS, updated when the IP changes (checked every 5 minutes) | `Dns/`, `Services/DdnsUpdater.cs` |
| Let's Encrypt certificate via DNS-01 (no port 80), RSA 2048, renewed 30 days before expiry | `Certificates/AcmeCertificateService.cs` |
| Security checks: users without a password, no lockout after failed logins | `Services/SecurityAudit.cs` |
| Background service that maintains the port, DNS and certificate | `Services/RemoteAccessHostedService.cs` |
| Admin API `/RemoteAccessWizard/{Diagnostics,Security,Status,Apply,Ddns/Update,Certificate/Issue}` | `Api/RemoteAccessController.cs` |
| 5-step wizard page in the dashboard | `Configuration/configPage.html` |

### How the certificate works

1. The plugin registers (or reuses) a Let's Encrypt account with a key stored in the plugin's data folder.
2. It publishes the `_acme-challenge.<host>` record through the DNS provider and waits up to 3 minutes
   for it to be visible to a public resolver (1.1.1.1 DNS-over-HTTPS).
3. Let's Encrypt validates the record; the plugin generates the key, obtains the certificate and creates a
   PKCS#12 file (`certificate.pfx`, mode 600) with a random password.
4. It sets `CertificatePath`, `CertificatePassword` and `EnableHttps` in Jellyfin and flags that a
   **restart** is needed: Kestrel only loads the certificate at startup.
5. After a failure it does not retry automatically for 6 hours, to stay within Let's Encrypt rate limits.
   For testing there is a "Staging environment" option.

### DNS providers

- **DuckDNS**: free, you only need the token from the website. Hostname `something.duckdns.org`.
- **Cloudflare DNS**: your own domain, API token with the *Zone → DNS → Edit* permission. The A record is
  always created **without the proxy**: streaming through the Cloudflare proxy violates their terms.

## Roadmap

**Phase 1 — network with a public IP**
- [x] DDNS (DuckDNS, Cloudflare DNS)
- [x] Let's Encrypt certificate via DNS-01 with automatic renewal
- [ ] Set the published public URL and apply the bitrate limit for remote users
- [ ] External reachability test
- [ ] Refuse to open the port if HTTPS is off or some users have no password
- [ ] Optional automatic restart after renewal (today a manual restart is needed every ~60 days)

**Phase 2 — behind CGNAT**
- [ ] Tailscale Funnel (`tailscale` child process, ports 443/8443/10000, limited bandwidth)
- [ ] VPS relay (WireGuard or frp), adding the relay IP to `KnownProxies`
- Cloudflare Tunnel is **not a default method**: Cloudflare's terms forbid video streaming on the Free/Pro/Business plans.

## Building

You need the .NET 9 SDK. On macOS the Homebrew formula does not require an administrator password:

```bash
brew install dotnet@9
```

```bash
cd Jellyfin.Plugin.RemoteAccess && DOTNET_ROOT=/opt/homebrew/opt/dotnet@9/libexec /opt/homebrew/opt/dotnet@9/bin/dotnet publish -c Release -o ../artifacts
```

With the SDK on your `PATH` (Linux, Windows) a plain `dotnet publish -c Release -o ../artifacts` is enough.

## Installing from the catalog (recommended)

1. Dashboard → **Catalog** → ⚙️ Repositories → **+** and add:
   - Name: `Remote Access Wizard`
   - URL: `https://raw.githubusercontent.com/massan71/jellyfin-plugin-remote-access/main/manifest.json`
2. Install **Remote Access Wizard** from the catalog and restart Jellyfin.

This way Jellyfin also gets updates, and the plugin page no longer shows the warning
"An error occurred while getting the plugin details from the repository" (shown for manually
installed plugins that Jellyfin cannot find in any repository).

If `raw.githubusercontent.com` is blocked on your network, the same manifest is available at
`https://cdn.jsdelivr.net/gh/massan71/jellyfin-plugin-remote-access@main/manifest.json`
(the CDN can take a few hours to pick up a new version).

## Manual installation

1. Copy the files from the release zip into `<Jellyfin data folder>/plugins/RemoteAccessWizard_0.2.4.0/`:
   `Jellyfin.Plugin.RemoteAccess.dll`, `Mono.Nat.dll`, `Certes.dll`, `BouncyCastle.Cryptography.dll`.
   On Linux, make sure the folder is owned by the `jellyfin` user.
2. Restart Jellyfin.
3. Dashboard → Plugins → **Remote Access Wizard**.

With Docker, UPnP only works with `network_mode: host`.

## License

[GPL-3.0](LICENSE), like the other Jellyfin plugins.
