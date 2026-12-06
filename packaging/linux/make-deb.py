#!/usr/bin/env python3
"""Builds rackline-server_<version>_<arch>.deb and rackline-server-<version>-linux-<arch>.tar.gz
from a published single-file binary, without dpkg-deb (works on Windows too).

    python make-deb.py <published-dir> <version> <arch: amd64|arm64> <out-dir>
"""
import gzip
import io
import os
import sys
import tarfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
MTIME = int(time.time())


def text(name):
    with open(os.path.join(HERE, name), encoding="utf-8") as f:
        return f.read().replace("\r\n", "\n").encode("utf-8")


def add(tar, path, data=None, mode=0o644, kind=tarfile.REGTYPE):
    info = tarfile.TarInfo(path)
    info.mtime = MTIME
    info.mode = mode
    info.uname = info.gname = "root"
    info.type = kind
    if kind == tarfile.DIRTYPE:
        tar.addfile(info)
        return
    info.size = len(data)
    tar.addfile(info, io.BytesIO(data))


def targz(build):
    buf = io.BytesIO()
    with gzip.GzipFile(fileobj=buf, mode="wb", mtime=MTIME) as gz:
        with tarfile.open(fileobj=gz, mode="w", format=tarfile.GNU_FORMAT) as tar:
            build(tar)
    return buf.getvalue()


def ar(members):
    out = io.BytesIO()
    out.write(b"!<arch>\n")
    for name, data in members:
        header = f"{name:<16}{MTIME:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n"
        out.write(header.encode("ascii"))
        out.write(data)
        if len(data) % 2:
            out.write(b"\n")
    return out.getvalue()


POSTINST = b"""#!/bin/sh
set -e
if [ "$1" = "configure" ]; then
    if ! id rackline >/dev/null 2>&1; then
        adduser --system --group --home /var/lib/rackline --no-create-home --shell /usr/sbin/nologin rackline >/dev/null
    fi
    install -d -m 0750 -o rackline -g rackline /var/lib/rackline
    install -d -m 0700 -o rackline -g rackline /etc/rackline
    if [ -d /run/systemd/system ]; then
        systemctl daemon-reload
        systemctl enable rackline-server >/dev/null 2>&1 || true
        systemctl restart rackline-server || true
    fi
    echo "Rackline Server: 'rackline-server id' pokazuje certyfikat, 'rackline-server init-admin <e-mail>' (przy zatrzymanej usludze: systemctl stop rackline-server) zaklada administratora."
fi
exit 0
"""

PRERM = b"""#!/bin/sh
set -e
if [ -d /run/systemd/system ] && { [ "$1" = "remove" ] || [ "$1" = "upgrade" ]; }; then
    systemctl stop rackline-server >/dev/null 2>&1 || true
fi
exit 0
"""

POSTRM = b"""#!/bin/sh
set -e
# Data (/var/lib/rackline) and keys (/etc/rackline) stay even on purge: they are the customer's encrypted database.
if [ -d /run/systemd/system ]; then
    systemctl daemon-reload >/dev/null 2>&1 || true
fi
exit 0
"""


def main():
    if len(sys.argv) != 5:
        print(__doc__)
        sys.exit(2)
    published, version, arch, out = sys.argv[1:]
    if arch not in ("amd64", "arm64"):
        sys.exit("arch must be amd64 or arm64")
    with open(os.path.join(published, "rackline-server"), "rb") as f:
        binary = f.read()
    os.makedirs(out, exist_ok=True)
    unit = text("rackline-server.service")
    wrapper = text("rackline-server.sh")
    installer = text("install.sh")

    def data(tar):
        for d in ("./opt", "./opt/rackline-server", "./usr", "./usr/bin", "./lib", "./lib/systemd", "./lib/systemd/system"):
            add(tar, d, mode=0o755, kind=tarfile.DIRTYPE)
        add(tar, "./opt/rackline-server/rackline-server", binary, 0o755)
        add(tar, "./usr/bin/rackline-server", wrapper, 0o755)
        add(tar, "./lib/systemd/system/rackline-server.service", unit, 0o644)

    data_tgz = targz(data)
    control = (
        "Package: rackline-server\n"
        f"Version: {version}\n"
        f"Architecture: {arch}\n"
        "Maintainer: Rackline <support@rackline.app>\n"
        "Section: net\n"
        "Priority: optional\n"
        "Depends: adduser, ca-certificates, libicu72 | libicu74 | libicu-dev | libicu76\n"
        f"Installed-Size: {len(binary) // 1024 + 8}\n"
        "Homepage: https://github.com/zaba141/Rackline\n"
        "Description: Rackline Server - shared database and monitoring engine for the Rackline app\n"
        " Encrypted shared database (SQLCipher), device polling, configuration backups\n"
        " and notifications for teams using the Rackline desktop app.\n"
    ).encode("utf-8")

    def ctrl(tar):
        add(tar, "./control", control)
        add(tar, "./postinst", POSTINST, 0o755)
        add(tar, "./prerm", PRERM, 0o755)
        add(tar, "./postrm", POSTRM, 0o755)

    deb = ar([("debian-binary", b"2.0\n"), ("control.tar.gz", targz(ctrl)), ("data.tar.gz", data_tgz)])
    deb_path = os.path.join(out, f"rackline-server_{version}_{arch}.deb")
    with open(deb_path, "wb") as f:
        f.write(deb)

    folder = f"rackline-server-{version}-linux-{'x64' if arch == 'amd64' else 'arm64'}"

    def tarball(tar):
        add(tar, folder, mode=0o755, kind=tarfile.DIRTYPE)
        add(tar, f"{folder}/rackline-server", binary, 0o755)
        add(tar, f"{folder}/rackline-server.sh", wrapper, 0o755)
        add(tar, f"{folder}/rackline-server.service", unit, 0o644)
        add(tar, f"{folder}/install.sh", installer, 0o755)

    tgz_path = os.path.join(out, f"{folder}.tar.gz")
    with open(tgz_path, "wb") as f:
        f.write(targz(tarball))
    print(deb_path)
    print(tgz_path)


if __name__ == "__main__":
    main()
