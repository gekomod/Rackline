#!/bin/sh
# Rackline Server — installation from the tar.gz package (Debian, Ubuntu, RHEL/Alma/Rocky, other systemd distributions).
#   sudo ./install.sh              install / update and start the service
#   sudo ./install.sh --no-start   install only (containers, first configuration by hand)
# Data: /var/lib/rackline (encrypted). Keys: /etc/rackline — back them up SEPARATELY from the data.
set -eu

NO_START=0
[ "${1:-}" = "--no-start" ] && NO_START=1
HERE="$(cd "$(dirname "$0")" && pwd)"

if [ "$(id -u)" != "0" ]; then
    echo "Uruchom jako root: sudo $0" >&2
    exit 1
fi

if ! id rackline >/dev/null 2>&1; then
    useradd --system --home-dir /var/lib/rackline --no-create-home --shell /usr/sbin/nologin rackline 2>/dev/null \
        || useradd -r -d /var/lib/rackline -M -s /sbin/nologin rackline
fi

UPDATING=0
[ -f /opt/rackline-server/rackline-server ] && UPDATING=1
if [ "$UPDATING" = "1" ] && command -v systemctl >/dev/null 2>&1 && systemctl is-active --quiet rackline-server 2>/dev/null; then
    systemctl stop rackline-server
fi

install -d -m 0755 /opt/rackline-server
install -m 0755 "$HERE/rackline-server" /opt/rackline-server/rackline-server
install -m 0755 "$HERE/rackline-server.sh" /usr/local/bin/rackline-server
install -d -m 0750 -o rackline -g rackline /var/lib/rackline
install -d -m 0700 -o rackline -g rackline /etc/rackline

if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then
    install -m 0644 "$HERE/rackline-server.service" /etc/systemd/system/rackline-server.service
    systemctl daemon-reload
    systemctl enable rackline-server >/dev/null 2>&1
    if [ "$NO_START" = "0" ]; then
        systemctl restart rackline-server
        echo "Rackline Server działa: systemctl status rackline-server"
    fi
else
    echo "Brak systemd — uruchom ręcznie jako użytkownik rackline: /opt/rackline-server/rackline-server"
fi

cat <<EOF

Rackline Server zainstalowany.
  Certyfikat i identyfikator:   rackline-server id
  Pierwszy administrator:        systemctl stop rackline-server
                                 rackline-server init-admin admin@firma.pl "Imię Nazwisko"
                                 systemctl start rackline-server
  albo przenieś bazę z aplikacji (Ustawienia → Serwer Rackline) z kodem z /etc/rackline/setup.code
  Port: 8743 (HTTPS) — otwórz go w zaporze dla komputerów z aplikacją.
  Kopia: /var/lib/rackline (dane) i /etc/rackline (klucze) — przechowuj je OSOBNO.
EOF
