"""Keep installer packages and local connection configuration out of Git."""

import subprocess
from pathlib import PurePosixPath


paths = subprocess.check_output(["git", "ls-files", "-z"]).split(b"\0")
blocked = []
for raw in filter(None, paths):
    path = PurePosixPath(raw.decode("utf-8", errors="surrogateescape"))
    if path.suffix.lower() in {".apk", ".zip", ".exe", ".msi", ".aab"} or (
        path.name.lower().endswith("connection.json")
    ):
        blocked.append(path.as_posix())

if blocked:
    raise SystemExit("Remove tracked installer packages and connection files:\n" + "\n".join(blocked))
