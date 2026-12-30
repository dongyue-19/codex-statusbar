#!/usr/bin/env python3
"""Exercise the shipped --probe against an isolated Desktop profile (Windows)."""
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
from tempfile import TemporaryDirectory
from uuid import UUID


def check(exe, home):
    sessions = home / "sessions"
    sessions.mkdir()
    state = home / "state_5.sqlite"
    settings = home / ".codex-global-state.sqlite"
    env = dict(os.environ, CODEX_HOME=str(home))

    def probe(*args):
        result = home / "snapshot.json"
        subprocess.run([exe, "--probe", result, *args], env=env, check=True, timeout=15)
        return json.loads(result.read_text(encoding="utf-8-sig"))

    ids = [str(UUID(int=n)) for n in range(1, 6)]
    viewed, busy, child, cli, archived = ids
    with sqlite3.connect(state) as db:
        db.execute("CREATE TABLE threads (id, title, rollout_path, tokens_used, recency_at_ms, archived)")
        for rank, tid in enumerate(ids, 1):
            path = sessions / f"rollout-{tid}.jsonl"
            meta = {"id": tid, "originator": "Codex Desktop", "source": "vscode"}
            if tid == child:
                # A spawned worker can share Desktop's originator.
                meta["source"] = {"subagent": {"thread_spawn": {"parent_thread_id": busy}}}
            if tid == cli:
                meta["originator"] = "codex_cli_rs"
            record = {"type": "session_meta", "payload": meta}
            path.write_text(json.dumps(record) + "\n", encoding="utf-8")
            db.execute("INSERT INTO threads VALUES (?, '', ?, ?, ?, ?)",
                       (tid, str(path), rank * 100, rank, int(tid == archived)))
    db.close()

    failures = []

    def expect(label, wanted, source, *args):
        row = probe(*args)
        actual = (row["ThreadId"], row["Source"], row["TotalTokens"])
        expected = (wanted, source, (ids.index(wanted) + 1) * 100)
        print(label, "OK" if actual == expected else f"FAIL {actual} != {expected}")
        if actual != expected:
            failures.append(label)

    expect("recency skips CLI and child", busy, "sqlite-fallback")
    with sqlite3.connect(state) as db:
        db.execute("UPDATE threads SET archived=1 WHERE id=?", (cli,))
    db.close()
    expect("child cannot steal focus", busy, "sqlite-fallback")

    def route(value):
        with sqlite3.connect(settings) as db:
            db.execute("CREATE TABLE IF NOT EXISTS settings (key, value)")
            db.execute("DELETE FROM settings")
            db.execute("INSERT INTO settings VALUES ('desktop-last-route-v1', ?)", (value,))
        db.close()

    route(json.dumps({"route": "/local/" + viewed}))
    expect("visible root before recency", viewed, "desktop-route")
    expect("explicit IPC before last route", busy, "ipc", busy)
    route(json.dumps({"route": "/local/" + child}))
    expect("invalid child route", busy, "sqlite-fallback")
    route(json.dumps({"route": "/local/" + archived}))
    expect("archived route", busy, "sqlite-fallback")
    route("{")
    expect("unreadable route", busy, "sqlite-fallback")
    route(json.dumps({"route": "/local/" + viewed}))
    with sqlite3.connect(settings) as db:
        db.execute("INSERT INTO settings VALUES ('desktop-last-route-v1', ?)",
                   (json.dumps({"route": "/local/" + busy}),))
    db.close()
    expect("ambiguous profiles", busy, "sqlite-fallback")
    expect("an IPC child cannot supply just its database counters", busy, "sqlite-fallback", child)
    # A newer Work desktop root remains eligible, even if a worker shares its originator.
    for tid in (busy, child):
        path = sessions / f"rollout-{tid}.jsonl"
        meta = {"id": tid, "source": "vscode", "originator": "codex_work_desktop"}
        if tid == child:
            meta["thread_source"] = "subagent"
        record = {"type": "session_meta", "payload": meta}
        path.write_text(json.dumps(record) + "\n", encoding="utf-8")
    expect("Work desktop root", busy, "sqlite-fallback")
    # A known Desktop root may have counters before the rollout is available.
    for tid in (viewed, child):
        (sessions / f"rollout-{tid}.jsonl").unlink()
    with sqlite3.connect(state) as db:
        for column in ("source", "originator", "thread_source", "agent_path", "agent_role"):
            db.execute(f"ALTER TABLE threads ADD COLUMN {column}")
        db.execute("UPDATE threads SET rollout_path=NULL, source='vscode', originator='Codex Desktop', "
                   "thread_source='user' WHERE id=?", (viewed,))
        db.execute("UPDATE threads SET rollout_path=NULL, originator='Codex Desktop', "
                   "thread_source='subagent' WHERE id=?", (child,))
    db.close()
    route(json.dumps({"route": "/local/" + viewed}))
    expect("DB-only root keeps its baseline", viewed, "desktop-route")
    route(json.dumps({"route": "/local/" + child}))
    expect("DB-only child cannot steal focus", busy, "sqlite-fallback")
    if failures:
        raise SystemExit(f"Failed: {failures}")


if __name__ == "__main__":
    with TemporaryDirectory() as directory:
        check(Path(sys.argv[1]).resolve(), Path(directory))
