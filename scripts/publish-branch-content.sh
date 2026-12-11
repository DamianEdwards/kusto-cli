#!/usr/bin/env bash

set -euo pipefail

if [[ $# -lt 3 || $# -gt 4 ]]; then
  echo "Usage: publish-branch-content.sh <branch> <source-directory> <commit-message> [snapshot-tag]" >&2
  exit 1
fi

BRANCH="$1"
SOURCE_DIR="$(cd "$2" && pwd)"
COMMIT_MESSAGE="$3"
SNAPSHOT_TAG="${4:-}"
REPO_ROOT="$(git rev-parse --show-toplevel)"
TEMP_ROOT="$(mktemp -d "${RUNNER_TEMP:?RUNNER_TEMP must be set}/publish-branch-XXXXXX")"
WORKTREE_DIR="${TEMP_ROOT}/worktree"

cleanup() {
  if [[ -d "$WORKTREE_DIR" ]]; then
    git -C "$REPO_ROOT" worktree remove "$WORKTREE_DIR" --force >/dev/null 2>&1 || true
  fi
  rm -rf "$TEMP_ROOT"
}
trap cleanup EXIT

REMOTE_BRANCH_REF=$(git -C "$REPO_ROOT" ls-remote --heads origin "refs/heads/${BRANCH}")
if [[ -n "$REMOTE_BRANCH_REF" ]]; then
  git -C "$REPO_ROOT" fetch origin "refs/heads/${BRANCH}:refs/remotes/origin/${BRANCH}" >/dev/null
  git -C "$REPO_ROOT" worktree add --detach "$WORKTREE_DIR" "origin/${BRANCH}" >/dev/null
  git -C "$WORKTREE_DIR" checkout -B "$BRANCH" "origin/${BRANCH}" >/dev/null
else
  git -C "$REPO_ROOT" worktree add --detach "$WORKTREE_DIR" HEAD >/dev/null
  git -C "$WORKTREE_DIR" checkout --orphan "$BRANCH" >/dev/null
fi

find "$WORKTREE_DIR" -mindepth 1 -maxdepth 1 ! -name '.git' -exec rm -rf {} +
cp -R "$SOURCE_DIR"/. "$WORKTREE_DIR"/
git -C "$WORKTREE_DIR" add -A

if git -C "$WORKTREE_DIR" diff --cached --quiet; then
  git -C "$WORKTREE_DIR" rev-parse HEAD
  exit 0
fi

git -C "$WORKTREE_DIR" \
  -c user.name="${GIT_AUTHOR_NAME:-github-actions[bot]}" \
  -c user.email="${GIT_AUTHOR_EMAIL:-41898282+github-actions[bot]@users.noreply.github.com}" \
  commit -m "$COMMIT_MESSAGE" >/dev/null
if [[ -n "$SNAPSHOT_TAG" ]]; then
  # The new branch contents may depend on files served from the immutable tag.
  git -C "$WORKTREE_DIR" \
    -c user.name="${GIT_AUTHOR_NAME:-github-actions[bot]}" \
    -c user.email="${GIT_AUTHOR_EMAIL:-41898282+github-actions[bot]@users.noreply.github.com}" \
    tag -a "$SNAPSHOT_TAG" -m "Published snapshot ${SNAPSHOT_TAG}"
  git -C "$WORKTREE_DIR" push origin "refs/tags/${SNAPSHOT_TAG}" >/dev/null
else
  git -C "$WORKTREE_DIR" push origin "HEAD:refs/heads/${BRANCH}" >/dev/null
fi
git -C "$WORKTREE_DIR" rev-parse HEAD
