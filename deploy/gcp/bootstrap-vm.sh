#!/usr/bin/env bash
set -euo pipefail

if ! swapon --show | grep -q '^/swapfile '; then
  if [[ ! -f /swapfile ]]; then
    sudo fallocate -l 2G /swapfile
    sudo chmod 600 /swapfile
    sudo mkswap /swapfile
  fi
  sudo swapon /swapfile
fi

if ! grep -q '^/swapfile ' /etc/fstab; then
  echo '/swapfile none swap sw 0 0' | sudo tee -a /etc/fstab >/dev/null
fi

echo 'vm.swappiness=20' | sudo tee /etc/sysctl.d/99-plantops-swap.conf >/dev/null
sudo sysctl -p /etc/sysctl.d/99-plantops-swap.conf >/dev/null

if ! command -v docker >/dev/null 2>&1; then
  curl -fsSL https://get.docker.com | sudo sh
fi

sudo systemctl enable --now docker
sudo usermod -aG docker "$USER" || true
sudo mkdir -p /opt/plantops
sudo chown -R "$USER:$USER" /opt/plantops
