#!/usr/bin/env bash

# Re-runs a failed workflow run whose macOS job never got a hosted runner. Each retry re-runs only that job and
# its dependents. The loop waits for each retry so the cap holds even if re-runs don't trigger workflow_run again.

set -euo pipefail

: "${GITHUB_REPOSITORY:?}" "${RUN_ID:?}" "${RUN_ATTEMPT:?}" "${WORKFLOW_ID:?}" "${HEAD_BRANCH:?}" "${HEAD_REPOSITORY:?}"
MAX_ATTEMPTS="${MAX_ATTEMPTS:-3}"
POLL_SECONDS="${POLL_SECONDS:-60}"
RUNNER_LOST_MESSAGE='was not acquired by Runner'

repo_api="repos/${GITHUB_REPOSITORY}"

read_run() {
    gh api "${repo_api}/actions/runs/${RUN_ID}" | jq -r '"\(.run_attempt) \(.status) \(.conclusion // "none")"'
}

newest_run_id() {
    gh api -X GET "${repo_api}/actions/workflows/${WORKFLOW_ID}/runs" -f branch="$HEAD_BRANCH" -F per_page=100 |
        jq -r --arg repo "$HEAD_REPOSITORY" \
            '[.workflow_runs[] | select(.head_repository.full_name == $repo)] | max_by(.run_number) | .id // empty'
}

attempt="$RUN_ATTEMPT"
while true; do
    run_state=$(read_run)
    read -r current_attempt status conclusion <<< "$run_state"
    if [[ "$current_attempt" != "$attempt" ]]; then
        echo "::notice::Run ${RUN_ID} is already on attempt ${current_attempt}; leaving attempt ${attempt} alone."
        exit 0
    fi
    if [[ "$status" != completed || "$conclusion" != failure ]]; then
        echo "Run ${RUN_ID} attempt ${attempt} is ${status} (${conclusion}); nothing to retry."
        exit 0
    fi

    # Re-running an older PR run would cancel the newer one, and an older CI run would publish stale versions.
    newest=$(newest_run_id)
    if [[ -n "$newest" && "$newest" != "$RUN_ID" ]]; then
        echo "::notice::Run ${newest} supersedes run ${RUN_ID}; not retrying."
        exit 0
    fi

    candidates=$(gh api --paginate "${repo_api}/actions/runs/${RUN_ID}/attempts/${attempt}/jobs?per_page=100" |
        jq -r -s '.[].jobs[] | select(.conclusion == "cancelled" and any((.labels // [])[]; startswith("macos"))) | "\(.id)\t\(.name)"')
    lost_jobs=()
    while IFS=$'\t' read -r job_id job_name; do
        [[ -n "$job_id" ]] || continue
        annotations=$(gh api "${repo_api}/check-runs/${job_id}/annotations?per_page=100")
        if jq -e --arg message "$RUNNER_LOST_MESSAGE" \
            'any(.[]; .annotation_level == "failure" and (.message | contains($message)))' <<< "$annotations" > /dev/null; then
            echo "Job '${job_name}' (${job_id}) was cancelled because no macOS runner picked it up."
            lost_jobs+=("$job_id")
        fi
    done <<< "$candidates"

    if [[ ${#lost_jobs[@]} -eq 0 ]]; then
        echo "Run ${RUN_ID} attempt ${attempt} didn't fail because of a lost macOS runner; nothing to retry."
        exit 0
    fi
    if (( attempt >= MAX_ATTEMPTS )); then
        echo "::warning::Run ${RUN_ID} lost a macOS runner on attempt ${attempt}, the retry limit; re-run it manually."
        exit 0
    fi

    if [[ ${#lost_jobs[@]} -eq 1 ]]; then
        echo "::notice::Re-running job ${lost_jobs[0]} of run ${RUN_ID} (attempt $((attempt + 1)) of ${MAX_ATTEMPTS})."
        gh api -X POST "${repo_api}/actions/jobs/${lost_jobs[0]}/rerun" > /dev/null
    else
        echo "::notice::Re-running failed jobs of run ${RUN_ID} (attempt $((attempt + 1)) of ${MAX_ATTEMPTS})."
        gh api -X POST "${repo_api}/actions/runs/${RUN_ID}/rerun-failed-jobs" > /dev/null
    fi

    attempt=$((attempt + 1))
    if (( attempt >= MAX_ATTEMPTS )); then
        exit 0
    fi

    echo "Waiting for run ${RUN_ID} attempt ${attempt} to finish..."
    while true; do
        sleep "$POLL_SECONDS"
        run_state=$(read_run)
        read -r current_attempt status conclusion <<< "$run_state"
        if (( current_attempt > attempt )) || [[ "$current_attempt" == "$attempt" && "$status" == completed ]]; then
            break
        fi
    done
done
