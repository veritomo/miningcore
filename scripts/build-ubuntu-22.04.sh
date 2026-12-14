#!/bin/bash

# dotnet 6 or higher is included in Ubuntu 22.04 and up

# install dev-dependencies
sudo apt-get update; \
  sudo apt-get -y install dotnet-sdk-6.0 git cmake build-essential libssl-dev pkg-config libboost-all-dev libsodium-dev libzmq5

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILDIR=${1:-"$REPO_ROOT/build"}
if [[ "$BUILDIR" != /* ]]; then
  BUILDIR="$(pwd)/$BUILDIR"
fi

(cd "$REPO_ROOT/src/Miningcore" && \
echo "Building into $BUILDIR" && \
dotnet publish -c Release --framework net6.0 -o "$BUILDIR")
