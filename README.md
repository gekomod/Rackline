<p align="center">
  <img src="docs/logo.svg" width="64" alt="Rackline">
</p>

<h1 align="center">Rackline</h1>

<p align="center">
  <b>Every client's servers, switches and routers in one window.</b><br>
  A Windows app for MSPs and network admins.
</p>

<p align="center">
  <a href="https://github.com/gekomod/Rackline/releases/latest"><img src="https://img.shields.io/github/v/release/gekomod/Rackline?color=4f46e5" alt="Release"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-4f46e5" alt="Windows">
  <img src="https://img.shields.io/badge/license-MIT-12b76a" alt="MIT">
</p>

<p align="center">
  🇬🇧 English · <a href="README.pl.md">🇵🇱 Polski</a>
</p>

<p align="center">
  <img src="docs/screenshots/overview.png" alt="Rackline overview" width="900">
</p>

## Download

| Package | Size |
| --- | --- |
| [**Rackline-Setup-3.2.0-x64.msi**](https://github.com/gekomod/Rackline/releases/latest) — Windows installer | 86 MB |
| `winget install Rackline.Console` | — |
| [**Rackline-Server-Setup-3.18.1.exe**](https://github.com/gekomod/Rackline/releases/latest) — Rackline Server for Windows (also as MSI) | 53 MB |
| [rackline-server_3.18.1_amd64.deb / _arm64.deb, .tar.gz](https://github.com/gekomod/Rackline/releases/latest) — Rackline Server for Linux (Debian, Ubuntu, RHEL; Docker) | 46 MB |

## Features

- **Real-time monitoring** — SNMP v2c/v3, ICMP, WMI and SSH; CPU, memory, temperature, port traffic and PoE every 60 s.
- **Tabbed SSH / Telnet console** — per-vendor command snippets, broadcast to many sessions, session recording.
- **Automatic config backups** — daily running-config backups, change detection, line-by-line diff, one-click restore.
- **Port configuration** — state, description, VLANs (access/trunk), PoE and speed for MikroTik, Allied Telesis and Cisco, with a change summary before applying.
- **Linux updates over SSH** — list of pending apt / dnf / yum packages with security fixes marked, upgrade all or selected packages, reboot when required.
- **MikroTik firewall, DHCP and WireGuard** — filter and NAT rules with counters, port forwarding, static DHCP leases, WireGuard clients with keys and a ready client config.
- **MikroTik routing, queues and diagnostics** — static routes with OSPF/BGP neighbour status, simple queues (bandwidth limits), ping, traceroute and Torch run from the router.
- **MikroTik scripts, CAPsMAN and containers** — router scripts with an editor and the scheduler, CAPsMAN access points, radios and Wi-Fi clients, RouterOS containers (start / stop, autostart, add from an image).
- **Server firmware (Dell, HPE)** — component versions compared with the Dell catalog and the HPE repository, verified package download and install through Redfish (iDRAC8/9, iLO 6), own package upload.
- **Network topology** — discovered from LLDP/CDP at layer 2 and 3.
- **Alerts and on-call** — thresholds, maintenance windows; e-mail, Telegram, Discord, Slack, Microsoft Teams and webhooks with your own JSON template.
- **Helpdesk tickets** — a problem lasting longer than N minutes opens a ticket by e-mail (or webhook) and closes it in the same thread when resolved; ticket address per client.
- **Certificates and deadlines** — HTTPS certificates of device web interfaces, service checks, warranties, licences and domains, with alerts 30 and 7 days ahead.
- **Firewalls** — FortiGate, pfSense and OPNsense: CPU, memory, sessions, IPsec VPN tunnels with an alert when one goes down, HA cluster, configuration backups.
- **NetFlow / IPFIX / sFlow** — top hosts, conversations and services of each router and firewall for the last hour, day or week.
- **Prometheus / Grafana** — `/metrics` on Rackline Server with a per-company token and a ready `prometheus.yml`.
- **Public status page per client** — current state and 90-day availability, without addresses or alert details.
- **Multi-client** — separate client environments, roles, credential vault, Microsoft Entra ID sign-in.
- **English and Polish interface** — follows the Windows language or the choice in Settings → General.
- **Rackline Server for teams** — one shared, encrypted database for the whole team on Windows or Linux; the server polls devices, keeps configuration backups and sends notifications, the apps sign in to it and see each other's changes live.

## Supported vendors

Cisco (IOS, IOS-XE, NX-OS) · MikroTik RouterOS · Fortinet FortiGate · pfSense · OPNsense · HPE/Aruba (ArubaOS-Switch, AOS-CX) · Juniper Junos · Ubiquiti UniFi · Dell iDRAC · HPE iLO · Windows Server · Linux · Proxmox VE · VMware ESXi · Hyper-V · Synology · QNAP · UPS (APC, UPS-MIB)

## Screenshots

| Overview | Devices |
| --- | --- |
| ![](docs/screenshots/overview.png) | ![](docs/screenshots/devices.png) |
| **Topology** | **Config backups** |
| ![](docs/screenshots/topology.png) | ![](docs/screenshots/backups.png) |

## System requirements

| | |
| --- | --- |
| OS | Windows 10 22H2 or Windows 11, 64-bit |
| CPU | 2 cores, x64 |
| Memory | 500 MB |
| Disk | 500 MB |
| Runtime | .NET 8 Desktop Runtime (bundled) |
| Network | UDP 161/162, 514 · TCP 22, 443 |

## Pricing

| Community | MSP | Enterprise |
| --- | --- | --- |
| **Free** · up to 50 devices, 1 user, MIT | **$1 / device / mo** · unlimited clients, 25 users | **Custom** · HA server, audit, 24/7 SLA |

## FAQ

<details><summary>Is Rackline open source?</summary>
Yes, the code is MIT-licensed. The Customer plan needs no key (50 devices, 1 user); Pro and Master are an offline license key (Settings → License) that lifts the limits and adds reports, templates and support.
</details>
<details><summary>Where are device passwords stored?</summary>
In an AES-256 encrypted vault on your PC or your own server. Credentials never leave your infrastructure.
</details>
<details><summary>Do I need a server?</summary>
No. The app alone is enough when working solo. Rackline Server (Windows service, Linux package or Docker image) is for teams: one shared database, monitoring that runs without any app open, and an existing app database can be moved onto it from Settings → Rackline Server.
</details>
<details><summary>How is the server database protected?</summary>
It is encrypted (SQLCipher, AES-256) with a key bound to that server's installation — not to the license number. The key folder is separate from the data folder: a copy of the data alone cannot be opened. A recovery key, shown once at installation, moves the database to a new machine.
</details>

## Changelog

**3.2.0** — 2026-11-28
- New: config version diff and restore
- New: Juniper Junos module via NETCONF
- Fix: SSH reconnect after PC sleep

[All releases →](https://github.com/gekomod/Rackline/releases)

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE) © 2026 Rackline
