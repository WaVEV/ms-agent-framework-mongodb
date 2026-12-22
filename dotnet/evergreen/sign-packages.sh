#!/usr/bin/env bash
set -o errexit
set -o pipefail

# Environment variables used as input:
# AUTHENTICODE_KEY_NAME
# AWS_ACCESS_KEY_ID
# AWS_SECRET_ACCESS_KEY
# AWS_SESSION_TOKEN
# GRS_USERNAME
# GRS_PASSWORD
# PACKAGE_VERSION

cd "$(dirname "${BASH_SOURCE[0]}")/.."

aws ecr get-login-password --region us-east-1 | docker login --username AWS --password-stdin 901841024863.dkr.ecr.us-east-1.amazonaws.com

# This script is sourced by Evergreen, so avoid a trap or umask that would leak into the calling shell. The env file
# lives in the git-ignored artifacts/ directory, is readable only by the current user, and is removed after use.
signing_envfile="./artifacts/signing-envfile"
mkdir -p artifacts
(umask 077 && printf 'GRS_CONFIG_USER1_USERNAME=%s\nGRS_CONFIG_USER1_PASSWORD=%s\n' "${GRS_USERNAME}" "${GRS_PASSWORD}" > "${signing_envfile}")

docker run --platform="linux/amd64" --env-file="${signing_envfile}" --rm -v "$(pwd)":/workdir -w /workdir \
  901841024863.dkr.ecr.us-east-1.amazonaws.com/release-infrastructure/garasign-jsign \
  /bin/bash -c "jsign --tsaurl http://timestamp.digicert.com -a ${AUTHENTICODE_KEY_NAME} ./artifacts/nuget/*.${PACKAGE_VERSION}.nupkg"

rm -f "${signing_envfile}"
