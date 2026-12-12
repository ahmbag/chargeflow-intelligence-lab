"""SQLite checkpoint, idempotent evidence barrier and exact process recovery."""
from __future__ import annotations

from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import sys

from .model import ReliabilityModel, canonical, digest


class Runtime:
    def __init__(self, path, topology, settings, mode, sequences=True, fault=None):
        self.model = ReliabilityModel(topology, settings, mode, sequences)
        self.fault = fault
        self.binding = digest([topology, settings, mode, sequences])
        self.db = sqlite3.connect(path)
        self.db.executescript("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS observations(sequence INTEGER PRIMARY KEY, hash TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS checkpoint(
                id INTEGER PRIMARY KEY CHECK(id=1), binding TEXT NOT NULL, watermark INTEGER NOT NULL,
                last_available INTEGER NOT NULL, prefix TEXT NOT NULL, state TEXT NOT NULL,
                last_frame TEXT, frame_at INTEGER
            );
        """)
        previous = self.db.execute("SELECT binding,watermark,last_available,prefix,state,last_frame,frame_at FROM checkpoint WHERE id=1").fetchone()
        if previous:
            binding, self.watermark, self.last_available, self.prefix, state, self.last_frame, self.frame_at = previous
            if binding != self.binding:
                self.db.close()
                raise ValueError("Reliability checkpoint configuration differs")
            self.state = json.loads(state)
        else:
            self.watermark, self.last_available, self.prefix = 0, 0, "0" * 64
            self.state = self.model.empty()
            self.last_frame, self.frame_at = None, None
            with self.db:
                self.db.execute("INSERT INTO checkpoint VALUES(1,?,?,?,?,?,?,?)",
                                (self.binding, 0, 0, self.prefix, canonical(self.state), None, None))

    def frame(self, at, records):
        if type(at) is not int or at < 0 or self.frame_at is not None and at < self.frame_at:
            raise ValueError("Reliability query predates committed model progress")
        if len(records) > 512:
            raise ValueError("Reliability request exceeds bounded batch")
        new = [r for r in records if r["sequence"] > self.watermark]
        for r in records:
            if r["availableAtMs"] > at:
                raise ValueError("Evidence is not available at this query")
            if r["sequence"] <= self.watermark:
                committed = self.db.execute("SELECT hash FROM observations WHERE sequence=?", (r["sequence"],)).fetchone()
                if committed is None or committed[0] != digest(r):
                    raise ValueError("Conflicting observation retransmission")
        if not new and self.frame_at == at:
            return json.loads(self.last_frame)
        state = deepcopy(self.state)
        wm, last, prefix = self.watermark, self.last_available, self.prefix
        with self.db:
            for record in new:
                if record["sequence"] != wm + 1 or self.frame_at is not None and record["availableAtMs"] < self.frame_at:
                    raise ValueError("Observation gap or retroactive delivery")
                self.model.add(state, record, last)
                wm, last = record["sequence"], record["availableAtMs"]
                h = digest(record)
                prefix = hashlib.sha256((prefix + h).encode("ascii")).hexdigest()
                self.db.execute("INSERT INTO observations VALUES(?,?)", (wm, h))
            frame = self.model.frame(state, at, wm)
            saved = canonical(frame)
            # Observation identity, model state and the reply share this
            # transaction. A lost reply can be recovered without a second update.
            self.db.execute("UPDATE checkpoint SET watermark=?,last_available=?,prefix=?,state=?,last_frame=?,frame_at=? WHERE id=1",
                            (wm, last, prefix, canonical(state), saved, at))
            if self.fault == "before-commit" and new:
                os._exit(73)
        if self.fault == "after-commit" and new:
            os._exit(74)
        self.state, self.watermark, self.last_available, self.prefix = state, wm, last, prefix
        self.last_frame, self.frame_at = saved, at
        return frame

    def close(self):
        self.db.close()


def main(argv=None):
    import argparse
    parser = argparse.ArgumentParser()
    parser.add_argument("--db", type=Path, required=True)
    parser.add_argument("--test-crash", choices=["before-commit", "after-commit"])
    args = parser.parse_args(argv)
    runtime = None
    try:
        for line in sys.stdin:
            try:
                if len(line) > 4_000_000:
                    raise ValueError("Protocol record too large")
                r = json.loads(line)
                if r["operation"] == "initialize" and runtime is None:
                    runtime = Runtime(args.db, r["topology"], r["settings"], r["mode"], r["sequences"], args.test_crash)
                    result = {"watermark": runtime.watermark, "binding": runtime.binding}
                elif r["operation"] == "frame" and runtime is not None:
                    result = runtime.frame(r["at"], r["records"])
                else:
                    raise ValueError("Unsupported reliability operation")
                print(canonical(dict(ok=True, result=result)), flush=True)
            except Exception as error:
                print(canonical(dict(ok=False, error=f"{type(error).__name__}: {error}")), flush=True)
                return 1
    finally:
        if runtime is not None:
            runtime.close()
    return 0
