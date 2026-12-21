#!/usr/bin/env bash
# Lightweight PID 1 supervisor for Octopus Cloud Host containers.
# Isolates octopus-host process lifecycle from the container so octopus-host can be
# hot-updated and restarted in place without restarting the container or disrupting
# user background services, tmux sessions, installed packages, or device identity.
set -u

RUNTIME_DIR="${OCTOPUS_RUNTIME_DIR:-/var/lib/octopus/runtime}"
BAKED_DIR="${OCTOPUS_BAKED_HOST_DIR:-/opt/octopus-host}"
HOT_RELOAD_EXIT_CODE=75
CRASH_BACKOFF_RESET_SECONDS=20
MAX_PENDING_FAILURES=2

export OCTOPUS_SUPERVISOR_VERSION="1"
export OCTOPUS_RUNTIME_DIR="${RUNTIME_DIR}"
export OCTOPUS_HOT_RELOAD_EXIT_CODE="${HOT_RELOAD_EXIT_CODE}"

mkdir -p "${RUNTIME_DIR}/releases" "${RUNTIME_DIR}/staging" 2>/dev/null || true

SHUTDOWN_REQUESTED=0
RELOAD_REQUESTED=0
CHILD_PID=""

log() {
    printf '[octopus-supervisor] %s\n' "$*"
}

stop_child() {
    local sig="${1:-TERM}"
    if [ -n "${CHILD_PID}" ] && kill -0 "${CHILD_PID}" 2>/dev/null; then
        kill "-${sig}" "${CHILD_PID}" 2>/dev/null || true
        local waited=0
        while kill -0 "${CHILD_PID}" 2>/dev/null && [ "${waited}" -lt 100 ]; do
            sleep 0.1
            waited=$((waited + 1))
        done
        if kill -0 "${CHILD_PID}" 2>/dev/null; then
            log "child pid=${CHILD_PID} did not exit in 10s; sending SIGKILL"
            kill -KILL "${CHILD_PID}" 2>/dev/null || true
        fi
    fi
}

on_shutdown() {
    SHUTDOWN_REQUESTED=1
    log "received stop signal; shutting down octopus-host..."
    stop_child TERM
}

on_reload() {
    RELOAD_REQUESTED=1
    log "received SIGUSR1; hot-reloading octopus-host..."
    stop_child TERM
}

trap on_shutdown TERM INT
trap on_reload USR1

resolve_host_binary() {
    local current_bin="${RUNTIME_DIR}/current/octopus-host"
    if [ -x "${current_bin}" ]; then
        printf '%s\n' "${current_bin}"
        return 0
    fi
    printf '%s\n' "${BAKED_DIR}/octopus-host"
}

rollback_pending_release() {
    local reason="$1"
    local failed_target=""
    if [ -L "${RUNTIME_DIR}/current" ]; then
        failed_target="$(readlink "${RUNTIME_DIR}/current" 2>/dev/null || true)"
    fi

    local prev_target=""
    if [ -L "${RUNTIME_DIR}/previous" ]; then
        prev_target="$(readlink "${RUNTIME_DIR}/previous" 2>/dev/null || true)"
    fi

    if [ -n "${prev_target}" ] && [ -x "${prev_target}/octopus-host" ]; then
        ln -sfn "${prev_target}" "${RUNTIME_DIR}/current.rollback"
        mv -Tf "${RUNTIME_DIR}/current.rollback" "${RUNTIME_DIR}/current"
        log "rolled back runtime from '${failed_target}' to previous '${prev_target}' (${reason})"
    else
        rm -f "${RUNTIME_DIR}/current"
        log "rolled back runtime from '${failed_target}' to baked '${BAKED_DIR}' (${reason})"
    fi

    rm -f "${RUNTIME_DIR}/pending-validation"
    printf '{"rolledBackAt":"%s","failedTarget":"%s","reason":"%s"}\n' \
        "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
        "${failed_target}" \
        "${reason}" > "${RUNTIME_DIR}/last-rollback.json" 2>/dev/null || true
}

pending_failures=0
crash_backoff=1

while true; do
    if [ "${SHUTDOWN_REQUESTED}" -eq 1 ]; then
        exit 0
    fi

    RELOAD_REQUESTED=0
    HOST_BIN="$(resolve_host_binary)"
    HOST_DIR="$(dirname "${HOST_BIN}")"
    # Keep PATH pointing at the active runtime dir first so octopus-signal matches octopus-host.
    export PATH="${HOST_DIR}:${PATH}"

    start_epoch="$(date +%s)"
    log "starting ${HOST_BIN}"
    "${HOST_BIN}" "$@" &
    CHILD_PID=$!

    exit_code=0
    wait "${CHILD_PID}" || exit_code=$?
    # If wait was interrupted by a trapped signal (e.g. SIGTERM/SIGUSR1), finish reaping the child.
    if [ -n "${CHILD_PID}" ] && kill -0 "${CHILD_PID}" 2>/dev/null; then
        wait "${CHILD_PID}" || exit_code=$?
    fi
    CHILD_PID=""

    elapsed=$(( $(date +%s) - start_epoch ))

    if [ "${SHUTDOWN_REQUESTED}" -eq 1 ]; then
        log "stopped cleanly (exit=${exit_code})"
        exit 0
    fi

    if [ "${RELOAD_REQUESTED}" -eq 1 ] || [ "${exit_code}" -eq "${HOT_RELOAD_EXIT_CODE}" ]; then
        log "hot-reloading octopus-host (exit=${exit_code}, uptime=${elapsed}s)"
        pending_failures=0
        crash_backoff=1
        continue
    fi

    # The host clears this only after the original device is online. Even a clean or late exit
    # before confirmation is a failed boot; uptime alone must never validate the release.
    if [ -f "${RUNTIME_DIR}/pending-validation" ]; then
        pending_failures=$((pending_failures + 1))
        log "unconfirmed runtime exited (exit=${exit_code}, uptime=${elapsed}s, attempt=${pending_failures}/${MAX_PENDING_FAILURES})"
        if [ "${pending_failures}" -ge "${MAX_PENDING_FAILURES}" ]; then
            rollback_pending_release "exit_${exit_code}_after_${elapsed}s"
            pending_failures=0
            crash_backoff=1
            continue
        fi
    elif [ "${exit_code}" -eq 0 ]; then
        log "octopus-host exited cleanly (exit=0); stopping supervisor"
        exit 0
    else
        pending_failures=0
    fi

    log "octopus-host crashed (exit=${exit_code}, uptime=${elapsed}s); restarting in ${crash_backoff}s..."
    sleep "${crash_backoff}"
    if [ "${elapsed}" -ge "${CRASH_BACKOFF_RESET_SECONDS}" ]; then
        crash_backoff=1
    elif [ "${crash_backoff}" -lt 5 ]; then
        crash_backoff=$((crash_backoff + 1))
    fi
done
