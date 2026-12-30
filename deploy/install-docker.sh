#!/usr/bin/env bash
# Called after guest review by installer.py. In a system container the administrator runs it directly.
set -euo pipefail
NESTING="In a system container, the host must allow nesting, and keyctl if the container is unprivileged. If both are on, update the host. Then run this script again, or use a dedicated Linux VM."
# Packages start the service on Debian and Ubuntu, not on Rocky, AlmaLinux and RHEL.
start_docker() {
  systemctl enable --now docker || die "Docker is installed but does not start here. $NESTING"
}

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
  start_docker
}


if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  . "$(dirname "$0")/lib.sh"
  require_root
  # Run it again after changing the container settings. An installed Docker is kept and only tested.
  if ! command -v docker >/dev/null 2>&1; then install_docker; else start_docker; fi
  docker run --rm hello-world >/dev/null || die "Docker is installed but cannot start a test container. Check that it can reach Docker Hub. $NESTING"
  log "Docker works. Continue with install.sh."
fi
