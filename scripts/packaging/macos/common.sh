#!/usr/bin/env bash
# Shared helpers for macOS packaging (signing, notarization, version helpers).
# shellcheck shell=bash

set -euo pipefail

# Keep the app-specific password out of every dotnet, codesign, security, and inspection child.
# It is needed only once, on notarytool's stdin, and shell variables are not exported by default.
NOTARY_APP_SPECIFIC_PASSWORD="${APPLE_APP_SPECIFIC_PASSWORD:-}"
unset APPLE_APP_SPECIFIC_PASSWORD

PACKAGING_MACOS_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# Consumed by build-arcanum.sh and build-app-dmg.sh after they source this file; shellcheck
# cannot see those readers when it lints common.sh on its own.
# shellcheck disable=SC2034
REPO_ROOT="$(cd "$PACKAGING_MACOS_DIR/../../.." && pwd)"

require_cmd() {
  local cmd="$1"
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "error: required command not found: $cmd" >&2
    exit 1
  fi
}

# Allowed: 0.1.0 | 0.1.0-beta | 0.1.0-beta.1
# Rejected: 0.1-beta | 0.1.0+build.42 | empty
validate_semver() {
  local version="$1"
  if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
    echo "error: invalid SemVer '$version' (expected MAJOR.MINOR.PATCH or MAJOR.MINOR.PATCH-prerelease; no +build metadata)" >&2
    exit 1
  fi
  if [[ "$version" == *+* ]]; then
    echo "error: SemVer build metadata (+...) is not allowed: '$version'" >&2
    exit 1
  fi
}

# 0.1.0-beta.1 -> 0.1.0
marketing_version_from_semver() {
  local version="$1"
  echo "${version%%-*}"
}

require_signing_env() {
  local missing=0
  local key
  for key in APPLE_SIGNING_IDENTITY APPLE_ID APPLE_TEAM_ID; do
    if [[ -z "${!key:-}" ]]; then
      echo "error: missing required env var: $key" >&2
      missing=1
    fi
  done

  if [[ -z "$NOTARY_APP_SPECIFIC_PASSWORD" ]]; then
    echo "error: missing required env var: APPLE_APP_SPECIFIC_PASSWORD" >&2
    missing=1
  fi

  if [[ "$missing" -ne 0 ]]; then
    exit 1
  fi
  if [[ "${APPLE_SIGNING_IDENTITY}" != Developer\ ID\ Application:* ]]; then
    echo "error: APPLE_SIGNING_IDENTITY must be a Developer ID Application identity" >&2
    echo "  got: ${APPLE_SIGNING_IDENTITY}" >&2
    exit 1
  fi
}

# --- Local (development) signing ---------------------------------------------------------------
#
# require_signing_env above builds a release identity out of repository secrets. Local signing
# instead uses whatever certificate the operator already has in Keychain Access, which is what an
# Apple Development certificate is for: it signs, and the result runs on the machines that trust
# that certificate, but Apple will not notarize it and Gatekeeper on a clean Mac will reject it.
# Nothing produced on this path is a release artifact, and the notarize/staple steps stay off.

# Identity common-name prefixes a local signature may use. Developer ID Application is allowed
# because signing locally with the release certificate is a legitimate rehearsal of the hardened
# runtime and entitlements; it still does not notarize.
LOCAL_SIGNING_IDENTITY_PREFIXES=(
  "Developer ID Application:"
  "Apple Distribution:"
  "Apple Development:"
  "Mac Developer:"
)

# Common name of the identity local signing resolved, for logging only. codesign is handed the
# certificate's SHA-1 instead, which stays unambiguous when two certificates share a common name.
LOCAL_SIGNING_IDENTITY_NAME=""
LOCAL_SIGNING_IDENTITY_EXPLICIT=0

# Emits "<sha1> <common name>" for every usable codesigning identity in the keychain search list.
# `find-identity -v` already filters to currently valid certificates that have their private key,
# so everything printed here can actually sign.
keychain_codesigning_identities() {
  security find-identity -v -p codesigning |
    sed -n 's/^[[:space:]]*[0-9][0-9]*)[[:space:]]*\([0-9A-Fa-f]\{40\}\)[[:space:]]*"\(.*\)"[[:space:]]*$/\1 \2/p'
}

# Resolves APPLE_SIGNING_IDENTITY from Keychain Access. When APPLE_SIGNING_IDENTITY is already set
# it acts as a selector -- an exact common name or a SHA-1 -- and must match an installed identity.
# Otherwise exactly one installed identity may carry an allowed prefix, so a machine holding both a
# development and a Developer ID certificate has to say which one it means rather than be guessed at.
require_local_signing_identity() {
  require_cmd security
  require_cmd codesign

  if [[ -n "${APPLE_SIGNING_IDENTITY:-}" ]]; then
    LOCAL_SIGNING_IDENTITY_EXPLICIT=1
  fi

  local -a identities=()
  local line
  while IFS= read -r line; do
    identities+=("$line")
  done < <(keychain_codesigning_identities)

  if ((${#identities[@]} == 0)); then
    echo "error: no code signing identity is installed in Keychain Access." >&2
    echo "  Import the certificate *and* its private key into the login keychain, then confirm with:" >&2
    echo "    security find-identity -v -p codesigning" >&2
    echo "  A certificate imported without its private key, or one whose Apple WWDR intermediate is" >&2
    echo "  missing, does not appear in that list and cannot sign." >&2
    exit 1
  fi

  local -a matches=()
  local hash name prefix

  for line in "${identities[@]}"; do
    hash="${line%% *}"
    name="${line#* }"

    if [[ -n "${APPLE_SIGNING_IDENTITY:-}" ]]; then
      if [[ "$name" == "$APPLE_SIGNING_IDENTITY" || "$hash" == "$APPLE_SIGNING_IDENTITY" ]]; then
        matches+=("$line")
      fi
      continue
    fi

    for prefix in "${LOCAL_SIGNING_IDENTITY_PREFIXES[@]}"; do
      if [[ "$name" == "$prefix"* ]]; then
        matches+=("$line")
        break
      fi
    done
  done

  if ((${#matches[@]} == 0)); then
    if [[ -n "${APPLE_SIGNING_IDENTITY:-}" ]]; then
      echo "error: APPLE_SIGNING_IDENTITY matches no installed identity: ${APPLE_SIGNING_IDENTITY}" >&2
    else
      echo "error: no Apple signing identity among the installed certificates." >&2
      echo "  Expected a common name starting with one of: ${LOCAL_SIGNING_IDENTITY_PREFIXES[*]}" >&2
    fi
    echo "  Installed:" >&2
    printf '    %s\n' "${identities[@]}" >&2
    exit 1
  fi

  if ((${#matches[@]} > 1)); then
    echo "error: more than one identity matched; set APPLE_SIGNING_IDENTITY to the one to use." >&2
    printf '    %s\n' "${matches[@]}" >&2
    exit 1
  fi

  APPLE_SIGNING_IDENTITY="${matches[0]%% *}"
  LOCAL_SIGNING_IDENTITY_NAME="${matches[0]#* }"
  CODESIGN_TIMESTAMP_ARG="--timestamp=none"

  echo "==> Local signing identity from Keychain Access: $LOCAL_SIGNING_IDENTITY_NAME"
  echo "    certificate SHA-1 $APPLE_SIGNING_IDENTITY; output is NOT notarized and NOT releasable"
}

# A release signature carries a secure timestamp from Apple's TSA so it survives the certificate's
# own expiry, and notarization rejects a signature without one. A local signature is never
# distributed and is often made offline, where reaching the TSA is a hard failure rather than a
# warning, so require_local_signing_identity turns it off.
CODESIGN_TIMESTAMP_ARG="--timestamp"

codesign_item() {
  codesign_items "${2:-}" "${3:-runtime}" "$1"
}

codesign_items() {
  local entitlements="$1"
  local options="$2"
  shift 2
  local -a args=(
    --force
    --options "$options"
    "$CODESIGN_TIMESTAMP_ARG"
    --sign "$APPLE_SIGNING_IDENTITY"
  )
  if [[ -n "$entitlements" ]]; then
    args+=(--entitlements "$entitlements")
  fi
  codesign "${args[@]}" "$@"
}

local_signature_team() {
  local target="$1"
  local signature team
  if ! signature="$(codesign --display --verbose=4 "$target" 2>&1)"; then
    echo "error: could not inspect the locally signed Mach-O's TeamIdentifier: $target" >&2
    return 1
  fi
  team="$(sed -n 's/^TeamIdentifier=//p' <<<"$signature")"
  if [[ "$team" =~ ^[A-Z0-9]{10}$ || ( "$team" == "not set" && "$LOCAL_SIGNING_IDENTITY_EXPLICIT" -eq 1 ) ]]; then
    printf '%s\n' "$team"
  else
    echo "error: locally signed Mach-O has no valid TeamIdentifier: $target" >&2
    echo "  Explicitly select a custom local identity with APPLE_SIGNING_IDENTITY." >&2
    return 1
  fi
}

# Reorders MACHO_PATHS deepest-first into MACHO_PATHS_ORDERED. Globals rather than parameters because
# macOS ships bash 3.2, which has no namerefs and no way to return an array; $1 names the caller for
# the error message. `find` alone will not do: its walk is pre-order, not depth-first, so it emits a
# directory's own files before descending into that directory's subdirectories, and the shallow
# dependents come back before the libraries they load.
#
# The ordering is done in-shell rather than through a NUL-delimited pipeline: BSD `cut` has no `-z`
# and one-true-awk stores RS="\0" as the empty string, so on the only OS that runs this script the
# pipeline emitted nothing at all — which then either aborted the release on bash 3.2 (`sorted:
# unbound variable`) or, on a newer bash, silently signed nothing but the main executable. Parameter
# expansion never word-splits, so paths with spaces are safe without a delimiter.
order_macho_paths_deepest_first() {
  local context="$1"
  MACHO_PATHS_ORDERED=()
  if ((${#MACHO_PATHS[@]} == 0)); then
    return 0
  fi

  local -a depths=()
  local entry
  local separators
  local max_depth=0
  for entry in "${MACHO_PATHS[@]}"; do
    separators="${entry//[!\/]/}"
    depths+=("${#separators}")
    if ((${#separators} > max_depth)); then
      max_depth=${#separators}
    fi
  done

  local level
  local index
  for ((level = max_depth; level >= 0; level--)); do
    for ((index = 0; index < ${#MACHO_PATHS[@]}; index++)); do
      if ((depths[index] == level)); then
        MACHO_PATHS_ORDERED+=("${MACHO_PATHS[index]}")
      fi
    done
  done

  # A reordering that drops entries would sign a partial tree and leave the rest unsigned inside an
  # archive that `codesign --verify` still calls valid, because it only inspects the main binary.
  # Fail loudly instead.
  if ((${#MACHO_PATHS_ORDERED[@]} != ${#MACHO_PATHS[@]})); then
    echo "error: $context: depth ordering kept ${#MACHO_PATHS_ORDERED[@]} of ${#MACHO_PATHS[@]} Mach-O files; refusing to sign a partial tree" >&2
    exit 1
  fi
}

# Sign files remaining in a .app's code directory, then the main executable and bundle.
# The assembler moves published licenses to Resources; native and managed code stays in MacOS
# and needs the same deepest-first ordering and partial-tree guard as sign_publish_dir.
sign_app_bundle() {
  local app_path="$1"
  local entitlements="${2:-}"
  local macos_dir="$app_path/Contents/MacOS"
  local executable_name
  executable_name="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$app_path/Contents/Info.plist")"

  require_cmd file
  require_cmd codesign

  # Everything under Contents/MacOS except the main apphost, which is signed after all of it.
  #
  # Not "every Mach-O" -- everything. Contents/MacOS is the bundle's executables directory, and
  # codesign seals every file in it as nested code regardless of what the file actually is. These apps
  # are not Native AOT, so that directory holds several hundred managed assemblies beside the dylibs,
  # and the first release to reach this point failed on Microsoft.CSharp.dll being unsigned. Narrowing
  # the fix to Mach-O plus .dll then failed on a .pdb, which is how the real rule showed itself: file
  # type is not the question, location is.
  #
  # Signing a managed assembly is not the same operation as signing a Mach-O -- there is nowhere in a
  # PE file to embed a signature, so codesign attaches a detached one and the seal covers it -- but it
  # still has to happen, and it still has to happen before the executable that sits above them.
  #
  # The bundle assembler deletes .pdb files before this runs, so what is left is what ships.
  MACHO_PATHS=()
  local file
  local base
  while IFS= read -r -d '' file; do
    base="$(basename "$file")"
    if [[ "$base" == "$executable_name" ]]; then
      continue
    fi
    MACHO_PATHS+=("$file")
  done < <(find "$macos_dir" -type f -print0)

  order_macho_paths_deepest_first sign_app_bundle

  echo "==> Signing ${#MACHO_PATHS_ORDERED[@]} nested code item(s) under $macos_dir"

  local path
  for path in "${MACHO_PATHS_ORDERED[@]+"${MACHO_PATHS_ORDERED[@]}"}"; do
    codesign_item "$path" "$entitlements"
  done

  codesign_item "$macos_dir/$executable_name" "$entitlements"
  codesign_item "$app_path" "$entitlements"

  codesign --verify --strict --deep --verbose=4 "$app_path"
}

# Sign a flat publish/stage directory (CLI zip): nested Mach-Os first, main executable last.
# Discovers regular files via `file`; verifies each with codesign --verify --strict --verbose=2.
sign_publish_dir() {
  local dir="$1"
  local entitlements="${2:-}"
  local main_name="${3:-arcanum}"
  local local_sign="${4:-0}"
  local main_path="$dir/$main_name"

  if [[ ! -d "$dir" ]]; then
    echo "error: sign_publish_dir: not a directory: $dir" >&2
    exit 1
  fi
  if [[ ! -f "$main_path" ]]; then
    echo "error: sign_publish_dir: main executable not found: $main_path" >&2
    exit 1
  fi

  require_cmd file
  require_cmd codesign

  MACHO_PATHS=()
  local file
  while IFS= read -r -d '' file; do
    if [[ "$file" == "$main_path" ]]; then
      continue
    fi
    if file -b "$file" | grep 'Mach-O' >/dev/null; then
      MACHO_PATHS+=("$file")
    fi
  done < <(find "$dir" -type f -print0)

  # Deepest paths first so nested dylibs are signed before dependents / main.
  order_macho_paths_deepest_first sign_publish_dir

  local nested_count="${#MACHO_PATHS_ORDERED[@]}"
  if [[ "$local_sign" -eq 1 && "$nested_count" -gt 0 ]]; then
    # Reuse the signer process for sibling Mach-Os to reduce private-key authorizations.
    echo "==> Signing $nested_count nested Mach-O item(s)"
    codesign_items "$entitlements" runtime "${MACHO_PATHS_ORDERED[@]}" || return
  fi

  local path
  for path in "${MACHO_PATHS_ORDERED[@]+"${MACHO_PATHS_ORDERED[@]}"}"; do
    if [[ "$local_sign" -ne 1 ]]; then
      echo "==> Signing nested Mach-O: $path"
      codesign_item "$path" "$entitlements" || return
    fi
    codesign --verify --strict --verbose=2 "$path" || return
  done

  local sibling_team="" main_options=runtime
  if [[ "$local_sign" -eq 1 && "$nested_count" -gt 0 ]]; then
    # The same identity signs the whole publish. Inspect a signed sibling before
    # selecting the main options so the executable only needs to be signed once.
    sibling_team="$(local_signature_team "${MACHO_PATHS_ORDERED[0]}")" || return
    if [[ "$sibling_team" == "not set" ]]; then
      # Hardened library validation requires an Apple TeamIdentifier for third-party dylibs.
      echo "==> Signing teamless local executable without the hardened runtime"
      main_options=0x0
    fi
  fi

  echo "==> Signing main executable: $main_path"
  codesign_item "$main_path" "$entitlements" "$main_options" || return

  if [[ "$local_sign" -eq 1 ]]; then
    local main_team
    main_team="$(local_signature_team "$main_path")" || return
    if [[ -n "$sibling_team" && "$main_team" != "$sibling_team" ]]; then
      echo "error: locally signed executable's TeamIdentifier differs from the signed sibling: $main_path" >&2
      return 1
    fi
    if [[ -z "$sibling_team" && "$main_team" == "not set" ]]; then
      # With no sibling to inspect, the first main signature supplies the team.
      echo "==> Signing teamless local executable without the hardened runtime"
      codesign_item "$main_path" "$entitlements" 0x0 || return
    fi
  fi

  codesign --verify --strict --verbose=2 "$main_path"
}

# Notarization credentials are handed over through a keychain item, never as an argv element:
# a command line is readable from the whole process table for as long as the process lives, and
# `notarytool submit --wait` lives for the entire notarization. Same rule the Windows packager
# follows for signtool. Both `notarytool` and `security` prompt for the value when the option is
# omitted, and both read the answer from stdin, so every secret below arrives on a pipe.
NOTARY_KEYCHAIN_PROFILE="arcanum-notarytool"
NOTARY_KEYCHAIN=""
NOTARY_KEYCHAIN_OWNED=0

remove_owned_directory_with_retries() {
  local path="$1"
  local description="$2"
  local attempt

  if [[ -z "$path" || "$path" == "/" ]]; then
    echo "error: refusing unsafe $description cleanup target: '$path'" >&2
    return 1
  fi

  for attempt in 1 2 3; do
    if [[ ! -e "$path" ]]; then
      return 0
    fi

    if rm -rf "$path" && [[ ! -e "$path" ]]; then
      return 0
    fi

    if [[ "$attempt" -lt 3 ]]; then
      sleep 0.1
    fi
  done

  echo "error: could not remove $description after three attempts: $path" >&2
  return 1
}

notary_keychain_is_absent() {
  local path="$1"
  local listed
  local entry

  if [[ -e "$path" ]]; then
    return 1
  fi

  if ! listed="$(security list-keychains -d user)"; then
    echo "error: could not inspect the user keychain search list after cleanup" >&2
    return 2
  fi

  while IFS= read -r entry; do
    entry="${entry#"${entry%%[![:space:]]*}"}"
    entry="${entry%"${entry##*[![:space:]]}"}"
    entry="${entry#\"}"
    entry="${entry%\"}"

    if [[ "$entry" == "$path" ]]; then
      return 1
    fi
  done <<<"$listed"

  return 0
}

notarize_prepare_credentials() {
  if [[ -n "$NOTARY_KEYCHAIN" ]]; then
    return 0
  fi

  require_cmd security
  require_cmd xcrun
  require_cmd openssl

  # The notarization profile always lives in a purpose-built owned keychain. Reusing a signing
  # keychain supplied through KEYCHAIN_PATH makes credential ownership unknowable for local calls:
  # cleanup cannot safely delete a persistent user keychain, so the app-specific password remains.
  local keychain_password
  keychain_password="$(openssl rand -hex 24)"
  NOTARY_KEYCHAIN="$(mktemp -d "${TMPDIR:-/tmp}/arcanum-notary.XXXXXX")/notary.keychain-db"
  NOTARY_KEYCHAIN_OWNED=1
  printf '%s\n%s\n' "$keychain_password" "$keychain_password" |
    security create-keychain "$NOTARY_KEYCHAIN"
  security set-keychain-settings -lut 21600 "$NOTARY_KEYCHAIN"
  printf '%s\n' "$keychain_password" | security unlock-keychain "$NOTARY_KEYCHAIN"

  echo "==> Storing notarization credentials in keychain profile '$NOTARY_KEYCHAIN_PROFILE'"
  printf '%s\n' "$NOTARY_APP_SPECIFIC_PASSWORD" |
    xcrun notarytool store-credentials "$NOTARY_KEYCHAIN_PROFILE" \
      --apple-id "$APPLE_ID" \
      --team-id "$APPLE_TEAM_ID" \
      --keychain "$NOTARY_KEYCHAIN"
  NOTARY_APP_SPECIFIC_PASSWORD=""
}

# Deletes only a keychain this script created — a CI-provided KEYCHAIN_PATH is the workflow's to
# clean up. Both the file and its user search-list registration must disappear before success.
notarize_cleanup() {
  local cleanup_status=0

  if [[ "$NOTARY_KEYCHAIN_OWNED" -eq 1 ]]; then
    if [[ -z "$NOTARY_KEYCHAIN" ]]; then
      echo "error: owned notarization keychain path is empty" >&2
      cleanup_status=1
    else
      local keychain_deleted=0
      local attempt

      for attempt in 1 2 3; do
        if notary_keychain_is_absent "$NOTARY_KEYCHAIN"; then
          keychain_deleted=1
          break
        fi

        if security delete-keychain "$NOTARY_KEYCHAIN"; then
          :
        fi

        if notary_keychain_is_absent "$NOTARY_KEYCHAIN"; then
          keychain_deleted=1
          break
        fi

        if [[ "$attempt" -lt 3 ]]; then
          sleep 0.1
        fi
      done

      if [[ "$keychain_deleted" -ne 1 ]]; then
        echo "error: could not delete owned notarization keychain after three attempts: $NOTARY_KEYCHAIN" >&2
        cleanup_status=1
      elif ! remove_owned_directory_with_retries \
        "$(dirname "$NOTARY_KEYCHAIN")" \
        "notarization keychain temporary directory"; then
        cleanup_status=1
      fi
    fi
  fi

  if [[ "$cleanup_status" -eq 0 ]]; then
    NOTARY_KEYCHAIN=""
    NOTARY_KEYCHAIN_OWNED=0
  fi

  return "$cleanup_status"
}

# EXIT traps pass their original status here. Cleanup failure turns a successful package into a
# failure, while a primary packaging failure remains nonzero. Disabling the trap before exit avoids
# recursion and makes the final status independent of the caller's errexit state.
packaging_cleanup_exit() {
  local original_status="$1"
  local work="$2"
  local final_status="$original_status"

  trap - EXIT

  if ! notarize_cleanup; then
    if [[ "$final_status" -eq 0 ]]; then
      final_status=1
    fi
  fi

  if ! remove_owned_directory_with_retries "$work" "packaging temporary directory"; then
    if [[ "$final_status" -eq 0 ]]; then
      final_status=1
    fi
  fi

  exit "$final_status"
}

notarize_submit() {
  local archive="$1"
  notarize_prepare_credentials
  # --wait with no bound blocks for as long as Apple takes to answer, holding the signing keychain
  # and the runner until the job ceiling. Thirty minutes is well past a normal notarization.
  xcrun notarytool submit "$archive" \
    --keychain-profile "$NOTARY_KEYCHAIN_PROFILE" \
    --keychain "$NOTARY_KEYCHAIN" \
    --wait \
    --timeout 30m
}

# A CLI archive contains a standalone Mach-O, not an app bundle. `spctl --type execute` assesses
# app bundles and rejects this valid artifact shape as "not an app" even after Apple accepts the
# notarization submission. Verify both code-signature integrity and the notarization ticket with
# codesign's designated requirement for non-app code instead.
verify_notarized_cli() {
  local binary="$1"
  require_cmd codesign
  codesign --verify --strict --verbose=4 "$binary"
  codesign -vvvv -R="notarized" --check-notarization "$binary"
}

staple_item() {
  local target="$1"
  xcrun stapler staple "$target"
  xcrun stapler validate "$target"
}

render_plist_template() {
  local template="$1"
  local dest="$2"
  local marketing_version="$3"
  local bundle_version="$4"
  sed \
    -e "s|__MARKETING_VERSION__|${marketing_version}|g" \
    -e "s|__BUNDLE_VERSION__|${bundle_version}|g" \
    "$template" >"$dest"
}
