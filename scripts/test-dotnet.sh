#!/usr/bin/env sh
set -eu
image="mcr.microsoft.com/dotnet/sdk:10.0-resolute@sha256:d203e2986fa0c251d9b8b67d2b8863e1305ed2f5609b79c9fa7c5e9191b9b990"
root="$(cd "$(dirname "$0")/.." && pwd)"
exec docker run --rm ${DOCKER_ARGS:-} \
  -v "$root":/repo:ro \
  -v dotwire-nuget:/root/.nuget/packages \
  "$image" \
  sh -c 'mkdir /src && tar -C /repo --exclude=bin --exclude=obj --exclude=node_modules --exclude=.git -cf - . \
    | tar -C /src -xf - && cd /src && dotnet test dotwire.slnx "$@"' sh "$@"