#!/bin/bash
set -euo pipefail
umask 077

release_base=https://github.com/Retro-Downfall/RetroDownfall.Arcanum/releases
release_tag_pattern='^v[0-9]+\.[0-9]+\.[0-9]+$'
archive_root=arcanum-osx-arm64
archive_name="$archive_root.zip"
signing_requirement='anchor apple generic and certificate leaf[subject.OU] = "KSWG22LRH8" and certificate leaf[field.1.2.840.113635.100.6.1.13] exists'

fail() {
  printf 'Arcanum installer: %s\n' "$*" >&2
  exit 1
}

case "${1:-}" in
  -h|--help)
    printf 'Usage: bash install.sh [--dry-run]\nInstall the latest stable macOS release under your home directory.\n--dry-run verifies the download without installing it.\n'
    exit 0
    ;;
  --dry-run) dry_run=true; shift ;;
  "") dry_run=false ;;
  *) fail 'Usage: bash install.sh [--dry-run]' ;;
esac

(($# == 0)) || fail 'Usage: bash install.sh [--dry-run]'
[[ "$(uname -s)" == Darwin && "$(uname -m)" == arm64 ]] ||
  fail 'This installer requires an Apple Silicon Mac and a native arm64 terminal.'
((EUID != 0)) || fail 'Run this installer as your regular macOS user.'
[[ "${HOME:-}" == /* && -d "$HOME" ]] || fail 'An existing absolute home directory is required.'

temp=$(mktemp -d "${TMPDIR:-/tmp}/arcanum-install.XXXXXXXX")
stage=
pointer=
lock=

cleanup() {
  if [[ -n "$pointer" ]]; then rm -rf -- "$pointer"; fi
  if [[ -n "$stage" ]]; then rm -rf -- "$stage"; fi
  if [[ -n "$lock" ]]; then rmdir -- "$lock"; fi
  rm -rf -- "$temp"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

download() {
  curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' "$@"
}

release_url=$(download --output /dev/null --write-out '%{url_effective}' "$release_base/latest")
tag=${release_url#"$release_base/tag/"}
[[ "$tag" =~ $release_tag_pattern && "$release_url" == "$release_base/tag/$tag" ]] ||
  fail 'GitHub did not resolve to a stable Arcanum release.'

download_base="$release_base/download/$tag"
download --output "$temp/SHA256SUMS.txt" "$download_base/SHA256SUMS.txt"
download --output "$temp/$archive_name" "$download_base/$archive_name"

expected=$(awk -v name="$archive_name" '
  $2 == name || $2 == "*" name { print tolower($1); count++ }
  END { if (count != 1) exit 1 }
' "$temp/SHA256SUMS.txt") || fail "The release checksum manifest must name $archive_name exactly once."
[[ "$expected" =~ ^[a-f0-9]{64}$ ]] || fail "Invalid SHA-256 in the release checksum manifest."
actual=$(shasum -a 256 "$temp/$archive_name")
[[ "${actual%% *}" == "$expected" ]] || fail "SHA-256 mismatch for $archive_name."

unzip -Z -1 "$temp/$archive_name" > "$temp/entries"
while IFS= read -r entry; do
  [[ "$entry" == "$archive_root/"* && "/$entry/" != *'/../'* && "$entry" != *'\'* ]] ||
    fail 'The release archive contains an unexpected path.'
done < "$temp/entries"
unzip -Z -l "$temp/$archive_name" | awk '$1 ~ /^l/ { links = 1 } END { exit links }' ||
  fail 'The release archive contains a symbolic link.'

ditto -x -k "$temp/$archive_name" "$temp/unpacked"
bundle="$temp/unpacked/$archive_root"
[[ -d "$bundle" && -x "$bundle/arcanum" ]] || fail 'The release archive does not contain the Arcanum CLI.'
for component in arcanum libe_sqlcipher.dylib libonigwrap.dylib; do
  [[ -f "$bundle/$component" && ! -L "$bundle/$component" ]] ||
    fail "The release archive does not contain the expected $component file."
  codesign --verify --strict -R="$signing_requirement" "$bundle/$component"
done
codesign -vvvv -R='notarized' --check-notarization "$bundle/arcanum"

mkdir "$temp/smoke-home"
version=$(env -i HOME="$temp/smoke-home" PATH=/usr/bin:/bin "$bundle/arcanum" --version)
[[ "${version%%+*}" == "${tag#v}" ]] || fail "The validated CLI version does not match the release tag $tag."

if [[ "$dry_run" == true ]]; then
  printf 'Verified %s (%s).\n' "$tag" "$version"
  exit 0
fi

bin="$HOME/.local/bin"
versions="$HOME/.local/share/arcanum/versions"
destination="$versions/$tag"
target="$destination/$archive_root/arcanum"
launcher="$bin/arcanum"
marker=.arcanum-archive-sha256

for path in "$HOME/.local" "$HOME/.local/share" "$HOME/.local/share/arcanum" "$bin" "$versions"; do
  [[ ! -L "$path" && ( ! -e "$path" || -d "$path" ) ]] ||
    fail "Installation path is not a regular directory. Review $path."
done

managed_launcher() {
  local existing relative old_tag
  [[ -L "$launcher" ]] || return 1
  existing=$(readlink "$launcher")
  relative=${existing#"$versions/"}
  old_tag=${relative%%/*}
  [[ "$old_tag" =~ $release_tag_pattern && "$existing" == "$versions/$old_tag/$archive_root/arcanum" ]] &&
    [[ -d "$versions/$old_tag" && ! -L "$versions/$old_tag" && -f "$versions/$old_tag/$marker" ]]
}

if [[ -e "$launcher" || -L "$launcher" ]]; then
  managed_launcher || fail "An existing launcher is outside this installer's control. Review $launcher."
fi

mkdir -p "$bin" "$versions"
install_lock="$versions/.install-lock"
mkdir "$install_lock" || fail "Another installation owns $install_lock."
lock="$install_lock"

if [[ -e "$destination" || -L "$destination" ]]; then
  [[ -d "$destination" && ! -L "$destination" && -f "$destination/$marker" &&
    ! -L "$destination/$marker" && ! -L "$destination/$archive_root" &&
    "$(cat "$destination/$marker")" == "$expected" ]] ||
    fail "A different installation already occupies $destination."
  diff -qr "$bundle" "$destination/$archive_root" > /dev/null ||
    fail "The existing release differs from the validated archive. Review $destination."
else
  stage=$(mktemp -d "$versions/.staging.XXXXXXXX")
  ditto "$bundle" "$stage/$archive_root"
  printf '%s\n' "$expected" > "$stage/$marker"
  mv "$stage" "$destination"
  stage=
fi

if [[ -e "$launcher" || -L "$launcher" ]]; then
  managed_launcher || fail "An existing launcher is outside this installer's control. Review $launcher."
  if [[ "$(readlink "$launcher")" != "$target" ]]; then
    pointer=$(mktemp -d "$bin/.arcanum-link.XXXXXXXX")
    ln -s "$target" "$pointer/arcanum"
    mv -fh "$pointer/arcanum" "$launcher"
  fi
else
  ln -s "$target" "$launcher"
fi

printf 'Arcanum %s is available at %s\n' "$version" "$launcher"
