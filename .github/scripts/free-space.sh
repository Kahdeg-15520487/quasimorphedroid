#!/usr/bin/env bash
set -eu
sudo rm -rf /usr/share/dotnet /usr/local/lib/android /opt/ghc \
  /usr/local/share/boost /usr/local/share/chromium /opt/microsoft /opt/google \
  /opt/hostedtoolcache/CodeQL /usr/share/swift || true
sudo apt-get clean || true
docker system prune -af || true
df -h
