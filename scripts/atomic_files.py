"""Retry transient Windows sharing failures without deleting the destination."""
from pathlib import Path
import time


def replace_file(source, target):
    retry_sharing_violation(Path(source).replace, Path(target))


def retry_sharing_violation(operation, *args):
    """Retry a filesystem operation that is safe to repeat after a sharing error."""
    for attempt in range(5):
        try:
            return operation(*args)
        except OSError as exc:
            transient = isinstance(exc, PermissionError) or getattr(exc, 'winerror', None) in (5, 32, 33)
            if not transient or attempt == 4:
                raise
            time.sleep(.05 * 2 ** attempt)
