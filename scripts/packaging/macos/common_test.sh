#!/usr/bin/env bash
# Unit tests for the local (development) signing helpers in common.sh.
#
# Local signing resolves the identity from the operator's own keychain rather than from repository
# secrets, so the failure modes it has to refuse are all silent ones: picking an arbitrary identity
# when several are installed, accepting a certificate Apple did not issue, or leaving the release
# path's secure timestamp switched off. Each of those produces an artifact that signs and verifies
# and is still wrong, so they are pinned here.
#
# The identity-resolution tests drive `security` and `codesign` through stubs on PATH; they do not
# touch a real keychain or sign anything. On macOS, the final bundle regression uses real ad-hoc signing
# of disposable fixtures, without accessing an identity or keychain.
#
# Usage: common_test.sh [path-to-common.sh]

set -uo pipefail

TEST_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
COMMON="${1:-$TEST_DIR/common.sh}"

if [[ ! -r "$COMMON" ]]; then
  echo "error: common.sh not found: $COMMON" >&2
  exit 1
fi

WORK="$(mktemp -d "${TMPDIR:-/tmp}/macos-signing-test.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

BIN="$WORK/bin"
mkdir -p "$BIN"
NATIVE_TEST_PATH="$PATH"
PATH="$BIN:$PATH"
export PATH

FAILED=0

fail() {
  echo "FAIL: $1" >&2
  FAILED=$((FAILED + 1))
}

pass() {
  echo "ok   $1"
}

expect_eq() {
  local name="$1"
  local expected="$2"
  local actual="$3"

  if [[ "$expected" == "$actual" ]]; then
    pass "$name"
  else
    fail "$name — expected [$expected], got [$actual]"
  fi
}

expect_contains() {
  local name="$1"
  local needle="$2"
  local haystack="$3"

  if [[ "$haystack" == *"$needle"* ]]; then
    pass "$name"
  else
    fail "$name — [$needle] not found in [$haystack]"
  fi
}

# Installs a `security` stub whose `find-identity` prints the identities passed here, formatted
# exactly as the real tool does. Called with no arguments it reports an empty keychain.
stub_identities() {
  {
    echo '#!/usr/bin/env bash'
    # shellcheck disable=SC2016  # the stub's own source text, not an expansion for this shell
    echo 'if [[ "${1:-}" != "find-identity" ]]; then exit 0; fi'
    echo 'cat <<'"'"'IDENTITIES'"'"''

    local index=0
    local entry
    for entry in "$@"; do
      index=$((index + 1))
      echo "  $index) $entry"
    done

    echo "     $index valid identities found"
    echo 'IDENTITIES'
  } >"$BIN/security"

  chmod +x "$BIN/security"
}

# `codesign` stub: records its own argument vector, one argument per line, in $WORK/codesign.args.
cat >"$BIN/codesign" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$@" >"$CODESIGN_ARGS"
STUB
chmod +x "$BIN/codesign"

export CODESIGN_ARGS="$WORK/codesign.args"

DEVELOPMENT='A1B2C3D4E5F60718293A4B5C6D7E8F901A2B3C4D "Apple Development: Ada Lovelace (TEAM123456)"'
DEVELOPER_ID='0F1E2D3C4B5A69788796A5B4C3D2E1F009182736 "Developer ID Application: Ada Lovelace (TEAM123456)"'
SELF_SIGNED='1122334455667788990011223344556677889900 "localhost"'

# ---------------------------------------------------------------------------
# Identity resolution
# ---------------------------------------------------------------------------

# An empty keychain must be a hard error naming the command that lists identities; the alternative
# is a build that quietly produces the unsigned artifact the operator asked to have signed.
stub_identities
output="$( (
  unset APPLE_SIGNING_IDENTITY
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity
) 2>&1 )"
expect_eq "empty keychain fails" "1" "$?"
expect_contains "empty keychain explains how to check" "security find-identity -v -p codesigning" "$output"

# The ordinary case: one development certificate, selected without being named.
stub_identities "$DEVELOPMENT"
output="$( (
  unset APPLE_SIGNING_IDENTITY
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity >/dev/null
  echo "$APPLE_SIGNING_IDENTITY|$LOCAL_SIGNING_IDENTITY_NAME|$CODESIGN_TIMESTAMP_ARG"
) 2>&1 )"
expect_eq "single development identity resolves" \
  "A1B2C3D4E5F60718293A4B5C6D7E8F901A2B3C4D|Apple Development: Ada Lovelace (TEAM123456)|--timestamp=none" \
  "$output"

# A certificate Apple did not issue can sit in the same keychain and is perfectly signable, so the
# prefix allow-list is the only thing keeping it out of a build the operator believes is Apple-signed.
stub_identities "$SELF_SIGNED"
output="$( (
  unset APPLE_SIGNING_IDENTITY
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity
) 2>&1 )"
expect_eq "non-Apple identity is refused" "1" "$?"
expect_contains "non-Apple identity lists what was installed" "localhost" "$output"

# Two usable identities must stop the build rather than have one silently win: signing a release
# rehearsal with the development certificate and a local build with Developer ID are both wrong.
stub_identities "$DEVELOPMENT" "$DEVELOPER_ID"
output="$( (
  unset APPLE_SIGNING_IDENTITY
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity
) 2>&1 )"
expect_eq "ambiguous keychain fails" "1" "$?"
expect_contains "ambiguous keychain names the knob" "APPLE_SIGNING_IDENTITY" "$output"

# ...and APPLE_SIGNING_IDENTITY is that knob, by common name.
stub_identities "$DEVELOPMENT" "$DEVELOPER_ID"
output="$( (
  APPLE_SIGNING_IDENTITY="Apple Development: Ada Lovelace (TEAM123456)"
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity >/dev/null
  echo "$APPLE_SIGNING_IDENTITY"
) 2>&1 )"
expect_eq "common name selects an identity" "A1B2C3D4E5F60718293A4B5C6D7E8F901A2B3C4D" "$output"

# ...and by SHA-1, which is what disambiguates two certificates sharing a common name.
stub_identities "$DEVELOPMENT" "$DEVELOPER_ID"
output="$( (
  APPLE_SIGNING_IDENTITY="0F1E2D3C4B5A69788796A5B4C3D2E1F009182736"
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity >/dev/null
  echo "$LOCAL_SIGNING_IDENTITY_NAME"
) 2>&1 )"
expect_eq "SHA-1 selects an identity" "Developer ID Application: Ada Lovelace (TEAM123456)" "$output"

# A selector that matches nothing must fail rather than fall back to auto-discovery.
stub_identities "$DEVELOPMENT"
output="$( (
  APPLE_SIGNING_IDENTITY="Developer ID Application: Someone Else (OTHER00000)"
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity
) 2>&1 )"
expect_eq "unknown selector fails" "1" "$?"
expect_contains "unknown selector is reported" "matches no installed identity" "$output"

# ---------------------------------------------------------------------------
# Timestamping and runtime options
# ---------------------------------------------------------------------------

# The release path must keep the secure timestamp: without it the signature dies with the
# certificate and notarization rejects the submission outright.
(
  # The subshell is the point: this case needs a release identity without leaking it into the
  # ad-hoc cases below, and the assignment being subshell-local is what keeps them independent.
  # shellcheck disable=SC2030
  APPLE_SIGNING_IDENTITY="Developer ID Application: Ada Lovelace (TEAM123456)"
  # shellcheck source=common.sh
  source "$COMMON"
  codesign_item "$WORK/artifact"
) >/dev/null 2>&1
expect_contains "release signature is timestamped" "--timestamp" "$(cat "$CODESIGN_ARGS")"
if grep -qx -- "--timestamp=none" "$CODESIGN_ARGS"; then
  fail "release signature is timestamped — got --timestamp=none"
else
  pass "release signature does not disable the timestamp"
fi

# Query the TeamIdentifier from the signed bytes. A custom identity can have a signer
# name resembling an Apple identity without getting an Apple TeamIdentifier.
cat >"$BIN/codesign" <<'STUB'
#!/usr/bin/env bash
printf '%s\t' "$@" >>"$CODESIGN_LOG"
printf '\n' >>"$CODESIGN_LOG"

case "$1" in
  --display)
    if [[ "$3" == "${STUB_DISPLAY_FAILURE:-}" ]]; then
      exit 74
    fi
    if [[ "${3##*/}" == arcanum ]]; then
      echo "TeamIdentifier=${STUB_MAIN_TEAM:-$STUB_TEAM}" >&2
    else
      echo "TeamIdentifier=$STUB_TEAM" >&2
    fi
    ;;
  --verify)
    if [[ "$4" == "${STUB_VERIFY_FAILURE:-}" ]]; then
      exit 75
    fi
    ;;
  *)
    if [[ "${STUB_SIGN_FAILURE:-}" == 1 ]]; then
      exit 76
    fi
    printf '%s\n' "$@" >"$CODESIGN_ARGS"
    ;;
esac
STUB
chmod +x "$BIN/codesign"

mkdir -p "$WORK/flat"
touch "$WORK/flat/arcanum" "$WORK/empty-entitlements.plist"
export CODESIGN_LOG="$WORK/codesign.log"

sign_flat_fixture() {
  local mode="$1"
  local -x STUB_TEAM="$2"
  local APPLE_SIGNING_IDENTITY="${3:-}"
  local fixture="${4:-$WORK/flat}"
  : >"$CODESIGN_LOG"
  # shellcheck source=common.sh
  source "$COMMON"
  if [[ "$mode" == local ]]; then
    require_local_signing_identity
    sign_publish_dir "$fixture" "$WORK/empty-entitlements.plist" "arcanum" 1
  else
    sign_publish_dir "$fixture" "$WORK/empty-entitlements.plist"
  fi
}

stub_identities "$SELF_SIGNED"
output="$(sign_flat_fixture local 'not set' 1122334455667788990011223344556677889900 2>&1)"
expect_eq "explicit teamless signing succeeds" "0" "$?"
expect_contains "teamless signing explains runtime selection" "without the hardened runtime" "$output"
expect_contains "teamless executable remains certificate-signed" "1122334455667788990011223344556677889900" "$(cat "$CODESIGN_ARGS")"
expect_contains "teamless executable explicitly clears runtime flags" "0x0" "$(cat "$CODESIGN_ARGS")"
expect_contains "teamless executable retains CLI entitlements" "$WORK/empty-entitlements.plist" "$(cat "$CODESIGN_ARGS")"
expect_eq "teamless signing without siblings stays within two signing calls" "2" "$(grep -c '^--force' "$CODESIGN_LOG")"

stub_identities "$DEVELOPMENT"
output="$(sign_flat_fixture local TEAM123456 2>&1)"
expect_eq "Apple local signing succeeds" "0" "$?"
expect_contains "Apple local executable retains runtime" "runtime" "$(cat "$CODESIGN_ARGS")"
expect_eq "Apple local executable without siblings is signed once" "1" "$(grep -c '^--force' "$CODESIGN_LOG")"

output="$(sign_flat_fixture local 'not set' 2>&1)"
expect_eq "unexpected automatically selected teamless identity is refused" "1" "$?"

output="$(sign_flat_fixture release 'not set' "Developer ID Application: Ada Lovelace (TEAM123456)" 2>&1)"
expect_eq "release signing does not probe or relax runtime" "0" "$?"
expect_contains "release executable retains runtime" "runtime" "$(cat "$CODESIGN_ARGS")"

# Real macOS publishes ship sibling Mach-Os in the same package as arcanum. Capture
# the target list and inspection order separately from the count of private-key uses.
TREE="$WORK/publish tree"
DEEP_DYLIB="$TREE/native/libdeep fixture.dylib"
SHALLOW_DYLIB="$TREE/libshallow.dylib"
MAIN_EXECUTABLE="$TREE/arcanum"
mkdir -p "$TREE/native"
touch "$SHALLOW_DYLIB" "$DEEP_DYLIB" "$MAIN_EXECUTABLE" "$TREE/licenses.txt"

cat >"$BIN/file" <<'STUB'
#!/usr/bin/env bash
case "$2" in
  *.dylib) echo 'Mach-O 64-bit dynamically linked shared library arm64' ;;
  *) echo 'empty' ;;
esac
STUB
chmod +x "$BIN/file"

sign_targets() {
  awk -F '\t' '$1 == "--force" {
    for (i = 9; i < NF; i++) {
      printf "%s%s", (i == 9 ? "" : "\t"), $i
    }
    printf "\n"
  }' "$CODESIGN_LOG"
}

stub_identities "$SELF_SIGNED"
output="$(sign_flat_fixture local 'not set' 1122334455667788990011223344556677889900 "$TREE" 2>&1)"
expect_eq "explicit teamless signing with nested code succeeds" "0" "$?"
expect_eq "local nested code is signed deepest first in one call and main in another" \
  "$(printf '%s\t%s\n%s' "$DEEP_DYLIB" "$SHALLOW_DYLIB" "$MAIN_EXECUTABLE")" "$(sign_targets)"
expect_eq "teamless main is signed without the runtime flag" "0x0" "$(sed -n '3p' "$CODESIGN_ARGS")"
expect_eq "all local nested and main signatures are verified" \
  "$(printf '%s\n' "$DEEP_DYLIB" "$SHALLOW_DYLIB" "$MAIN_EXECUTABLE")" \
  "$(awk -F '\t' '$1 == "--verify" {print $4}' "$CODESIGN_LOG")"
expect_eq "team inspection uses the deepest signed sibling and the final main signature" \
  "$(printf '%s\n' "$DEEP_DYLIB" "$MAIN_EXECUTABLE")" \
  "$(awk -F '\t' '$1 == "--display" {print $3}' "$CODESIGN_LOG")"
expect_eq "local signing verifies siblings and inspects their team before signing main" \
  "$(printf '%s\n' --force --verify --verify --display --force --display --verify)" \
  "$(cut -f1 "$CODESIGN_LOG")"

stub_identities "$DEVELOPMENT"
output="$(sign_flat_fixture local TEAM123456 '' "$TREE" 2>&1)"
expect_eq "Apple local signing with nested code succeeds" "0" "$?"
expect_eq "Apple local nested code and main take two signing calls" "2" "$(grep -c '^--force' "$CODESIGN_LOG")"
expect_eq "Apple local main with nested code keeps the runtime flag" "runtime" "$(sed -n '3p' "$CODESIGN_ARGS")"

output="$(sign_flat_fixture local 'not set' '' "$TREE" 2>&1)"
expect_eq "automatically selected teamless sibling is refused" "1" "$?"
expect_eq "invalid automatic team stops before signing main" "1" "$(grep -c '^--force' "$CODESIGN_LOG")"

output="$(STUB_SIGN_FAILURE=1 sign_flat_fixture local TEAM123456 '' "$TREE" 2>&1)"
expect_eq "nested signing failure stops the local publish" "76" "$?"
expect_eq "nested signing failure skips the main signing call" "1" "$(grep -c '^--force' "$CODESIGN_LOG")"

output="$(STUB_VERIFY_FAILURE="$SHALLOW_DYLIB" sign_flat_fixture local TEAM123456 '' "$TREE" 2>&1)"
expect_eq "nested verification failure stops the local publish" "75" "$?"
expect_eq "nested verification failure skips the main signing call" "1" "$(grep -c '^--force' "$CODESIGN_LOG")"

output="$(STUB_DISPLAY_FAILURE="$DEEP_DYLIB" sign_flat_fixture local TEAM123456 '' "$TREE" 2>&1)"
expect_eq "unreadable sibling team stops the local publish" "1" "$?"
expect_eq "unreadable sibling team skips the main signing call" "1" "$(grep -c '^--force' "$CODESIGN_LOG")"

output="$(STUB_MAIN_TEAM=OTHER12345 sign_flat_fixture local TEAM123456 '' "$TREE" 2>&1)"
expect_eq "main signature must match the sibling team" "1" "$?"

output="$(STUB_VERIFY_FAILURE="$MAIN_EXECUTABLE" sign_flat_fixture local TEAM123456 '' "$TREE" 2>&1)"
expect_eq "main verification failure stops the local publish" "75" "$?"

output="$(sign_flat_fixture release 'not set' "Developer ID Application: Ada Lovelace (TEAM123456)" "$TREE" 2>&1)"
expect_eq "release signing with nested code succeeds without team inspection" "0" "$?"
expect_eq "release signing still signs each item separately" \
  "$(printf '%s\n' "$DEEP_DYLIB" "$SHALLOW_DYLIB" "$MAIN_EXECUTABLE")" "$(sign_targets)"
expect_eq "release signing never inspects the team" "" \
  "$(awk -F '\t' '$1 == "--display" {print $3}' "$CODESIGN_LOG")"

# A local signature is never distributed and is often produced offline, where contacting Apple's
# timestamp authority fails the build instead of warning.
stub_identities "$DEVELOPMENT"
(
  unset APPLE_SIGNING_IDENTITY
  # shellcheck source=common.sh
  source "$COMMON"
  require_local_signing_identity
  codesign_item "$WORK/artifact"
) >/dev/null 2>&1
if grep -qx -- "--timestamp=none" "$CODESIGN_ARGS"; then
  pass "local signature disables the timestamp"
else
  fail "local signature disables the timestamp — got $(tr '\n' ' ' <"$CODESIGN_ARGS")"
fi

# The notarization password enters the packaging shell through its environment, but no build,
# signing, or inspection child needs it. Capture it into shell-only state before any child starts.
cat >"$BIN/xcrun" <<'STUB'
#!/usr/bin/env bash
IFS= read -r supplied_password
printf '%s' "$supplied_password" >"$NOTARY_STDIN_CAPTURE"
printf '%s' "${APPLE_APP_SPECIFIC_PASSWORD+exported}" >"$NOTARY_ENV_CAPTURE"
STUB
chmod +x "$BIN/xcrun"

NOTARY_TEST_KEYCHAIN="$WORK/existing-notary.keychain-db"
NOTARY_STDIN_CAPTURE="$WORK/notary.stdin"
NOTARY_ENV_CAPTURE="$WORK/notary.env"
NOTARY_PATH_CAPTURE="$WORK/notary.path"
touch "$NOTARY_TEST_KEYCHAIN"
export NOTARY_STDIN_CAPTURE NOTARY_ENV_CAPTURE NOTARY_PATH_CAPTURE

# This subshell intentionally owns a fresh credential environment for the sourced packaging code.
# shellcheck disable=SC2030
(
  export TMPDIR="$WORK"
  export APPLE_APP_SPECIFIC_PASSWORD="notary-password-sentinel"
  export APPLE_ID="operator@example.invalid"
  export APPLE_TEAM_ID="TEAM123456"
  export KEYCHAIN_PATH="$NOTARY_TEST_KEYCHAIN"
  # shellcheck source=common.sh
  source "$COMMON"
  notarize_prepare_credentials
  printf '%s' "$NOTARY_KEYCHAIN" >"$NOTARY_PATH_CAPTURE"
  notarize_cleanup
) >/dev/null 2>&1

expect_eq "notarization receives the private captured password" \
  "notary-password-sentinel" \
  "$(cat "$NOTARY_STDIN_CAPTURE")"
expect_eq "notarization child does not inherit the password environment variable" \
  "" \
  "$(cat "$NOTARY_ENV_CAPTURE")"

NOTARY_OWNED_PATH="$(cat "$NOTARY_PATH_CAPTURE")"

if [[ "$NOTARY_OWNED_PATH" == "$NOTARY_TEST_KEYCHAIN" ]]; then
  fail "notarization never stores its credential in the caller's signing keychain"
else
  pass "notarization never stores its credential in the caller's signing keychain"
fi

if [[ -e "$NOTARY_TEST_KEYCHAIN" ]]; then
  pass "notarization leaves the caller's signing keychain untouched"
else
  fail "notarization leaves the caller's signing keychain untouched"
fi

if [[ -e "$NOTARY_OWNED_PATH" || -e "$(dirname "$NOTARY_OWNED_PATH")" ]]; then
  fail "notarization removes its dedicated owned keychain and directory"
else
  pass "notarization removes its dedicated owned keychain and directory"
fi

# ---------------------------------------------------------------------------
# Owned credential and workspace cleanup
# ---------------------------------------------------------------------------

stub_keychain_cleanup() {
  cat >"$BIN/security" <<'STUB'
#!/usr/bin/env bash
case "${1:-}" in
  delete-keychain)
    attempt=0

    if [[ -f "$STUB_SECURITY_ATTEMPTS" ]]; then
      attempt="$(/bin/cat "$STUB_SECURITY_ATTEMPTS")"
    fi

    attempt=$((attempt + 1))
    printf '%s' "$attempt" >"$STUB_SECURITY_ATTEMPTS"

    if [[ "$STUB_SECURITY_MODE" == always-fail || "$attempt" -lt 3 ]]; then
      echo "transient keychain contention" >&2
      exit 77
    fi

    /bin/rm -f "$STUB_SECURITY_KEYCHAIN"
    ;;
  list-keychains)
    if [[ -e "$STUB_SECURITY_KEYCHAIN" ]]; then
      printf '    "%s"\n' "$STUB_SECURITY_KEYCHAIN"
    fi
    ;;
  *)
    exit 0
    ;;
esac
STUB

  chmod +x "$BIN/security"
}

stub_keychain_cleanup

KEYCHAIN_ROOT="$WORK/transient-notary"
KEYCHAIN_PATH_UNDER_TEST="$KEYCHAIN_ROOT/notary.keychain-db"
KEYCHAIN_ATTEMPTS="$WORK/transient-keychain-attempts"
mkdir -p "$KEYCHAIN_ROOT"
touch "$KEYCHAIN_PATH_UNDER_TEST"

# Each command substitution intentionally owns a fresh stub environment; no mutation escapes it.
# shellcheck disable=SC2030,SC2031
output="$( (
  export STUB_SECURITY_MODE=transient
  export STUB_SECURITY_KEYCHAIN="$KEYCHAIN_PATH_UNDER_TEST"
  export STUB_SECURITY_ATTEMPTS="$KEYCHAIN_ATTEMPTS"
  # shellcheck source=common.sh
  source "$COMMON"
  NOTARY_KEYCHAIN="$KEYCHAIN_PATH_UNDER_TEST"
  NOTARY_KEYCHAIN_OWNED=1
  notarize_cleanup
) 2>&1 )"
status=$?

expect_eq "owned keychain cleanup survives transient contention" "0" "$status"
expect_eq "owned keychain cleanup makes three bounded attempts" "3" "$(cat "$KEYCHAIN_ATTEMPTS")"

if [[ -e "$KEYCHAIN_ROOT" ]]; then
  fail "owned keychain cleanup removes its private directory"
else
  pass "owned keychain cleanup removes its private directory"
fi

KEYCHAIN_ROOT="$WORK/stuck-notary"
KEYCHAIN_PATH_UNDER_TEST="$KEYCHAIN_ROOT/notary.keychain-db"
KEYCHAIN_ATTEMPTS="$WORK/stuck-keychain-attempts"
mkdir -p "$KEYCHAIN_ROOT"
touch "$KEYCHAIN_PATH_UNDER_TEST"

# Each command substitution intentionally owns a fresh stub environment; no mutation escapes it.
# shellcheck disable=SC2030,SC2031
output="$( (
  export STUB_SECURITY_MODE=always-fail
  export STUB_SECURITY_KEYCHAIN="$KEYCHAIN_PATH_UNDER_TEST"
  export STUB_SECURITY_ATTEMPTS="$KEYCHAIN_ATTEMPTS"
  # shellcheck source=common.sh
  source "$COMMON"
  NOTARY_KEYCHAIN="$KEYCHAIN_PATH_UNDER_TEST"
  NOTARY_KEYCHAIN_OWNED=1
  notarize_cleanup
) 2>&1 )"
status=$?

expect_eq "stuck owned keychain cleanup fails closed" "1" "$status"
expect_contains "stuck owned keychain cleanup names the credential risk" "could not delete owned notarization keychain" "$output"
/bin/rm -rf "$KEYCHAIN_ROOT"

FAILED_WORK="$WORK/stuck-packaging-work"
mkdir -p "$FAILED_WORK"
export STUB_FAILED_WORK="$FAILED_WORK"

cat >"$BIN/rm" <<'STUB'
#!/usr/bin/env bash
for argument in "$@"; do
  if [[ "$argument" == "$STUB_FAILED_WORK" ]]; then
    echo "transient workspace contention" >&2
    exit 78
  fi
done

exec /bin/rm "$@"
STUB
chmod +x "$BIN/rm"

output="$( (
  # shellcheck source=common.sh
  source "$COMMON"
  packaging_cleanup_exit 0 "$FAILED_WORK"
) 2>&1 )"
status=$?

expect_eq "packaging workspace cleanup failure changes success to failure" "1" "$status"
expect_contains "packaging workspace cleanup failure is explicit" "could not remove packaging temporary directory" "$output"

output="$( (
  # shellcheck source=common.sh
  source "$COMMON"
  packaging_cleanup_exit 73 "$FAILED_WORK"
) 2>&1 )"
status=$?

expect_eq "packaging workspace cleanup preserves a primary failure" "73" "$status"

# ---------------------------------------------------------------------------

if [[ "$FAILED" -ne 0 ]]; then
  echo "$FAILED test(s) failed" >&2
  exit 1
fi

echo "all macOS signing helper tests passed"

if [[ "$(uname -s)" == Darwin ]]; then
  PATH="$NATIVE_TEST_PATH" /bin/bash "$TEST_DIR/app_bundle_test.sh"
else
  echo "SKIP: native app bundle signing requires macOS"
fi
