#!/usr/bin/env bash
# Called after guest review by installer.py. In a system container the administrator runs it directly.
set -euo pipefail
install_docker() {
  umask 022
  local os_id os_like codename
  os_id="$(. /etc/os-release && echo "${ID:-}")"
  os_like="$(. /etc/os-release && echo "${ID_LIKE:-}")"
  log "Installing Docker Engine from download.docker.com"
  case " $os_id $os_like " in
    *" rhel "*|*" centos "*|*" rocky "*|*" almalinux "*)
      dnf -y install dnf-plugins-core
      dnf config-manager --add-repo https://download.docker.com/linux/rhel/docker-ce.repo
      dnf -y install docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
      ;;
    *" debian "*|*" ubuntu "*)
      [ "$os_id" = "ubuntu" ] || [ "$os_id" = "debian" ] || die "Automatic Docker installation supports Debian and Ubuntu, not $os_id."
      codename="$(. /etc/os-release && echo "${VERSION_CODENAME:-}")"
      apt-get update
      apt-get install -y ca-certificates curl
      install -m 0755 -d /etc/apt/keyrings
      curl -fsSL "https://download.docker.com/linux/$os_id/gpg" -o /etc/apt/keyrings/docker.asc
      chmod a+r /etc/apt/keyrings/docker.asc
      echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/$os_id $codename stable" \
        > /etc/apt/sources.list.d/docker.list
      apt-get update
      apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
      ;;
    *) die "Automatic Docker installation supports RHEL/Rocky/Alma, Debian and Ubuntu. Install Docker Engine manually." ;;
  esac
  systemctl enable --now docker
}


if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  . "$(dirname "$0")/lib.sh"
  require_root
  ! command -v docker >/dev/null 2>&1 || die "Docker is already installed. Continue with install.sh."
  install_docker
  docker run --rm hello-world >/dev/null || die "Docker is installed but cannot start containers here. Ask your hosting team to allow nested containers, or use a dedicated Linux VM."
  log "Docker works. Continue with install.sh."
fi
