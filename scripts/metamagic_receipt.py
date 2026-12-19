"""One-shot local invocation. A directory is the durable spent-run marker.

The offline evaluator persists no prompts, raw proposals, fixtures or operator credentials.
Only a content-free completed report is published. A spent run never resumes a send.
"""
from contextlib import contextmanager
import json
import os
import stat

from metamagic_evaluation import digest, identity, require


@contextmanager
def _owner(path):
    import fcntl

    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        info = os.fstat(fd)
        require(info.st_uid == os.getuid() and not info.st_mode & 0o077, "privateDirectoryRequired")
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)

        def fence():
            try:
                return os.path.samestat(path.lstat(), info)
            except OSError:
                return False

        yield fd, fence
    finally:
        os.close(fd)


def _recover(fd, pin):
    try:
        file = os.open("result", os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=fd)
    except FileNotFoundError:
        return {"outcome": "reconciliationRequired"}
    with os.fdopen(file, "rb") as stream:
        info = os.fstat(stream.fileno())
        require(stat.S_ISREG(info.st_mode) and info.st_size <= 8_388_608, "invalidReceipt")
        saved = json.load(stream)
    body = saved["report"]
    require(identity(saved["pin"]) and (pin is None or saved["pin"] == pin)
            and saved["checksum"] == digest([saved["pin"], body]), "changedReceipt")
    return body


def inspect_result(path):
    """Operator read only. Independently pin a successful report before handing it off."""
    with _owner(path) as (fd, _):
        return _recover(fd, None)


def execute(path, pin, work):
    """The directory must be new. Commit the claim before any possible provider work."""
    require(identity(pin), "invocation")
    try:
        path.mkdir(mode=0o700)
    except FileExistsError:
        with _owner(path) as (fd, _):
            return _recover(fd, pin)
    parent = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(parent)
    finally:
        os.close(parent)
    with _owner(path) as (fd, fence):
        if not fence():
            raise InterruptedError("lostOwnership")
        report = work(fence)
        if not fence():
            raise InterruptedError("lostOwnership")
        data = json.dumps(dict(pin=pin, report=report, checksum=digest([pin, report])),
                          allow_nan=False, separators=(",", ":")).encode()
        require(len(data) <= 8_388_608, "receiptSize")
        temp = os.open("pending", os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600, dir_fd=fd)
        try:
            with os.fdopen(temp, "wb") as stream:
                stream.write(data)
                stream.flush()
                os.fsync(stream.fileno())
            if not fence():
                raise InterruptedError("lostOwnership")
            os.replace("pending", "result", src_dir_fd=fd, dst_dir_fd=fd)
            os.fsync(fd)
        finally:
            try:
                os.unlink("pending", dir_fd=fd)
            except FileNotFoundError:
                pass
        return report


def erase(path):
    """Erase result and any unpublished draft. Keep the empty directory to prevent reuse."""
    with _owner(path) as (fd, _):
        for name in ("pending", "result"):
            try:
                os.unlink(name, dir_fd=fd)
            except FileNotFoundError:
                pass
        os.fsync(fd)
