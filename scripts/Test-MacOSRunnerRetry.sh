#!/usr/bin/env bash

set -euo pipefail

ROOT_PATH=$(cd "$(dirname "$0")/.." && pwd)
temp_root=$(mktemp -d "${TMPDIR:-/tmp}/kusto-macos-retry-test-XXXXXX")
trap 'rm -rf "$temp_root"' EXIT
mkdir -p "${temp_root}/bin" "${temp_root}/state"

fail() {
    echo "Error: $*" >&2
    exit 1
}

# Responses mirror the real API shapes seen on runs that lost a macOS runner.
cat > "${temp_root}/bin/gh" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
method=
path=
fields=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        api|--paginate) ;;
        -X) method="$2"; shift ;;
        -f|-F) fields+=("$2"); shift ;;
        *) path="$1" ;;
    esac
    shift
done
# Like gh, default to POST when fields are passed.
if [[ -z "$method" ]]; then
    method=GET
    if [[ ${#fields[@]} -gt 0 ]]; then method=POST; fi
fi
printf '%s %s\n' "$method" "$path" >> "$MOCK_CALLS"
attempt=$(cat "${MOCK_STATE}/attempt")

is_lost() {
    [[ " $MOCK_LOST_ATTEMPTS " == *" $1 "* ]]
}

case "$method $path" in
    "GET repos/owner/repo/actions/runs/42")
        if [[ -f "${MOCK_STATE}/in-progress" ]]; then
            rm "${MOCK_STATE}/in-progress"
            echo "{\"run_attempt\": ${attempt}, \"status\": \"in_progress\", \"conclusion\": null}"
        else
            conclusion=success
            if is_lost "$attempt"; then conclusion=failure; fi
            echo "{\"run_attempt\": ${attempt}, \"status\": \"completed\", \"conclusion\": \"${conclusion}\"}"
        fi
        ;;
    "GET repos/owner/repo/actions/workflows/7/runs")
        newer=''
        if [[ "$MOCK_NEWER_RUN" == true ]]; then
            newer='{"id": 43, "run_number": 11, "head_repository": {"full_name": "owner/repo"}},'
        fi
        # Like the API, runs on other branches only show up when the branch filter is missing.
        if [[ " ${fields[*]} " != *" branch=feature "* ]]; then
            newer+='{"id": 98, "run_number": 13, "head_repository": {"full_name": "owner/repo"}},'
        fi
        echo "{\"workflow_runs\": [${newer}
            {\"id\": 99, \"run_number\": 12, \"head_repository\": {\"full_name\": \"fork/repo\"}},
            {\"id\": 42, \"run_number\": 10, \"head_repository\": {\"full_name\": \"owner/repo\"}}]}"
        ;;
    "GET repos/owner/repo/actions/runs/42/attempts/"*"/jobs?per_page=100")
        n=${path#*/attempts/}
        n=${n%%/*}
        mac=success
        second_mac=success
        if is_lost "$n"; then
            mac=cancelled
            if [[ "$MOCK_SECOND_MAC_LOST" == true ]]; then second_mac=cancelled; fi
        fi
        # Two pages, as gh api --paginate prints them.
        echo "{\"jobs\": [
            {\"id\": 1${n}0, \"name\": \"build\", \"conclusion\": \"success\", \"labels\": [\"ubuntu-latest\"]},
            {\"id\": 1${n}1, \"name\": \"test (macos-latest)\", \"conclusion\": \"${mac}\", \"labels\": [\"macos-latest\"]}]}"
        echo "{\"jobs\": [
            {\"id\": 1${n}2, \"name\": \"publish-macos\", \"conclusion\": \"${second_mac}\", \"labels\": [\"macos-latest\"]},
            {\"id\": 1${n}3, \"name\": \"test (ubuntu-latest)\", \"conclusion\": \"cancelled\", \"labels\": [\"ubuntu-latest\"]},
            {\"id\": 1${n}4, \"name\": \"bundle\", \"conclusion\": \"skipped\", \"labels\": []}]}"
        ;;
    "GET repos/owner/repo/check-runs/"*"/annotations?per_page=100")
        id=${path#*/check-runs/}
        id=${id%%/*}
        if [[ "$MOCK_CANCEL" == ordinary && "$id" != *3 ]]; then
            echo '[{"annotation_level": "failure", "message": "The operation was canceled."}]'
        else
            echo '[{"annotation_level": "failure", "message": "The job was not acquired by Runner of type hosted even after multiple attempts"},
                {"annotation_level": "notice", "message": "Due to capacity constraints, jobs targeting macOS arm64 runners may experience longer queue times."}]'
        fi
        ;;
    "POST repos/owner/repo/actions/jobs/"*"/rerun"|"POST repos/owner/repo/actions/runs/42/rerun-failed-jobs")
        echo $((attempt + 1)) > "${MOCK_STATE}/attempt"
        touch "${MOCK_STATE}/in-progress"
        echo '{}'
        ;;
    *)
        echo "Unexpected gh call: $method $path" >&2
        exit 1
        ;;
esac
MOCK
chmod +x "${temp_root}/bin/gh"

export PATH="${temp_root}/bin:$PATH"
export GITHUB_REPOSITORY=owner/repo RUN_ID=42 WORKFLOW_ID=7 HEAD_BRANCH=feature HEAD_REPOSITORY=owner/repo POLL_SECONDS=0
export MOCK_CALLS="${temp_root}/calls" MOCK_STATE="${temp_root}/state"
export MOCK_LOST_ATTEMPTS MOCK_NEWER_RUN MOCK_SECOND_MAC_LOST MOCK_CANCEL

reset_mock() {
    MOCK_LOST_ATTEMPTS=1 MOCK_NEWER_RUN=false MOCK_SECOND_MAC_LOST=false MOCK_CANCEL=runner-lost
}

# Usage: run_retry <run's current attempt> <attempt from the workflow_run event>
run_retry() {
    : > "$MOCK_CALLS"
    echo "$1" > "${MOCK_STATE}/attempt"
    rm -f "${MOCK_STATE}/in-progress"
    RUN_ATTEMPT="$2" bash "${ROOT_PATH}/scripts/retry-macos-runner-loss.sh" 2>&1
}

reruns() {
    grep '^POST ' "$MOCK_CALLS" || true
}

reset_mock
output=$(run_retry 1 1) || fail "A lost macOS runner must be retried: $output"
[[ "$(reruns)" == "POST repos/owner/repo/actions/jobs/111/rerun" ]] || fail "Expected only the lost job to be re-run once: $(reruns)"
[[ "$output" == *"Waiting for run 42 attempt 2"* ]] || fail "Expected the retry to wait for attempt 2: $output"
[[ "$(cat "${MOCK_STATE}/attempt")" == 2 ]] || fail "A successful retry must not be re-run again."

MOCK_LOST_ATTEMPTS="1 2"
output=$(run_retry 1 1) || fail "Repeated runner loss must be retried: $output"
expected=$'POST repos/owner/repo/actions/jobs/111/rerun\nPOST repos/owner/repo/actions/jobs/121/rerun'
[[ "$(reruns)" == "$expected" ]] || fail "Expected two job re-runs: $(reruns)"
[[ "$(tail -n 1 "$MOCK_CALLS")" == "POST repos/owner/repo/actions/jobs/121/rerun" ]] || fail "The final retry must not wait for its result."

reset_mock
MOCK_LOST_ATTEMPTS=3
output=$(run_retry 3 3) || fail "Reaching the retry limit must not fail: $output"
[[ -z "$(reruns)" ]] || fail "Attempt 3 must not be re-run: $(reruns)"
[[ "$output" == *"retry limit"* ]] || fail "Expected a retry limit warning: $output"

reset_mock
MOCK_CANCEL=ordinary
output=$(run_retry 1 1) || fail "An ordinary cancellation must not fail: $output"
[[ -z "$(reruns)" ]] || fail "Ordinary cancellations and non-macOS runner loss must not be retried: $(reruns)"

reset_mock
MOCK_NEWER_RUN=true
output=$(run_retry 1 1) || fail "A superseded run must not fail: $output"
[[ -z "$(reruns)" ]] || fail "A superseded run must not be re-run: $(reruns)"
[[ "$output" == *"supersedes"* ]] || fail "Expected a notice about the newer run: $output"

reset_mock
output=$(run_retry 2 1) || fail "An already re-run run must not fail: $output"
[[ -z "$(reruns)" ]] || fail "A run that already moved on must not be re-run: $(reruns)"

reset_mock
MOCK_SECOND_MAC_LOST=true
output=$(run_retry 1 1) || fail "Several lost macOS jobs must be retried: $output"
[[ "$(reruns)" == "POST repos/owner/repo/actions/runs/42/rerun-failed-jobs" ]] || fail "Expected failed jobs to be re-run together: $(reruns)"

echo "macOS runner retry tests passed."
