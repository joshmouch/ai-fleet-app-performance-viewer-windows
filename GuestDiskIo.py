"""I/O samples of a guest's disks from one long-lived bpftrace. `root` samples an ext4/Btrfs guest root, a number samples
that Hyper-V SCSI slot, and `loop` streams one JSON line per interval for as long as the caller reads them: `loop root` for
the guest root, bare `loop` for every Hyper-V SCSI disk of the guest.

The filesystem probes attach once per process. Every SECONDS the program prints its maps, clears them and prints a tick,
so a sample costs no attach and no detach. Starting a fresh bpftrace for every 6 s sample attached and detached a kretfunc
trampoline on ext4_file_{read,write}_iter about 600 times an hour, and on 2026-12-01 04:22Z kube-control-1 failed one
detach (-ENOMEM in bpf_tracing_link_release), oopsed on the next ext4 read through that trampoline and reset
(panic_on_oops=1)."""

import collections
import ctypes
import hashlib
import queue
import signal
import struct
import threading
import uuid
from dataclasses import dataclass
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
from pathlib import Path

SECONDS = 6
# bpftrace compiles and attaches before its BEGIN tick; an interval tick is due every SECONDS.
ATTACH_SECONDS = 30
TICK_GRACE_SECONDS = 10
# A loop looks for added, removed or remounted disks this often; only a changed set of traced filesystems reattaches.
RESCAN_SECONDS = 60
# A tracer that cannot attach or stops is retried after this long, doubling to the cap: a failing attach never becomes a
# per-sample attach.
RETRY_SECONDS = 30
RETRY_LIMIT_SECONDS = 600
MAP_LIMIT = 8192
DEPTH = 24
MASK = (1 << 64) - 1
BPFTRACE_VERSION = "0.27.0"
BPFTRACE_ASSETS = {
    "x86_64": (195597080, "16194f713ba1fbff2dd76b7abffad4cd61f91e5663b116a5b03c907ae3e20cd8"),
    "aarch64": (196080712, "13879e0b6c6b3fa6384ad24859157b6ce352aac9d84f55eabadc68c2c6084274"),
}


def fail(message):
    print("Guest disk I/O: " + message, file=sys.stderr)
    sys.exit(1)


class DiskError(Exception):
    """One disk cannot be sampled. A single sample fails with it; a loop reports it for that disk and keeps the others."""


def read_json(args):
    return json.loads(subprocess.check_output(args, text=True, timeout=4))


@dataclass(frozen=True)
class BtrfsRoot:
    filesystem: uuid.UUID
    tree: int
    inode: int


def select_guest_root():
    mount, = read_json(["findmnt", "-J", "-l", "-M", "/", "-o", "SOURCE,FSTYPE,FSROOT,MAJ:MIN,UUID"])["filesystems"]
    if mount["fstype"] == "btrfs":
        import fcntl
        if not mount.get("uuid"):
            raise DiskError("Could not identify the Btrfs filesystem UUID for the guest root.")
        # BTRFS_IOC_INO_LOOKUP with treeid zero and FIRST_FREE_OBJECTID
        # returns the containing subvolume, including for a bind-mounted directory.
        args = bytearray(4096)
        struct.pack_into("=QQ", args, 0, 0, 256)
        fd = os.open("/", os.O_RDONLY | os.O_DIRECTORY)
        try:
            fcntl.ioctl(fd, 0xD0009412, args, True)
            root = BtrfsRoot(uuid.UUID(mount["uuid"]), struct.unpack_from("=Q", args)[0], os.fstat(fd).st_ino)
        finally:
            os.close(fd)
        return mount["source"], {root.tree: "/"}, root
    if mount["fstype"] != "ext4" or mount["fsroot"] != "/" or not mount["source"].startswith("/dev/"):
        fail("Guest root sampling requires ext4 or a Btrfs root subvolume.")
    major, minor = map(int, mount["maj:min"].split(":"))
    return mount["source"], {(major << 20) | minor: "/"}, None


def guest_bpftrace():
    # Older distro packages cannot read the BTF emitted by current WSL kernels.
    # Keep the pinned upstream tool in the root user's cache, outside the package database.
    arch = platform.machine()
    if arch not in BPFTRACE_ASSETS:
        fail(f"Automatic bpftrace setup is unavailable on {arch}.")
    size, expected_digest = BPFTRACE_ASSETS[arch]
    cache = Path.home() / ".cache" / "ai-fleet-performance-viewer"
    cache.mkdir(mode=0o700, parents=True, exist_ok=True)
    installation = cache / f"bpftrace-{BPFTRACE_VERSION}-{arch}"
    executable = installation / "AppRun"
    if os.access(executable, os.X_OK):
        return str(executable)

    url = f"https://github.com/bpftrace/bpftrace/releases/download/v{BPFTRACE_VERSION}/bpftrace-{arch}"
    try:
        with tempfile.TemporaryDirectory(dir=cache, prefix="download-") as staging:
            bundle = Path(staging) / "bpftrace"
            digest = hashlib.sha256()
            downloaded = 0
            with bundle.open("wb") as output, urllib.request.urlopen(url, timeout=15) as response:
                while block := response.read(1024 * 1024):
                    downloaded += len(block)
                    if downloaded > size:
                        fail("The bpftrace download exceeded its expected size.")
                    output.write(block)
                    digest.update(block)
            if downloaded != size or digest.hexdigest() != expected_digest:
                fail("The bpftrace download failed its SHA-256 check.")
            # Run the extracted AppImage on WSL, where FUSE mounting can be unavailable.
            bundle.chmod(0o700)
            subprocess.run([bundle, "--appimage-extract"], cwd=staging, check=True, timeout=40,
                           stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
            image = Path(staging) / "squashfs-root"
            if not os.access(image / "AppRun", os.X_OK):
                fail("The extracted bpftrace package has no executable entry point.")
            try:
                image.rename(installation)
            except OSError:
                if not os.access(executable, os.X_OK):
                    raise
    except (OSError, subprocess.SubprocessError) as error:
        fail(f"Could not set up guest bpftrace: {error}")
    return str(executable)


def scsi_disks(location=None):
    """The guest's Hyper-V SCSI disks, or only the one in slot `location`: ({slot: (device path, {dev: mount target})},
    {slot: why that disk cannot be traced})."""
    devices = read_json(["lsblk", "--tree", "-J", "-o", "PATH,HCTL,MAJ:MIN,TYPE,FSTYPE"])["blockdevices"]
    found = collections.defaultdict(list)
    for disk in devices:
        address = (disk.get("hctl") or "").split(":")
        if disk["type"] != "disk" or len(address) != 4 or address[1:3] != ["0", "0"]:
            continue
        if location is not None and address[3] != str(location):
            continue
        driver = Path(f"/sys/class/scsi_host/host{address[0]}/proc_name")
        if driver.read_text().strip() == "storvsc_host":
            found[address[3]].append(disk)
    if location is not None and str(location) not in found:
        found[str(location)] = []
    filesystem_mounts = read_json(["findmnt", "-J", "-l", "-o", "MAJ:MIN,TARGET,FSROOT"])["filesystems"]
    disks, errors = {}, {}
    for slot, matches in found.items():
        if len(matches) != 1:
            errors[slot] = f"Could not uniquely identify Hyper-V SCSI slot {slot} in Linux."
            continue
        disk = matches[0]
        roots = {}
        for device in [disk] + [d for d in disk.get("children", []) if d["type"] == "part"]:
            if device.get("fstype") != "ext4":
                continue
            number = device["maj:min"]
            major, minor = map(int, number.split(":"))
            # Linux dev_t in the kernel is not the userspace stat(2) encoding.
            dev = (major << 20) | minor
            targets = [m["target"] for m in filesystem_mounts if m["maj:min"] == number and m["fsroot"] == "/"]
            roots[dev] = min(targets, key=lambda path: (len(path), path)) if targets else None
        if roots:
            disks[slot] = disk["path"], roots
        else:
            errors[slot] = f"No ext4 filesystem found on {disk['path']}."
    return disks, errors


def bpf_program(devices, btrfs=None):
    condition = " || ".join(f"$dev == {dev}" for dev in devices)
    scope = "$dev = $file->f_inode->i_sb->s_dev;"
    filesystem = "ext4"
    if btrfs:
        filesystem = "btrfs"
        scope = ("$inode = (struct btrfs_inode *)((uint64)$file->f_inode - offsetof(struct btrfs_inode, vfs_inode)); "
                 "$dev = $inode->root->root_key.objectid;")
        same_filesystem = " && ".join(f"(uint8)$file->f_inode->i_sb->s_uuid.b[{i}] == {b}"
                                      for i, b in enumerate(btrfs.filesystem.bytes))
        condition = f"pid(curr_ns) > 0 && $dev == {btrfs.tree} && {same_filesystem}"
    probe = r"""
kretfunc:FILESYSTEM_file_DIRECTION_iter
/retval > 0/
{
    $file = args.iocb->ki_filp;
    SCOPE
    if (CONDITION) {
        $d = $file->f_path.dentry;
        $ino = $file->f_inode->i_ino;
        $leaf = (uint64)$d;
        @total_DIRECTION[$dev] = stats(retval);
        @process_DIRECTION[pid, $dev] = stats(retval);
        @comm[pid] = ((struct task_struct *)curtask)->group_leader->comm;

        $tracked = @tracked_DIRECTION[pid, $leaf, $ino, $dev];
        if (!$tracked) {
            @tracked_DIRECTION[pid, $leaf, $ino, $dev] = 1;
            $tracked = @tracked_DIRECTION[pid, $leaf, $ino, $dev];
            if ($tracked) {
                @leaf_DIRECTION[pid, $leaf, $ino, $dev] = str($d->d_name.name);
            }
        }
        if ($tracked) {
            @DIRECTION[pid, $leaf, $ino, $dev] = stats(retval);
        } else {
            printf("io|DIRECTION|%d|%llu|%llu|%llu|%llu|%s", pid, $leaf, $ino, (uint64)$dev, (uint64)retval, str($d->d_name.name));
        }

        $i = 0;
        while ((uint64)$d != 0 && $i < DEPTH_LIMIT) {
            $key = (uint64)$d;
            $slot = (($key >> 6) ^ $ino) % CACHE_SLOTS;
            $seen = @seen[$slot];
            if ($seen.0 == $key && $seen.1 == $ino) { break; }
            $up = $d->d_parent;
            $up_ino = $up->d_inode->i_ino;
            printf("name|%llu|%llu|%llu|%llu|%s", $key, $ino, (uint64)$up, $up_ino, str($d->d_name.name));
            @seen[$slot] = ($key, $ino);
            if ($up == $d) { break; }
            $ino = $up_ino;
            $d = $up;
            $i++;
        }
    }
}
"""
    directions = ("read", "write")
    probes = "".join(probe.replace("DIRECTION", direction).replace("CONDITION", condition)
                     .replace("FILESYSTEM", filesystem).replace("SCOPE", scope)
                     .replace("DEPTH_LIMIT", str(DEPTH)).replace("CACHE_SLOTS", str(MAP_LIMIT))
                     for direction in directions)
    # The probes keep counting while userspace prints and clears, each map at its own moment. Printing the per-file maps,
    # then the per-process, then the per-disk ones, and clearing in the reverse order, keeps every interval's per-disk
    # count a superset of its per-process count and that a superset of its per-file count, so reconciliation adds the
    # in-between events as "(path unavailable)" instead of going negative. Bytes and operations of one key share a
    # stats() value, so a file's byte and operation counts come from one read.
    files = [name for direction in directions for name in (direction, f"leaf_{direction}")]
    processes = [f"process_{direction}" for direction in directions]
    disks = [f"total_{direction}" for direction in directions]
    printed = files + processes + disks + ["comm"]
    cleared = ["comm"] + disks + processes + files + [f"tracked_{direction}" for direction in directions] + ["seen"]
    actions = " ".join([f"print(@{name});" for name in printed] + [f"clear(@{name});" for name in cleared])
    return (probes + 'BEGIN { printf("tick|"); }\n'
            + f'interval:s:{SECONDS} {{ {actions} printf("tick|"); }}\n')


class Tracer:
    """One bpftrace over the traced filesystems, read one interval at a time until stopped."""

    def __init__(self, tracer, roots, name_capacity, root_mode, btrfs):
        options = dict(os.environ, BPFTRACE_MAX_STRLEN=str(name_capacity), BPFTRACE_MAX_MAP_KEYS=str(MAP_LIMIT),
                       BPFTRACE_PERF_RB_PAGES="128")
        command = [tracer, "--no-warnings"] if root_mode else [tracer]
        self.process = subprocess.Popen(command + ["-q", "-f", "json", "-"], stdin=subprocess.PIPE,
                                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8",
                                        errors="replace", env=options, preexec_fn=end_with_parent)
        self.lines = queue.Queue()
        self.errors = collections.deque(maxlen=5)
        self.attached = False
        self.names, self.earlier_names = {}, {}
        threading.Thread(target=self._read, args=(self.process.stdout, self.lines.put), daemon=True).start()
        threading.Thread(target=self._read, args=(self.process.stderr, self.errors.append), daemon=True).start()
        self.process.stdin.write(bpf_program(roots, btrfs))
        self.process.stdin.close()

    @staticmethod
    def _read(stream, deliver):
        for line in stream:
            deliver(line)
        deliver(None)

    def interval(self):
        """The next interval: (maps, path names, overflow records) printed before its tick. The first call returns at the
        BEGIN tick, once the probes are attached, with nothing traced."""
        deadline = time.monotonic() + (TICK_GRACE_SECONDS + SECONDS if self.attached else ATTACH_SECONDS)
        maps = {}
        overflow = {"read": {}, "write": {}}
        while True:
            try:
                line = self.lines.get(timeout=max(0.0, deadline - time.monotonic()))
            except queue.Empty:
                raise DiskError("The guest tracer stopped printing samples.") from None
            if line is None:
                try:
                    self.process.wait(timeout=2)
                except subprocess.TimeoutExpired:
                    pass
                detail = next((line.strip()[:240] for line in self.errors if line and line.strip()), "")
                raise DiskError(("The guest tracer stopped." if self.attached
                                 else "Could not attach the guest filesystem probes.") + (" " + detail if detail else ""))
            try:
                event = json.loads(line)
            except ValueError:
                continue
            if event.get("type") in ("map", "stats"):
                maps.update((key, value) for key, value in event["data"].items() if value)
            elif event.get("type") == "printf":
                kind, _, data = event["data"].partition("|")
                if kind == "tick":
                    self.attached = True
                    # A path event can trail the interval whose counters it names: look names up in this interval and
                    # the one before it.
                    names = {**self.earlier_names, **self.names}
                    self.earlier_names, self.names = self.names, {}
                    return maps, names, overflow
                if kind == "name":
                    pointer, inode, parent, parent_inode, name = data.split("|", 4)
                    self.names[int(pointer) & MASK, int(inode) & MASK] = (
                        int(parent) & MASK, int(parent_inode) & MASK, name)
                elif kind == "io":
                    direction, pid, pointer, inode, dev, size, leaf = data.split("|", 6)
                    key = int(pid), int(pointer) & MASK, int(inode) & MASK, int(dev)
                    stats = overflow[direction].setdefault(key, [0, 0, leaf])
                    stats[0] += int(size)
                    stats[1] += 1

    def stop(self):
        # The one detach of this tracer's probes.
        if self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()


_prctl = ctypes.CDLL(None, use_errno=True).prctl


def end_with_parent():
    """Runs in the bpftrace child before exec: the kernel ends it with SIGTERM if this sampler dies, so no tracer outlives
    the process that reads it."""
    _prctl(1, signal.SIGTERM)  # PR_SET_PDEATHSIG


def report(trace, device, roots, name_capacity, btrfs=None):
    """The sample of one disk (`device`, its ext4 filesystems `roots`) from one interval of a bpftrace over one or more
    disks."""
    maps, nodes, overflow = trace
    processes = maps.get("@comm", {})

    def label(name):
        return name + ("…" if len(name.encode("utf-8")) >= name_capacity - 1 else "")

    def guest_path(pointer, inode, dev, leaf):
        key = pointer & MASK, inode & MASK
        parts = []
        root = roots[dev]
        for _ in range(DEPTH):
            if btrfs and key[1] == btrfs.inode:
                return "/" + "/".join(reversed(parts))
            if btrfs and key[1] == 256:  # Top of this subvolume. A sibling bind root has no guest path here.
                return "(path unavailable)"
            node = nodes.get(key)
            if node is None:
                # The read/write counters can arrive without the dentry name event.
                # Keep the captured filename and mark its folder as unavailable.
                if not parts and leaf:
                    parts.append(label(leaf))
                break
            parent, parent_inode, name = node
            if parent == key[0]:
                if btrfs:
                    return "(path unavailable)"
                return (root or "(filesystem root)").rstrip("/") + "/" + "/".join(reversed(parts))
            if name:
                parts.append(label(name))
            key = parent, parent_inode
        if btrfs:
            return "(path unavailable)"
        return "…/" + "/".join(reversed(parts)) if parts else "(path unavailable)"

    rows = {}
    overlapped = False
    for direction, count, size in (("read", "Reads", "ReadBytes"), ("write", "Writes", "WriteBytes")):
        accounted = {}

        def add(pid, dev, path, byte_count, op_count):
            row = rows.setdefault((pid, path), {
                "Pid": pid, "Process": processes.get(str(pid), "Unknown"), "Path": path,
                "ReadBytes": 0, "WriteBytes": 0, "Reads": 0, "Writes": 0,
            })
            row[size] += byte_count
            row[count] += op_count
            totals = accounted.setdefault((pid, dev), [0, 0])
            totals[0] += byte_count
            totals[1] += op_count

        # Only this disk's filesystems: one bpftrace covers several disks.
        leaves = maps.get(f"@leaf_{direction}", {})
        for key, stats in maps.get(f"@{direction}", {}).items():
            pid, pointer, inode, dev = map(int, key.split(","))
            if dev in roots:
                add(pid, dev, guest_path(pointer, inode, dev, leaves.get(key)), stats["total"], stats["count"])
        for (pid, pointer, inode, dev), (byte_count, op_count, leaf) in overflow[direction].items():
            if dev in roots:
                add(pid, dev, guest_path(pointer, inode, dev, leaf), byte_count, op_count)

        # Reconcile detail against independent counters, even if bpftrace could not deliver an overflow record or keep a
        # per-file or per-process key. The probes run while an interval is printed, so an operation that lands between
        # two counters' reads can reach the detail without its counter: that excess is kept, never subtracted, and
        # marks the sample limited.
        for key, stats in maps.get(f"@process_{direction}", {}).items():
            pid, dev = map(int, key.split(","))
            if dev not in roots:
                continue
            used_bytes, used_ops = accounted.get((pid, dev), (0, 0))
            missing_bytes = stats["total"] - used_bytes
            missing_ops = stats["count"] - used_ops
            overlapped |= missing_bytes < 0 or missing_ops < 0
            if missing_bytes > 0 or missing_ops > 0:
                add(pid, dev, "(path unavailable)", max(missing_bytes, 0), max(missing_ops, 0))
        disk_totals = [stats for key, stats in maps.get(f"@total_{direction}", {}).items() if int(key) in roots]
        total = {"total": sum(stats["total"] for stats in disk_totals), "count": sum(stats["count"] for stats in disk_totals)}
        missing_bytes = total["total"] - sum(stats[0] for stats in accounted.values())
        missing_ops = total["count"] - sum(stats[1] for stats in accounted.values())
        overlapped |= missing_bytes < 0 or missing_ops < 0
        if missing_bytes > 0 or missing_ops > 0:
            add(0, None, "(path unavailable)", max(missing_bytes, 0), max(missing_ops, 0))

    limited = overlapped or any(path == "(path unavailable)" or path.startswith("…/") for _, path in rows)
    return {"Device": device, "Seconds": SECONDS, "Rows": list(rows.values()), "Limited": limited}


def block_snapshot(device):
    try:
        fields = (Path("/sys/class/block") / Path(device).name / "stat").read_text().split()
        # The block layer reports sectors in 512-byte units, independent of device sector size.
        return time.monotonic(), int(fields[2]) * 512, int(fields[6]) * 512
    except (OSError, ValueError, IndexError):
        return None


def samples(trace, devices, before, after, name_capacity, btrfs=None):
    """One interval of every disk in `devices` ({slot: (device path, roots)}): ({slot: sample}, {slot: why that disk has
    no sample}). `before` and `after` are the block counters at the interval's two ticks."""
    result, errors = {}, {}
    for slot, (device, disk_roots) in devices.items():
        try:
            disk = report(trace, device, disk_roots, name_capacity, btrfs)
        except DiskError as error:
            errors[slot] = str(error)
            continue
        start, end = before.get(slot), after.get(slot)
        if start and end and end[0] > start[0] and end[1] >= start[1] and end[2] >= start[2]:
            disk.update(DiskSeconds=end[0] - start[0], DiskReadBytes=end[1] - start[1], DiskWriteBytes=end[2] - start[2])
        result[slot] = disk
    return result, errors


def main():
    loop = sys.argv[1] == "loop"
    target = (sys.argv[2] if len(sys.argv) > 2 else None) if loop else sys.argv[1]
    root_mode = target == "root"
    btrfs = None

    def select():
        """({slot: (device path, roots)}, {slot: why it cannot be traced})."""
        nonlocal btrfs
        if root_mode:
            try:
                device, roots, btrfs = select_guest_root()
            except DiskError as error:
                return {}, {"root": str(error)}
            return {"root": (device, roots)}, {}
        return scsi_disks(None if target is None else int(target))

    devices, unavailable = select()
    if not loop and target in unavailable:
        fail(unavailable[target])
    tracer = guest_bpftrace() if root_mode else shutil.which("bpftrace")
    if tracer is None:
        fail("bpftrace is unavailable in this guest.")
    # The newer compiler cannot load this probe with the larger stack buffer.
    name_capacity = 128 if root_mode else 192
    # A Btrfs block device can serve several independent guests.
    snapshot = lambda: {} if btrfs else {slot: block_snapshot(device) for slot, (device, _) in devices.items()}

    def emit(traced, errors):
        # One line per interval: {"Samples": {slot: sample}, "Errors": {slot: reason}}. A disk that cannot be sampled is
        # reported on every line and the others keep sampling. The caller ending the session closes this pipe, and the
        # next write ends the loop (BrokenPipeError), so no tracer outlives its reader by more than one interval.
        line = json.dumps({"End": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "Samples": traced,
                           "Errors": {slot: "Guest disk I/O: " + reason for slot, reason in errors.items()}},
                          separators=(",", ":"))
        sys.stdout.write(line + "\n")
        sys.stdout.flush()

    retry = RETRY_SECONDS
    while True:
        traced_roots = {dev: root for _, disk_roots in devices.values() for dev, root in disk_roots.items()}
        failure = None
        if traced_roots:
            session = Tracer(tracer, traced_roots, name_capacity, root_mode, btrfs)
            try:
                session.interval()
                before = snapshot()
                rescan = time.monotonic() + RESCAN_SECONDS
                while True:
                    trace = session.interval()
                    after = snapshot()
                    traced, errors = samples(trace, devices, before, after, name_capacity, btrfs)
                    if not loop:
                        if target in errors:
                            fail(errors[target])
                        print(json.dumps(traced[target], separators=(",", ":")))
                        return
                    errors.update(unavailable)
                    emit(traced, errors)
                    before, retry = after, RETRY_SECONDS
                    if time.monotonic() >= rescan:
                        rescan = time.monotonic() + RESCAN_SECONDS
                        try:
                            found, unavailable = select()
                        except (OSError, ValueError, KeyError, subprocess.SubprocessError):
                            continue  # keep tracing what is attached; look again next time
                        # Mount targets can change in place; only another set of filesystems needs other probes.
                        same = {dev for _, roots in found.values() for dev in roots} == set(traced_roots)
                        devices = found
                        if not same:
                            break
                        traced_roots = {dev: root for _, roots in devices.values() for dev, root in roots.items()}
            except DiskError as error:
                if not loop:
                    fail(str(error))
                failure = str(error)
            finally:
                session.stop()
            if failure is None:
                continue
        # Nothing to trace, or the tracer failed: report why each interval, and look again (and reattach) only after the
        # retry delay, doubling while it keeps failing.
        errors = dict(unavailable)
        if failure:
            errors.update((slot, failure) for slot in devices)
        resume = time.monotonic() + retry
        while time.monotonic() < resume:
            emit({}, errors)
            time.sleep(SECONDS)
        if failure:
            retry = min(retry * 2, RETRY_LIMIT_SECONDS)
        devices, unavailable = select()


def stop_on_signal(number, _frame):
    # SIGTERM or SIGHUP from the session's end: unwind so the tracer is stopped, not left to its parent-death signal.
    raise SystemExit(128 + number)


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, stop_on_signal)
    signal.signal(signal.SIGHUP, stop_on_signal)
    try:
        main()
    except BrokenPipeError:
        sys.exit(0)
    except subprocess.TimeoutExpired:
        fail("The guest sampler did not finish.")
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as error:
        fail(f"The guest disk or sampler was unavailable ({type(error).__name__}).")
