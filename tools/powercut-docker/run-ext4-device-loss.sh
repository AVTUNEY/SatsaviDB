#!/usr/bin/env bash
set -euo pipefail

mode="${1:-wal}"
iterations="${2:-5}"
seed="${3:-913733}"
filesystem="${4:-ext4}"
preserve_passing_images="${5:-0}"

case "$mode" in
    delete|truncate|wal) ;;
    *) echo "Journal mode must be delete, truncate, or wal." >&2; exit 2 ;;
esac
case "$filesystem" in
    ext4|xfs) ;;
    *) echo "Filesystem must be ext4 or xfs." >&2; exit 2 ;;
esac
if ! [[ "$iterations" =~ ^[1-9][0-9]*$ ]]; then
    echo "Iterations must be a positive integer." >&2
    exit 2
fi
if [[ "$preserve_passing_images" != 0 && "$preserve_passing_images" != 1 ]]; then
    echo "Preserve-passing-images must be 0 or 1." >&2
    exit 2
fi
if [[ ! -d /evidence ]]; then
    echo "Mount an external evidence directory at /evidence." >&2
    exit 2
fi
if [[ ! -e /dev/loop-control || ! -e /dev/mapper/control ]]; then
    echo "The container needs --privileged with loop and device-mapper support." >&2
    exit 2
fi

probe=/opt/satsavi-probe/SatsaviDB.MultiProcessProbe.dll
mountpoint=/mnt/satsavi-powercut
mkdir -p "$mountpoint"

loop_device=""
mapping=""
writer_pid=""

cleanup() {
    set +e
    if [[ -n "$writer_pid" ]]; then kill -KILL "$writer_pid" 2>/dev/null; fi
    umount -l "$mountpoint" 2>/dev/null
    if [[ -n "$mapping" ]]; then dmsetup remove --force "$mapping" 2>/dev/null; fi
    if [[ -n "$loop_device" ]]; then losetup -d "$loop_device" 2>/dev/null; fi
}
trap cleanup EXIT

run_id="$(date -u +%Y%m%dT%H%M%SZ)-${filesystem}-${mode}-${seed}"
run_dir="/evidence/$run_id"
mkdir -p "$run_dir"

{
    echo "utc_started=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "journal_mode=$mode"
    echo "iterations=$iterations"
    echo "seed=$seed"
    echo "kernel=$(uname -srmo)"
    echo "filesystem=$filesystem"
    echo "cut=device-mapper-error-target"
    echo "engine_commit=${SATSAVI_ENGINE_COMMIT:-unknown}"
    echo "probe_sha256=$(sha256sum "$probe" | awk '{print $1}')"
} > "$run_dir/metadata.txt"
sync -f "$run_dir/metadata.txt"

for ((iteration = 0; iteration < iterations; iteration++)); do
    case_dir="$run_dir/case-$(printf '%04d' "$iteration")"
    mkdir -p "$case_dir"
    image="$case_dir/device.img"
    ledger="$case_dir/acknowledged.log"
    stdout_log="$case_dir/workload.stdout.log"
    stderr_log="$case_dir/workload.stderr.log"
    fifo="$case_dir/workload.fifo"
    database="$mountpoint/powercut.satsavi"
    mapping="satsavi-${filesystem}-${mode}-${seed}-${iteration}"

    if [[ "$filesystem" == xfs ]]; then image_size=512M; else image_size=256M; fi
    truncate -s "$image_size" "$image"
    loop_device="$(losetup --find --show "$image")"
    sectors="$(blockdev --getsz "$loop_device")"
    dmsetup create "$mapping" --table "0 $sectors linear $loop_device 0"
    dmsetup mknodes "$mapping"
    if [[ "$filesystem" == xfs ]]; then
        mkfs.xfs -q -f "/dev/mapper/$mapping"
        mount -t xfs "/dev/mapper/$mapping" "$mountpoint"
    else
        mkfs.ext4 -q -F "/dev/mapper/$mapping"
        mount -t ext4 -o data=ordered,barrier=1 "/dev/mapper/$mapping" "$mountpoint"
    fi

    mkfifo "$fifo"
    exec 3<>"$fifo"
    dotnet "$probe" powercut-workload "$database" "$mode" "$((seed + iteration))" \
        >"$fifo" 2>"$stderr_log" &
    writer_pid=$!

    acknowledged=0
    target_acknowledgements=$(( 1 + (seed + iteration * 37) % 60 ))
    while IFS= read -r line <&3; do
        printf '%s\n' "$line" >> "$stdout_log"
        if [[ "$line" == ACK\|* ]]; then
            printf '%s\n' "$line" >> "$ledger"
            acknowledged=$(( acknowledged + 1 ))
            if [[ "$acknowledged" -ge "$target_acknowledgements" ]]; then
                break
            fi
        fi
        if ! kill -0 "$writer_pid" 2>/dev/null; then break; fi
    done
    if [[ "$acknowledged" -lt "$target_acknowledgements" ]]; then
        wait "$writer_pid" || true
        echo "Writer exited before acknowledgement $target_acknowledgements; see $stderr_log" >&2
        exit 1
    fi

    # Seeded sub-commit delay lets later writes enter different VFS/filesystem
    # boundaries. The ledger lives outside the device that is cut.
    delay_ms=$(( (seed + iteration * 17) % 12 ))
    sleep "0.$(printf '%03d' "$delay_ms")"

    # Suspend without flushing, replace the live block device with an error
    # target, then resume so queued/uncommitted I/O fails as if the device
    # disappeared. No filesystem sync or clean unmount occurs before the cut.
    dmsetup suspend --noflush "$mapping"
    dmsetup load "$mapping" --table "0 $sectors error"
    dmsetup resume "$mapping"
    kill -KILL "$writer_pid" 2>/dev/null || true
    wait "$writer_pid" 2>/dev/null || true
    writer_pid=""
    exec 3>&-
    rm -f "$fifo"
    umount -l "$mountpoint"
    dmsetup remove --force "$mapping"
    mapping=""
    losetup -d "$loop_device"
    loop_device=""
    echo 3 > /proc/sys/vm/drop_caches 2>/dev/null || true

    # Reattach the same bytes as a newly discovered device. ext4 is repaired
    # by e2fsck; XFS replays its log during the recovery mount and is checked
    # with xfs_repair after the verifier cleanly unmounts it.
    loop_device="$(losetup --find --show "$image")"
    sectors="$(blockdev --getsz "$loop_device")"
    mapping="satsavi-${filesystem}-${mode}-${seed}-${iteration}"
    dmsetup create "$mapping" --table "0 $sectors linear $loop_device 0"
    dmsetup mknodes "$mapping"
    fsck_result=0
    if [[ "$filesystem" == ext4 ]]; then
        set +e
        e2fsck -pf "/dev/mapper/$mapping" >"$case_dir/filesystem-check.log" 2>&1
        fsck_result=$?
        set -e
        if [[ "$fsck_result" -gt 1 ]]; then
            echo "Filesystem recovery failed with e2fsck exit $fsck_result." >&2
            exit "$fsck_result"
        fi
        mount -t ext4 -o data=ordered,barrier=1 "/dev/mapper/$mapping" "$mountpoint"
    else
        mount -t xfs "/dev/mapper/$mapping" "$mountpoint"
    fi
    dotnet "$probe" powercut-verify "$database" "$ledger" \
        >"$case_dir/verify.log" 2>&1
    sync -f "$case_dir/verify.log"
    umount "$mountpoint"
    if [[ "$filesystem" == xfs ]]; then
        set +e
        xfs_repair -n "/dev/mapper/$mapping" >"$case_dir/filesystem-check.log" 2>&1
        fsck_result=$?
        set -e
        if [[ "$fsck_result" -ne 0 ]]; then
            echo "Filesystem validation failed with xfs_repair exit $fsck_result." >&2
            exit "$fsck_result"
        fi
    fi
    dmsetup remove "$mapping"
    mapping=""
    losetup -d "$loop_device"
    loop_device=""

    echo "PASS iteration=$iteration acknowledged=$acknowledged delay_ms=$delay_ms fsck_exit=$fsck_result" \
        | tee "$case_dir/result.txt"
    sync -f "$case_dir/result.txt"
    if [[ "$preserve_passing_images" == 0 ]]; then
        rm -f "$image"
    fi
done

echo "Docker $filesystem device-loss campaign passed $iterations iterations in $mode mode."
echo "Evidence: $run_dir"
echo "This is block-device-loss simulation, not physical hardware power-loss evidence."
