#!/usr/bin/env bash
# Opt-in real-model qualification for an already-published Native AOT apphost.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
TEST_PROJECT="$REPO_ROOT/tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj"
CONFIGURATION=Release
EXECUTABLE=""
IMAGE=""
MODEL=""
TEXT_MODEL=""
VISION_MODEL=""
ENDPOINT="http://127.0.0.1:11434/v1/"
PERPLEXITY=0
PDF=0
PDF_EMBEDDING_MODEL="${ARCANUM_OLLAMA_QUALIFICATION_PDF_EMBEDDING_MODEL:-}"
PDF_EMBEDDING_WINDOW=40960
PDF_EMBEDDING_DIMENSIONS=4096
HANG_TIMEOUT=30m
PERPLEXITY_KEY_VARIABLE="ARCANUM_PERPLEXITY_API_KEY"
EXPECTED_IMAGE_SHA256="713ec8279747a2a33ee6e7407155f5c75be51037545aaec18677f0d7f91bf3da"

usage() {
  cat <<'EOF'
Usage: verify-local-ollama-aot.sh --executable <published-apphost> --image <png> [options]

Local qualification options:
  --executable <path>    Existing Native AOT Arcanum apphost. This wrapper never publishes it.
  --image <path>         The qualified stop-sign PNG (exact SHA-256 is checked).
  --model <tag>          Select an installed model for both roles. Role flags take precedence.
  --text-model <tag>     Text/search/recall model. Without either flag set ARCANUM_OLLAMA_QUALIFICATION_MODEL.
  --vision-model <tag>   Image model. Defaults to --model, then ARCANUM_OLLAMA_QUALIFICATION_VISION_MODEL,
                         then the selected text model.
  --endpoint <uri>       Literal-loopback Ollama /v1 endpoint (default: http://127.0.0.1:11434/v1/).
  --pdf                 Also require PDF upload, arithmetic, pin recall and durable indexing.
  --pdf-embedding-model <tag> Required for --pdf unless ARCANUM_OLLAMA_QUALIFICATION_PDF_EMBEDDING_MODEL is set.
  --pdf-embedding-window <n> Verified embedding context window (default: 40960).
  --pdf-embedding-dimensions <n> Verified vector width (default: 4096).
  --perplexity          Also require a live Perplexity search and parsed citation recall (paid network).
  --perplexity-key-variable <name> Credential environment-variable name, never a key value.
  --configuration <name> Managed test-harness configuration (default: Release).

The test creates and removes an isolated temporary Arcanum home. It never reads or writes the
operator's Arcanum configuration, never starts or stops Ollama, and never publishes a product.
It refuses GitHub Actions and proves four persisted turns (five with --perplexity), attachment
v1/v2 replacement across an Arcanum host restart, latest-version selection, the fixed PNG vision
fixture, and one attended recall_memory call against an operator-confirmed test memory. The recall
turn must return the actual source version, preserve its opaque tool-call correlation and persisted
exchange, and leave the source unchanged. A separate provider-free Session verifies a deleted
Entry cursor with UTC and positive/negative offsets before and after the same host restart,
and read-only SQLCipher inspection verifies the exercised rows contain canonical UTC text.
It does not claim in-place transcript or memory editing.
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --executable)
      EXECUTABLE="${2:?--executable requires a path}"
      shift 2
      ;;
    --image)
      IMAGE="${2:?--image requires a path}"
      shift 2
      ;;
    --model | --text-model | --vision-model)
      if [[ $# -lt 2 || "$2" == --* || "$2" == "-h" ]]; then
        echo "error: $1 requires a tag" >&2
        exit 2
      fi

      if [[ ! "$2" =~ [^[:space:]] ]]; then
        echo "error: $1 must not be blank" >&2
        exit 2
      fi

      case "$1" in
        --model) MODEL="$2" ;;
        --text-model) TEXT_MODEL="$2" ;;
        --vision-model) VISION_MODEL="$2" ;;
      esac

      shift 2
      ;;
    --endpoint)
      ENDPOINT="${2:?--endpoint requires a URI}"
      shift 2
      ;;
    --pdf)
      PDF=1
      HANG_TIMEOUT=45m
      shift
      ;;
    --pdf-embedding-model | --pdf-embedding-window | --pdf-embedding-dimensions)
      if [[ $# -lt 2 || "$2" == --* || ! "$2" =~ [^[:space:]] ]]; then
        echo "error: $1 requires a value" >&2
        exit 2
      fi
      case "$1" in
        --pdf-embedding-model) PDF_EMBEDDING_MODEL="$2" ;;
        --pdf-embedding-window) PDF_EMBEDDING_WINDOW="$2" ;;
        --pdf-embedding-dimensions) PDF_EMBEDDING_DIMENSIONS="$2" ;;
      esac
      shift 2
      ;;
    --perplexity)
      PERPLEXITY=1
      shift
      ;;
    --perplexity-key-variable)
      PERPLEXITY_KEY_VARIABLE="${2:?--perplexity-key-variable requires a variable name}"
      shift 2
      ;;
    --configuration)
      CONFIGURATION="${2:?--configuration requires a name}"
      shift 2
      ;;
    -h | --help)
      usage
      exit 0
      ;;
    *)
      echo "error: unknown argument: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

if [[ "$PDF" -eq 1 && ! "$PDF_EMBEDDING_MODEL" =~ [^[:space:]] ]]; then
  echo "error: --pdf requires --pdf-embedding-model or ARCANUM_OLLAMA_QUALIFICATION_PDF_EMBEDDING_MODEL" >&2
  exit 2
fi

if [[ ( -n "$PDF_EMBEDDING_MODEL" && ! "$PDF_EMBEDDING_MODEL" =~ ^[A-Za-z0-9][A-Za-z0-9._:/-]*$ ) \
  || ! "$PDF_EMBEDDING_WINDOW" =~ ^[1-9][0-9]{0,6}$ \
  || ! "$PDF_EMBEDDING_DIMENSIONS" =~ ^[1-9][0-9]{0,3}$ ]]; then
  echo "error: invalid PDF embedding model/window/dimensions" >&2
  exit 2
fi
if (( PDF_EMBEDDING_WINDOW < 1024 || PDF_EMBEDDING_DIMENSIONS < 64 || PDF_EMBEDDING_DIMENSIONS > 4096 )); then
  echo "error: PDF embedding window must be at least 1024 and dimensions within 64..4096" >&2
  exit 2
fi

TEXT_MODEL="${TEXT_MODEL:-${MODEL:-${ARCANUM_OLLAMA_QUALIFICATION_MODEL:-}}}"
VISION_MODEL="${VISION_MODEL:-${MODEL:-${ARCANUM_OLLAMA_QUALIFICATION_VISION_MODEL:-$TEXT_MODEL}}}"

if [[ "${GITHUB_ACTIONS:-}" =~ ^([Tt][Rr][Uu][Ee]|1)$ ]]; then
  echo "error: real-model qualification is local-only and cannot run in GitHub Actions" >&2
  exit 2
fi

if [[ ! "$PERPLEXITY_KEY_VARIABLE" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]]; then
  echo "error: --perplexity-key-variable requires an environment variable name" >&2
  exit 2
fi

if [[ "$PERPLEXITY" -eq 1 && ! "${!PERPLEXITY_KEY_VARIABLE:-}" =~ [^[:space:]] ]]; then
  echo "error: enhanced qualification requires a nonblank credential environment variable" >&2
  exit 2
fi

for command in dotnet rg shasum; do
  if ! command -v "$command" >/dev/null 2>&1; then
    echo "error: required command not found: $command" >&2
    exit 2
  fi
done

if [[ -z "$EXECUTABLE" ]]; then
  echo "error: --executable is required" >&2
  exit 2
fi

if [[ -z "$IMAGE" ]]; then
  echo "error: --image is required" >&2
  exit 2
fi

if [[ ! "$TEXT_MODEL" =~ [^[:space:]] || ! "$VISION_MODEL" =~ [^[:space:]] ]]; then
  echo "error: select --model, --text-model or ARCANUM_OLLAMA_QUALIFICATION_MODEL and a nonblank vision role" >&2
  exit 2
fi

WINDOWS_HOST=0
EXECUTABLE_PATH="$EXECUTABLE"
IMAGE_PATH="$IMAGE"

case "$(uname -s)" in
  CYGWIN* | MINGW* | MSYS*)
    WINDOWS_HOST=1

    if ! command -v cygpath >/dev/null 2>&1; then
      echo "error: cygpath is required to run local qualification on Windows" >&2
      exit 2
    fi

    EXECUTABLE_PATH="$(cygpath -u "$EXECUTABLE")"
    IMAGE_PATH="$(cygpath -u "$IMAGE")"
    ;;
esac

if [[ ! -f "$EXECUTABLE_PATH" || ( "$WINDOWS_HOST" -eq 0 && ! -x "$EXECUTABLE_PATH" ) ]]; then
  echo "error: --executable must name an existing executable apphost: $EXECUTABLE" >&2
  exit 2
fi

if [[ ! -f "$IMAGE_PATH" || ! -r "$IMAGE_PATH" ]]; then
  echo "error: --image must name a readable PNG: $IMAGE" >&2
  exit 2
fi

canonical_existing_file() {
  local path="$1"
  local directory
  local leaf
  local physical_directory

  if [[ "$path" == */* ]]; then
    directory="${path%/*}"
    leaf="${path##*/}"

    if [[ -z "$directory" ]]; then
      directory="/"
    fi
  else
    directory="."
    leaf="$path"
  fi

  physical_directory="$(cd "$directory" && pwd -P)"

  if [[ "$physical_directory" == "/" ]]; then
    printf '/%s\n' "$leaf"
  else
    printf '%s/%s\n' "$physical_directory" "$leaf"
  fi
}

EXECUTABLE_PATH="$(canonical_existing_file "$EXECUTABLE_PATH")"
IMAGE_PATH="$(canonical_existing_file "$IMAGE_PATH")"

IMAGE_SHA256="$(shasum -a 256 "$IMAGE_PATH" | awk '{ print $1 }')"
if [[ "$IMAGE_SHA256" != "$EXPECTED_IMAGE_SHA256" ]]; then
  echo "error: --image is not the qualified stop-sign fixture (expected SHA-256 $EXPECTED_IMAGE_SHA256)" >&2
  exit 2
fi

if [[ ! "$ENDPOINT" =~ ^http://(127\.0\.0\.1|\[::1\]):[0-9]+/v1/?$ ]]; then
  echo "error: --endpoint must be an HTTP /v1 URI on literal loopback" >&2
  exit 2
fi

WORK="$(mktemp -d "${TMPDIR:-/tmp}/arcanum-local-ollama-aot.XXXXXX")"
cleanup() {
  local original_status=$?
  local final_status="$original_status"

  trap - EXIT

  for attempt in 1 2 3; do
    if [[ ! -e "$WORK" ]] || { rm -rf "$WORK" && [[ ! -e "$WORK" ]]; }; then
      exit "$final_status"
    fi

    if [[ "$attempt" -lt 3 ]]; then
      sleep "0.$attempt"
    fi
  done

  echo "error: could not remove local qualification temporary directory after three attempts: $WORK (original status: $original_status)" >&2

  if [[ "$original_status" -eq 0 ]]; then
    final_status=1
  fi

  exit "$final_status"
}
trap cleanup EXIT

BUILD_LOG="$WORK/test-build.log"
TEST_LOG="$WORK/test.log"
QUALIFICATION_RECEIPT="$WORK/local-ollama-aot-qualification.receipt"
EXPECTED_QUALIFICATION_RECEIPT="local-ollama-aot-qualification:v1"

if [[ "$PERPLEXITY" -eq 1 ]]; then
  EXPECTED_QUALIFICATION_RECEIPT="local-ollama-aot-perplexity-qualification:v1"
fi
if [[ "$PDF" -eq 1 ]]; then
  EXPECTED_QUALIFICATION_RECEIPT="local-ollama-aot-pdf-qualification:v1"
  if [[ "$PERPLEXITY" -eq 1 ]]; then
    EXPECTED_QUALIFICATION_RECEIPT="local-ollama-aot-pdf-perplexity-qualification:v1"
  fi
fi
QUALIFICATION_RECEIPT_FOR_TEST="$QUALIFICATION_RECEIPT"
EXECUTABLE_FOR_TEST="$EXECUTABLE_PATH"
IMAGE_FOR_TEST="$IMAGE_PATH"

if [[ "$WINDOWS_HOST" -eq 1 ]]; then
  QUALIFICATION_RECEIPT_FOR_TEST="$(cygpath -w "$QUALIFICATION_RECEIPT")"
  EXECUTABLE_FOR_TEST="$(cygpath -w "$EXECUTABLE_PATH")"
  IMAGE_FOR_TEST="$(cygpath -w "$IMAGE_PATH")"
fi

reject_warnings() {
  local log="$1"
  local scan_status

  if rg --no-config -n -i '(^|[[:space:]:])warning([[:space:]:]|$)' "$log"; then
    echo "error: local qualification found warning output in $log" >&2
    exit 1
  else
    scan_status=$?
  fi

  if [[ "$scan_status" -ne 1 ]]; then
    echo "error: local qualification warning scan failed with exit code $scan_status for $log" >&2
    exit 1
  fi
}

echo "==> Building the managed local-qualification harness without warnings"
env -u "$PERPLEXITY_KEY_VARIABLE" dotnet build "$TEST_PROJECT" \
  -c "$CONFIGURATION" \
  --artifacts-path "$WORK/test-artifacts" \
  --disable-build-servers \
  -m:1 \
  2>&1 | tee "$BUILD_LOG"

reject_warnings "$BUILD_LOG"

rm -f "$QUALIFICATION_RECEIPT"

echo "==> Running isolated Native AOT + Ollama qualification (cold turns may take up to 3 minutes)"
# The one selected test spends up to two 3-minute host starts and up to five 3-minute cold model turns
# plus its own 45-second steps, so the suite-wide 15 minute hang bound would kill a slow but live
# local model. Baseline stays 30m. PDF adds a shared 5m preflight and 10m phase; 45m admits
# its 37.5m named cold/start/phase allowances plus control/cleanup headroom without a process dump.
ARCANUM_RUN_LOCAL_OLLAMA_AOT_QUALIFICATION=1 \
ARCANUM_OLLAMA_QUALIFICATION_PDF="$PDF" \
ARCANUM_OLLAMA_QUALIFICATION_PDF_EMBEDDING_MODEL="$PDF_EMBEDDING_MODEL" \
ARCANUM_OLLAMA_QUALIFICATION_PDF_EMBEDDING_WINDOW="$PDF_EMBEDDING_WINDOW" \
ARCANUM_OLLAMA_QUALIFICATION_PDF_EMBEDDING_DIMENSIONS="$PDF_EMBEDDING_DIMENSIONS" \
ARCANUM_OLLAMA_QUALIFICATION_PERPLEXITY="$PERPLEXITY" \
ARCANUM_OLLAMA_QUALIFICATION_PERPLEXITY_KEY_VARIABLE="$PERPLEXITY_KEY_VARIABLE" \
ARCANUM_PUBLISHED_EXECUTABLE="$EXECUTABLE_FOR_TEST" \
ARCANUM_OLLAMA_QUALIFICATION_IMAGE="$IMAGE_FOR_TEST" \
ARCANUM_OLLAMA_QUALIFICATION_MODEL="$TEXT_MODEL" \
ARCANUM_OLLAMA_QUALIFICATION_VISION_MODEL="$VISION_MODEL" \
ARCANUM_OLLAMA_QUALIFICATION_ENDPOINT="$ENDPOINT" \
ARCANUM_OLLAMA_QUALIFICATION_RECEIPT="$QUALIFICATION_RECEIPT_FOR_TEST" \
dotnet test "$TEST_PROJECT" \
  -c "$CONFIGURATION" \
  --blame-hang-timeout "$HANG_TIMEOUT" \
  --blame-hang-dump-type none \
  --filter 'FullyQualifiedName=RetroDownfall.Arcanum.Tests.Packaging.PublishedArcanumOllamaQualificationTests.Published_native_aot_preserves_corrected_file_context_and_runs_vision_across_restart' \
  --artifacts-path "$WORK/test-artifacts" \
  --disable-build-servers \
  -m:1 \
  --no-build \
  --no-restore \
  2>&1 | tee "$TEST_LOG"

reject_warnings "$TEST_LOG"

if [[ ! -f "$QUALIFICATION_RECEIPT" ]]; then
  echo "error: selected local qualification test did not execute successfully (success receipt was not created)" >&2
  exit 1
fi

IFS= read -r actual_qualification_receipt <"$QUALIFICATION_RECEIPT" || true
qualification_receipt_byte_count="$(wc -c <"$QUALIFICATION_RECEIPT" | tr -d '[:space:]')"
expected_qualification_receipt_byte_count=$((${#EXPECTED_QUALIFICATION_RECEIPT} + 1))

if [[ "$actual_qualification_receipt" == *$'\r' ]]; then
  actual_qualification_receipt="${actual_qualification_receipt%$'\r'}"
  expected_qualification_receipt_byte_count=$((${#EXPECTED_QUALIFICATION_RECEIPT} + 2))
fi

if [[ "$actual_qualification_receipt" != "$EXPECTED_QUALIFICATION_RECEIPT" \
  || "$qualification_receipt_byte_count" != "$expected_qualification_receipt_byte_count" ]]; then
  echo "error: selected local qualification test did not execute successfully (invalid success receipt)" >&2
  exit 1
fi

echo "==> Native AOT first-session, durable correction, attachment history, restart, vision, and canonical timestamp cursor/storage checks are healthy"

if [[ "$PERPLEXITY" -eq 1 ]]; then
  echo "==> Live Perplexity search, parsed citation recall, and durable tool exchange are healthy"
fi

if [[ "$PDF" -eq 1 ]]; then
  echo "==> PDF canonical upload, text-role arithmetic, pin-only follow-up and exact-source durable indexing are healthy"
fi
