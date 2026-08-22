#!/usr/bin/env bash
#
# Build, mount and exercise the HelloFs example.
#
# Three things here are deliberate, and each is a trap this repository has already been bitten by:
#
#   * Every command that touches the mount point runs under `timeout`. A FUSE mount whose server
#     has gone away answers no syscalls at all, so a bug above would otherwise turn a failed
#     assertion into a script that hangs forever — and because `ls` on a directory stats its
#     children, a wedged mount under /tmp takes anything reading /tmp down with it.
#
#   * Mount state is read from /proc/self/mounts rather than probed with stat, for the same reason.
#
#   * The compiled binary is launched directly rather than through `dotnet run`, which does not
#     forward SIGINT to the application. Ctrl+C would be swallowed and the mount left behind.
#
set -euo pipefail

readonly SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
readonly PROJECT="$SCRIPT_DIR/HelloFs.csproj"
readonly DEFAULT_MOUNT_DIR="$SCRIPT_DIR/mnt"

# Debug on purpose. DeFUSE's double-reply detection throws only in DEBUG builds — a Release build
# drops the second reply silently — so a filesystem being developed against this example wants the
# noisier configuration. Override with CONFIGURATION=Release to exercise the shipping path.
readonly CONFIGURATION="${CONFIGURATION:-Debug}"
readonly TARGET_FRAMEWORK="${TARGET_FRAMEWORK:-net8.0}"
readonly BINARY="$SCRIPT_DIR/bin/$CONFIGURATION/$TARGET_FRAMEWORK/HelloFs"

readonly FILE_NAME='hello.txt'
readonly EXPECTED_CONTENT='Hello from DeFUSE!'
readonly EXPECTED_SIZE=19

# Long enough that a slow machine does not produce a spurious failure, short enough that a genuine
# hang is reported rather than waited on.
readonly FS_TIMEOUT=10
readonly STARTUP_TIMEOUT=30
# FuseSession.Dispose joins the handshake thread, joins the reader, and drains async
# handlers - three five-second ceilings - so teardown's worst case is longer than any
# single filesystem operation's.
readonly TEARDOWN_TIMEOUT=25

if [[ -t 1 ]]; then
    C_OK=$'\033[32m'; C_BAD=$'\033[31m'; C_DIM=$'\033[2m'; C_OFF=$'\033[0m'
else
    C_OK=''; C_BAD=''; C_DIM=''; C_OFF=''
fi
readonly C_OK C_BAD C_DIM C_OFF

checks_run=0
checks_failed=0
fs_pid=''
log_file=''
mount_dir=''

note() { printf '%s\n' "${C_DIM}$*${C_OFF}"; }
die()  { printf '%s\n' "${C_BAD}error:${C_OFF} $*" >&2; exit 1; }

usage() {
    cat <<EOF
usage: ${0##*/} [test|run|clean] [MOUNTPOINT] [HelloFs flags...]

  test    build, mount, run the checks, unmount, report   (the default)
  run     build, mount, and stay up until Ctrl+C
  clean   detach a mount point left behind by a killed run

MOUNTPOINT defaults to ./mnt beside this script, and is created if it does not exist.
Flags after it are passed to HelloFs: --allow-other, --allow-root.

  CONFIGURATION=Release ${0##*/}        # check the shipping build instead of Debug
EOF
}

# ---------------------------------------------------------------- mount-table helpers

# Prints the filesystem type if the argument is a mount point, nothing otherwise. Reads the mount
# table rather than touching the path, so it is safe against a mount with nothing serving it.
# Targets containing spaces appear escaped as \040 in this file.
mount_type() {
    awk -v want="$1" '
        {
            gsub(/\\040/, " ", $2)
            if ($2 == want) { print $3; exit }
        }' /proc/self/mounts
}

is_mounted()  { [[ -n "$(mount_type "$1")" ]]; }
not_mounted() { [[ -z "$(mount_type "$1")" ]]; }

# Detaches the argument if it is still mounted. Lazy on purpose: an eager unmount fails with EBUSY
# while anything still has the filesystem open, and by then there is nothing left to retry with.
force_unmount() {
    local target="$1"

    not_mounted "$target" && return 0

    note "detaching $target"
    for attempt in 'fusermount3 -u -z' 'fusermount -u -z' 'umount -l'; do
        # shellcheck disable=SC2086
        timeout "$FS_TIMEOUT" $attempt "$target" >/dev/null 2>&1 || true
        not_mounted "$target" && return 0
    done

    printf '%s\n' "${C_BAD}$target is still mounted; clean up by hand:${C_OFF}" >&2
    printf '  fusermount3 -u -z %q\n' "$target" >&2
    return 1
}

# ---------------------------------------------------------------- assertions

check() {
    local description="$1"
    shift

    checks_run=$((checks_run + 1))

    if "$@"; then
        printf '  %sPASS%s %s\n' "$C_OK" "$C_OFF" "$description"
    else
        checks_failed=$((checks_failed + 1))
        printf '  %sFAIL%s %s\n' "$C_BAD" "$C_OFF" "$description"
    fi
}

# Compares a command's output against an expected value, reporting what it actually produced.
# Bounded, because the thing being asked is a FUSE mount.
expect_output() {
    local expected="$1"
    shift

    local actual status
    actual="$(timeout "$FS_TIMEOUT" "$@" 2>&1)" && status=0 || status=$?

    if (( status == 124 )); then
        printf '       timed out: %s\n' "$*" >&2
        return 1
    fi

    if (( status != 0 )); then
        printf '       exited %d: %s\n       output: %s\n' "$status" "$*" "$actual" >&2
        return 1
    fi

    if [[ "$actual" != "$expected" ]]; then
        printf '       expected %q\n       got      %q\n' "$expected" "$actual" >&2
        return 1
    fi
}

# Asserts that a command fails, and that its diagnostic mentions the expected reason. A timeout
# exits 124, which is a hang rather than a refusal and must never be mistaken for one.
expect_failure() {
    local reason="$1"
    shift

    local output status
    output="$(timeout "$FS_TIMEOUT" "$@" 2>&1)" && status=0 || status=$?

    if (( status == 0 )); then
        printf '       expected a failure, but it succeeded: %s\n' "$*" >&2
        return 1
    fi

    if (( status == 124 )); then
        printf '       timed out instead of failing: %s\n' "$*" >&2
        return 1
    fi

    if [[ -n "$reason" && "${output,,}" != *"${reason,,}"* ]]; then
        printf '       expected a %q failure, got %q\n' "$reason" "$output" >&2
        return 1
    fi
}

# Compares the mount table entry directly. `timeout` cannot run a shell function, and reading /proc
# needs no bound anyway, so this does not go through expect_output.
expect_mount_type() {
    local expected="$1" actual
    actual="$(mount_type "$2")"

    if [[ "$actual" != "$expected" ]]; then
        printf '       expected fstype %q, got %q\n' "$expected" "$actual" >&2
        return 1
    fi
}

# Eight concurrent readers must all see the same bytes. Handlers may run on the reader thread and on
# the thread pool at the same time, so this is the cheapest check that the reply path keeps each
# request's buffer to itself.
#
# The list is built with a loop rather than `yes | head`, which would kill `yes` with SIGPIPE and,
# under `set -o pipefail`, fail the whole pipeline for a reason that has nothing to do with the
# filesystem.
concurrent_reads_agree() {
    local file="$1" output list=''

    for _ in 1 2 3 4 5 6 7 8; do
        list+="$file"$'\n'
    done

    output="$(printf '%s' "$list" | timeout "$FS_TIMEOUT" xargs -P 4 -n 1 cat | sort -u)" || return 1
    [[ "$output" == "$EXPECTED_CONTENT" ]]
}

# ---------------------------------------------------------------- lifecycle

require_environment() {
    [[ -r /proc/self/mounts ]] || die 'this script needs /proc/self/mounts, so it is Linux-only.'
    command -v dotnet >/dev/null || die 'dotnet is not on PATH.'
    command -v fusermount3 >/dev/null || command -v fusermount >/dev/null ||
        die 'neither fusermount3 nor fusermount is on PATH; install the fuse3 package.'
    [[ -e /dev/fuse ]] || die '/dev/fuse does not exist; the fuse kernel module is not loaded.'
    [[ -r /dev/fuse && -w /dev/fuse ]] || die '/dev/fuse is not readable and writable by this user.'
}

# Build output is held back and shown only on failure. A successful build has nothing to say that is
# worth pushing the check results off the screen.
build() {
    note "building $CONFIGURATION"

    local output
    if ! output="$(dotnet build "$PROJECT" -c "$CONFIGURATION" --nologo -v quiet 2>&1)"; then
        printf '%s\n' "$output" >&2
        die 'the build failed.'
    fi

    [[ -x "$BINARY" ]] || die "built, but $BINARY is missing. Try TARGET_FRAMEWORK=<tfm>."
}

# Creates the mount point, which is the one piece of setup a caller should not have to do by hand.
prepare_mount_dir() {
    local target="$1"

    if [[ -e "$target" && ! -d "$target" ]]; then
        die "$target exists and is not a directory."
    fi

    if is_mounted "$target"; then
        die "$target is already mounted as $(mount_type "$target"). Run: ${0##*/} clean $(printf %q "$target")"
    fi

    if [[ ! -d "$target" ]]; then
        note "creating $target"
        mkdir -p "$target"
    fi

    # Not a FUSE rule, but a mount hides whatever is underneath it, and silently hiding a caller's
    # files is worse than stopping.
    if [[ -n "$(ls -A "$target" 2>/dev/null)" ]]; then
        die "$target is not empty; mounting over it would hide its contents."
    fi
}

# Starts HelloFs and waits until it reports the mount is live.
#
# The wait is on the process's own "Mounted." line rather than a sleep. That line is printed after
# `await session.Ready`, which the INIT handshake completes — so it means the kernel has accepted
# the mount and requests are being served, not merely that some time has passed.
#
# `( trap - INT; exec ... ) &` rather than a plain `cmd &`, and this is load-bearing. POSIX requires
# a non-interactive shell to start an asynchronous command with SIGINT and SIGQUIT *ignored*, and
# .NET respects an inherited SIG_IGN rather than overriding it — so `Console.CancelKeyPress` is
# never wired up and `kill -INT` on the child does nothing at all. Resetting the disposition in a
# subshell that then `exec`s means $! is still the filesystem's own pid, and the teardown check
# below exercises the same path a person pressing Ctrl+C would.
start_fs() {
    local target="$1"
    shift

    log_file="$(mktemp -t hellofs-log.XXXXXX)"

    ( trap - INT; exec "$BINARY" "$target" "$@" ) >"$log_file" 2>&1 &
    fs_pid=$!

    local waited=0
    while (( waited < STARTUP_TIMEOUT * 10 )); do
        if grep -q '^Mounted\.' "$log_file" 2>/dev/null; then
            note "mounted on $target (pid $fs_pid)"
            return 0
        fi

        if ! kill -0 "$fs_pid" 2>/dev/null; then
            printf '%s\n' "${C_BAD}HelloFs exited before the mount came up:${C_OFF}" >&2
            sed 's/^/  /' "$log_file" >&2
            wait "$fs_pid" 2>/dev/null || true
            fs_pid=''
            return 1
        fi

        sleep 0.1
        waited=$((waited + 1))
    done

    printf '%s\n' "${C_BAD}timed out waiting for the mount:${C_OFF}" >&2
    sed 's/^/  /' "$log_file" >&2
    return 1
}

# Stops HelloFs the way a person would, with Ctrl+C, so the unmount path being checked is the real
# one rather than a kill that skips teardown entirely.
stop_fs() {
    [[ -n "$fs_pid" ]] || return 1

    kill -INT "$fs_pid" 2>/dev/null || true

    local waited=0
    while kill -0 "$fs_pid" 2>/dev/null && (( waited < TEARDOWN_TIMEOUT * 10 )); do
        sleep 0.1
        waited=$((waited + 1))
    done

    if kill -0 "$fs_pid" 2>/dev/null; then
        printf '       HelloFs did not exit within %ds of SIGINT\n' "$TEARDOWN_TIMEOUT" >&2
        kill -9 "$fs_pid" 2>/dev/null || true
        wait "$fs_pid" 2>/dev/null || true
        fs_pid=''
        return 1
    fi

    local status=0
    wait "$fs_pid" 2>/dev/null || status=$?
    fs_pid=''

    if (( status != 0 )); then
        printf '       HelloFs exited %d rather than 0\n' "$status" >&2
        return 1
    fi
}

# Runs on every exit, including a failed assertion or a Ctrl+C aimed at this script. Leaving a mount
# behind is the one outcome worth going out of the way to prevent.
cleanup() {
    local status=$?
    trap - EXIT INT TERM

    if [[ -n "$fs_pid" ]]; then
        kill -INT "$fs_pid" 2>/dev/null || true
        sleep 0.5
        kill -9 "$fs_pid" 2>/dev/null || true
        wait "$fs_pid" 2>/dev/null || true
    fi

    if [[ -n "$mount_dir" ]]; then
        force_unmount "$mount_dir" || status=1
    fi

    if [[ -n "$log_file" ]]; then
        rm -f "$log_file"
    fi

    exit "$status"
}

# ---------------------------------------------------------------- commands

cmd_run() {
    local target="$1"
    shift

    mount_dir="$target"

    require_environment
    build
    prepare_mount_dir "$target"

    note 'starting in the foreground; stop with Ctrl+C'

    # exec, so Ctrl+C reaches HelloFs itself and its own unmount runs. Nothing after this line
    # would execute anyway, which is why the cleanup trap is not installed for this command.
    exec "$BINARY" "$target" "$@"
}

cmd_clean() {
    local target="$1"

    if not_mounted "$target"; then
        note "$target is not mounted"
        return 0
    fi

    force_unmount "$target"
}

cmd_test() {
    local target="$1"
    shift

    mount_dir="$target"
    trap cleanup EXIT INT TERM

    require_environment
    build
    prepare_mount_dir "$target"
    start_fs "$target" "$@" || die 'the filesystem did not come up.'

    local file="$target/$FILE_NAME"

    printf '\n%s\n' 'the mount'
    check 'appears in the mount table as a DeFUSE filesystem' \
        expect_mount_type 'fuse.defuse' "$target"
    check 'negotiated a protocol version and a write size' \
        grep -qE '^Negotiated FUSE 7\.[0-9]+, max_write=[0-9]+' "$log_file"
    check 'serves only the mounting user by default' \
        grep -q 'for Owner\.\.\.$' "$log_file"

    printf '\n%s\n' 'readdir'
    check "lists exactly $FILE_NAME" \
        expect_output "$FILE_NAME" ls -A "$target"
    check 'lists "." and ".." as ordinary entries, which the kernel does not synthesise' \
        expect_output ".
..
$FILE_NAME" ls -a "$target"

    printf '\n%s\n' 'getattr'
    check 'reports the root as a read-only directory' \
        expect_output 'dr-xr-xr-x' stat -c '%A' "$target"
    check 'reports the file as a read-only regular file' \
        expect_output '-r--r--r--' stat -c '%A' "$file"
    check "reports a size of $EXPECTED_SIZE bytes" \
        expect_output "$EXPECTED_SIZE" stat -c '%s' "$file"
    check 'reports st_blocks in 512-byte units rather than filesystem blocks' \
        expect_output '1' stat -c '%b' "$file"

    printf '\n%s\n' 'read'
    check 'returns the whole file' \
        expect_output "$EXPECTED_CONTENT" cat "$file"
    check 'honours a non-zero offset' \
        expect_output 'from' dd "if=$file" bs=1 skip=6 count=4 status=none
    check 'signals end of file with a short read rather than an error' \
        expect_output 'DeFUSE!' tail -c 8 "$file"
    check 'serves a second open of the same file' \
        expect_output "$EXPECTED_CONTENT" cat "$file"
    check 'serves eight concurrent readers, all agreeing' \
        concurrent_reads_agree "$file"

    printf '\n%s\n' 'statfs'
    check 'reports a 255-byte maximum name length' \
        expect_output '255' stat -f -c '%l' "$target"
    check 'reports a 4 KiB block size' \
        expect_output '4096' stat -f -c '%s' "$target"

    printf '\n%s\n' 'errors'
    check 'a name that is not there fails with ENOENT' \
        expect_failure 'No such file' cat "$target/missing.txt"
    check 'the directory cannot be read as a file' \
        expect_failure 'directory' cat "$target"
    check 'the file is not a symbolic link' \
        expect_failure '' readlink "$file"
    check 'a read-only mount refuses a write' \
        expect_failure 'read-only' bash -c "exec >$(printf %q "$target/new.txt")"
    check 'a read-only mount refuses an unlink' \
        expect_failure 'read-only' rm -f "$file"

    printf '\n%s\n' 'teardown'
    check 'Ctrl+C unmounts and exits cleanly' stop_fs
    check 'nothing is left in the mount table' not_mounted "$target"

    report_acl_matrix "$target" "$file"

    printf '\n'
    if (( checks_failed == 0 )); then
        printf '%s\n' "${C_OK}all $checks_run checks passed${C_OFF}"
        return 0
    fi

    printf '%s\n' "${C_BAD}$checks_failed of $checks_run checks failed${C_OFF}"
    printf '%s\n' 'HelloFs output:'
    sed 's/^/  /' "$log_file"
    return 1
}

# Who may reach the filesystem cannot be checked from here without privileges: an allow_other-backed
# mount — which is what both --allow-other and --allow-root become on the kernel side — needs
# `user_allow_other` in /etc/fuse.conf or root, and checking that a foreign caller is refused means
# becoming one. Report what is missing and hand over the commands rather than pretending.
report_acl_matrix() {
    local target="$1" file="$2" missing=()

    grep -qE '^[[:space:]]*user_allow_other' /etc/fuse.conf 2>/dev/null ||
        missing+=('user_allow_other is not enabled in /etc/fuse.conf')
    sudo -n true 2>/dev/null || missing+=('sudo needs a password')

    printf '\n%s\n' 'who may reach it'

    if (( ${#missing[@]} == 0 )); then
        note 'root and user_allow_other are both available, so the matrix below will run:'
    else
        note 'not checked here — '"${missing[0]}"
        (( ${#missing[@]} > 1 )) && note "                   ${missing[1]}"
    fi

    note ''
    note "  ${0##*/} run $(printf %q "$target") --allow-root   # then, from another shell:"
    note "  sudo cat $(printf %q "$file")             # expect: $EXPECTED_CONTENT"
    note "  sudo -u nobody cat $(printf %q "$file")   # expect: Permission denied, promptly"
    note ''
    note '  With --allow-other both succeed; with no flag the kernel refuses the foreign'
    note '  caller before DeFUSE sees it, so that leg proves nothing about the ACL.'
}

# ---------------------------------------------------------------- entry point

command=test

case "${1-}" in
    test|run|clean) command="$1"; shift ;;
    -h|--help)      usage; exit 0 ;;
esac

# A leading non-flag argument is the mount point; anything else belongs to HelloFs.
if [[ $# -gt 0 && "$1" != -* ]]; then
    target="$1"
    shift
else
    target="$DEFAULT_MOUNT_DIR"
fi

# Canonicalised without requiring existence: the mount table lists absolute paths, so a relative
# one would mount in one place and be looked for in another.
target="$(realpath -m -- "$target")"

case "$command" in
    run)   cmd_run   "$target" "$@" ;;
    clean) cmd_clean "$target" ;;
    test)  cmd_test  "$target" "$@" ;;
esac
