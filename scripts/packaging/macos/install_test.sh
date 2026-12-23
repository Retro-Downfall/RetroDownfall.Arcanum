#!/usr/bin/env bash
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)
temp=$(mktemp -d "${TMPDIR:-/tmp}/arcanum-install-test.XXXXXXXX")
trap 'rm -rf "$temp"' EXIT

export FIXTURE="$temp/fixture"
export HOME="$temp/home"
export PATH="$temp/stubs:$PATH"

mkdir -p "$FIXTURE" "$HOME" "$temp/stubs"

cat > "$temp/stubs/uname" <<'STUB'
#!/bin/bash
case "$1" in
  -s) printf 'Darwin\n' ;;
  -m) printf 'arm64\n' ;;
  *) exit 1 ;;
esac
STUB

cat > "$temp/stubs/curl" <<'STUB'
#!/bin/bash
set -euo pipefail
output=
url=
while (($#)); do
  case "$1" in
    --output) output=$2; shift ;;
    --write-out|--proto|--proto-redir) shift ;;
    https://*) url=$1 ;;
  esac
  shift
done
printf '%s\n' "$url" >> "$FIXTURE/requests"
base=https://github.com/Retro-Downfall/RetroDownfall.Arcanum/releases
tag=$(cat "$FIXTURE/latest")
case "$url" in
  "$base/latest") printf '%s/tag/%s' "$base" "$tag" ;;
  "$base/download/$tag/SHA256SUMS.txt") cp "$FIXTURE/$tag/SHA256SUMS.txt" "$output" ;;
  "$base/download/$tag/arcanum-osx-arm64.zip") cp "$FIXTURE/$tag/arcanum-osx-arm64.zip" "$output" ;;
  *) exit 99 ;;
esac
STUB

cat > "$temp/stubs/codesign" <<'STUB'
#!/bin/bash
printf '%s\n' "$*" >> "$FIXTURE/codesign"
[[ "${FAIL_SIGNATURE:-0}" != 1 ]]
STUB

for command in sudo security; do
  cat > "$temp/stubs/$command" <<'STUB'
#!/bin/bash
touch "$FIXTURE/unexpected-authorization"
exit 1
STUB
done

chmod +x "$temp/stubs/"*

make_release() {
  local tag=$1
  local version=${2:-${tag#v}}
  local release="$FIXTURE/$tag"
  local bundle="$release/arcanum-osx-arm64"
  mkdir -p "$bundle"
  cat > "$bundle/arcanum" <<'STUB'
#!/bin/bash
[[ $# == 1 && $1 == --version ]] || exit 1
STUB
  printf 'printf "%s+fixture\\n"\n' "$version" >> "$bundle/arcanum"
  chmod +x "$bundle/arcanum"
  touch "$bundle/libe_sqlcipher.dylib" "$bundle/libonigwrap.dylib"
  (
    cd "$release"
    zip -qr arcanum-osx-arm64.zip arcanum-osx-arm64
    shasum -a 256 arcanum-osx-arm64.zip > SHA256SUMS.txt
  )
  printf '%s\n' "$tag" > "$FIXTURE/latest"
}

invoke() {
  /bin/bash "$repo/install.sh" "$@"
}

make_release v0.1.0
invoke --dry-run
[[ ! -e "$HOME/.local" ]]
[[ $(wc -l < "$FIXTURE/requests" | tr -d ' ') == 3 ]]
# The fixture records the notarization invocation.
grep -Fq 'notarized' "$FIXTURE/codesign"

mkdir -p "$HOME/.config/arcanum" "$HOME/.local/bin" "$HOME/.local/share/arcanum"
printf 'settings-sentinel\n' > "$HOME/.config/arcanum/arcanum.json"
printf 'grimoire-sentinel\n' > "$HOME/.local/share/arcanum/Grimoire.db"
printf 'user-owned\n' > "$HOME/.local/bin/another-tool"
launcher="$HOME/.local/bin/arcanum"
versions="$HOME/.local/share/arcanum/versions"

printf 'unmanaged-launcher\n' > "$launcher"
if invoke; then
  printf 'Unexpected overwrite of an unmanaged launcher\n' >&2
  exit 1
fi
[[ $(cat "$launcher") == unmanaged-launcher ]]
[[ ! -e "$versions/v0.1.0" ]]
rm "$launcher"

invoke
old=$(readlink "$launcher")
[[ $("$launcher" --version) == 0.1.0+fixture ]]
invoke
[[ $(readlink "$launcher") == "$old" ]]

make_release v0.1.1
printf 'tampered\n' >> "$FIXTURE/v0.1.1/arcanum-osx-arm64.zip"
if invoke; then
  printf 'Unexpected acceptance of a checksum mismatch\n' >&2
  exit 1
fi
[[ $(readlink "$launcher") == "$old" ]]
[[ ! -e "$versions/v0.1.1" ]]

rm "$FIXTURE/v0.1.1/arcanum-osx-arm64.zip"
make_release v0.1.1
if FAIL_SIGNATURE=1 invoke; then
  printf 'Unexpected acceptance of a signer failure\n' >&2
  exit 1
fi
[[ $(readlink "$launcher") == "$old" ]]
[[ ! -e "$versions/v0.1.1" ]]

invoke
[[ $("$launcher" --version) == 0.1.1+fixture ]]
[[ $(readlink "$launcher") != "$old" ]]
[[ $("$old" --version) == 0.1.0+fixture ]]
[[ $(cat "$HOME/.config/arcanum/arcanum.json") == settings-sentinel ]]
[[ $(cat "$HOME/.local/share/arcanum/Grimoire.db") == grimoire-sentinel ]]
[[ $(cat "$HOME/.local/bin/another-tool") == user-owned ]]

current=$(readlink "$launcher")
make_release v0.1.2 0.1.0
if invoke; then
  printf 'Unexpected acceptance of a binary version mismatch\n' >&2
  exit 1
fi
[[ $(readlink "$launcher") == "$current" ]]
[[ ! -e "$versions/v0.1.2" ]]

[[ ! -e "$FIXTURE/unexpected-authorization" ]]
printf 'macOS install checks passed\n'
