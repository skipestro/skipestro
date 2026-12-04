"""Entry point: reads a start request from stdin, runs the session, writes events to stdout.

stdout carries only protocol lines; diagnostics go to stderr.
"""

from __future__ import annotations

import asyncio
import json
import sys
import threading
from typing import Any

from .protocol import Event, ProtocolError, StartRequest
from .runner import run_session


def _emit(event: Event) -> None:
    sys.stdout.write(json.dumps(event, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def _watch_for_cancel(loop: asyncio.AbstractEventLoop, task: asyncio.Task[Any]) -> None:
    """Cancels the session on a 'cancel' line or when the worker closes stdin."""
    for line in sys.stdin:
        try:
            if json.loads(line).get("type") == "cancel":
                break
        except (json.JSONDecodeError, AttributeError):
            print(f"ignoring malformed line: {line!r}", file=sys.stderr)
    loop.call_soon_threadsafe(task.cancel)


async def _main() -> int:
    first = sys.stdin.readline()
    try:
        request = StartRequest.parse(json.loads(first))
    except (json.JSONDecodeError, ProtocolError) as exc:
        _emit({"type": "error", "message": f"bad start request: {exc}"})
        return 2

    task = asyncio.create_task(run_session(request, _emit))
    threading.Thread(
        target=_watch_for_cancel,
        args=(asyncio.get_running_loop(), task),
        daemon=True,
    ).start()

    try:
        await task
    except asyncio.CancelledError:
        _emit({"type": "cancelled"})
    return 0


def main() -> None:
    sys.stdin.reconfigure(encoding="utf-8")  # type: ignore[union-attr]
    sys.stdout.reconfigure(encoding="utf-8")  # type: ignore[union-attr]
    sys.exit(asyncio.run(_main()))


if __name__ == "__main__":
    main()
