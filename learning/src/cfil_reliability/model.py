"""Causal CFIL-08 evidence correlation and bounded operational reliability model."""
from __future__ import annotations

from collections import defaultdict
from dataclasses import dataclass
import hashlib
import json
import math


VERSION = "CFIL08-RELIABILITY-V1"
POSITIVE_STATES = {"SUSPECTED_FAILURE", "LIKELY_UNUSABLE"}
INFRA_FAILURES = {
    "VISIBLE_CONNECTOR_DAMAGE": 1.4,
    "NO_ENERGY_HANDSHAKE": 1.0,
    "SESSION_INTERRUPTED": .8,
}
CONFOUNDERS = {"VEHICLE_DIAGNOSTIC", "PAYMENT_DENIED", "NEGOTIATION_INCOMPATIBLE", "OPERATOR_CLOSED"}
MOVEMENT_EVENTS = {"APPROACHED", "RELEASED", "VISIT_COMPLETED"}
OTHER_EVENTS = {"VISIT_STARTED", "ATTEMPT_STARTED", "NO_ATTEMPT", "TRANSFER_STARTED",
                "TRAILER_UNCOUPLED", "TRAILER_RECOUPLED", "RECOVERY_DEPARTURE"}
FIELDS = {"kind", "observedAtMs", "parkId", "visitId", "vehicleId", "vehicleClass",
          "vehicleProfile", "attemptId", "portId", "bayId", "previousPortId", "result",
          "energyKwh", "paymentRoute", "sourceSequence"}


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False)


def digest(value):
    return hashlib.sha256(canonical(value).encode("utf-8")).hexdigest()


@dataclass(frozen=True)
class Asset:
    park: str
    level: str
    id: str
    ports: tuple[str, ...]


class ReliabilityModel:
    def __init__(self, catalogs, settings, mode="LEARNED", sequences=True):
        if settings["version"] != VERSION or mode not in {"RULE", "LEARNED"}:
            raise ValueError("Unsupported reliability model")
        self.settings = settings
        self.mode = mode
        self.sequences = sequences
        self.ports = {}
        self.assets = []
        for park in sorted(catalogs, key=lambda p: p["parkId"]):
            pid = park["parkId"]
            units, components = defaultdict(list), defaultdict(list)
            for port in sorted(park["ports"], key=lambda p: p["id"]):
                key = (pid, port["id"])
                if key in self.ports:
                    raise ValueError("Duplicate public connector")
                self.ports[key] = port
                self.assets.append(Asset(pid, "CONNECTOR", port["id"], (port["id"],)))
                units[port["unitId"]].append(port["id"])
                for component in port["components"]:
                    components[component].append(port["id"])
            for level, groups in (("UNIT", units), ("COMPONENT", components)):
                self.assets.extend(Asset(pid, level, id_, tuple(ids)) for id_, ids in sorted(groups.items()))
            self.assets.append(Asset(pid, "PARK", pid, tuple(sorted(port["id"] for port in park["ports"]))))

    @staticmethod
    def empty():
        return {"visits": {}, "evidence": {}, "reports": {}, "lifecycle": {}}

    @staticmethod
    def asset_key(park, level, id_):
        return f"{park}/{level}/{id_}"

    def validate(self, row, last_time):
        if set(row) != {"sequence", "availableAtMs", "observation"}:
            raise ValueError("Unrecognized observation envelope")
        o = row["observation"]
        if set(o) - FIELDS or o.get("kind") not in {"REPORT", "FAILED", "ENERGY_CONFIRMED"} | MOVEMENT_EVENTS | OTHER_EVENTS:
            raise ValueError("Unrecognized or privileged observation field")
        if (type(row["sequence"]) is not int or row["sequence"] <= 0 or type(row["availableAtMs"]) is not int or
                type(o.get("observedAtMs")) is not int or not 0 <= o["observedAtMs"] <= row["availableAtMs"] or
                row["availableAtMs"] < last_time):
            raise ValueError("Noncausal input clock")
        park, port = o["parkId"], o.get("portId")
        if (not any(a.id == park and a.level == "PARK" for a in self.assets) or
                port is not None and (park, port) not in self.ports):
            raise ValueError("Unknown observation asset")
        if o["kind"] == "REPORT":
            if port is None or o.get("result") not in {"AVAILABLE", "OUT_OF_SERVICE"} or o.get("vehicleId") is not None:
                raise ValueError("Invalid operator report")
            return
        if not o.get("visitId") or not o.get("vehicleId") or o.get("vehicleClass") not in {"Car", "Truck"}:
            raise ValueError("Vehicle observation without a qualified identity")
        if o.get("previousPortId") is not None and (park, o["previousPortId"]) not in self.ports:
            raise ValueError("Unknown previous connector")
        if port is not None and (not o.get("attemptId") or o.get("bayId") not in self.ports[park, port]["bayIds"]):
            raise ValueError("Connector observation without supported bay/attempt reference")
        if o["kind"] in {"FAILED", "ENERGY_CONFIRMED", "APPROACHED"} and port is None:
            raise ValueError("No identified connector at observation")
        if o["kind"] == "FAILED" and o.get("result") not in INFRA_FAILURES.keys() | CONFOUNDERS:
            raise ValueError("Non-observable or unknown failure code")
        energy = o.get("energyKwh")
        if energy is not None and (not isinstance(energy, (int, float)) or not math.isfinite(energy) or energy < 0):
            raise ValueError("Invalid observed energy")
        if o["kind"] == "ENERGY_CONFIRMED" and (energy is None or energy <= 0):
            raise ValueError("No metered energy supporting success")

    @staticmethod
    def revise(evidence, weight, pattern, row):
        if pattern in evidence["patterns"]:
            return
        # A later observation may qualify an earlier failure; its physical age,
        # distinct vehicle and identity remain those of the original report.
        evidence["weight"] = weight
        evidence["patterns"].append(pattern)
        evidence["refs"].append(str(row["sequence"]))
        evidence["revision"] += 1
        evidence["available"] = row["availableAtMs"]

    def add(self, state, row, last_time):
        self.validate(row, last_time)
        o = row["observation"]
        kind, park, port = o["kind"], o["parkId"], o.get("portId")
        if kind == "REPORT":
            state["reports"][self.asset_key(park, "CONNECTOR", port)] = o["result"]
            return
        aid = o.get("attemptId")
        vid = o["visitId"]
        vehicle = o["vehicleId"]
        evidence = state["evidence"]
        visits = state["visits"]
        if kind == "VISIT_COMPLETED" and vid not in visits:
            return
        visit = visits.setdefault(vid, {"park": park, "vehicle": vehicle, "attempts": {}, "success": [],
                                        "last": row["availableAtMs"]})
        if (visit["park"], visit["vehicle"]) != (park, vehicle):
            raise ValueError("Correlated observations disagree on visit identity")
        visit["last"] = row["availableAtMs"]
        attempts = visit["attempts"]
        if aid is not None:
            if aid in attempts and attempts[aid] != port:
                raise ValueError("Connector attempt changed identity")
            attempts[aid] = port
            if len(attempts) > 4:
                raise ValueError("Visit exceeds the contracted attempt bound")

        def persist(success, weight, patterns):
            old = evidence.get(aid)
            if old and (old["visit"] != vid or old["vehicle"] != vehicle or old["port"] != port):
                raise ValueError("Conflicting attempt evidence")
            # A metered start followed by interruption is one revised episode.
            evidence[aid] = dict(visit=vid, vehicle=vehicle, vehicleClass=o["vehicleClass"],
                                 profile=o.get("vehicleProfile"), park=park, port=port,
                                 time=old["time"] if old else o["observedAtMs"], available=row["availableAtMs"],
                                 weight=weight, success=success, patterns=patterns,
                                 payment=o.get("paymentRoute"), result=o.get("result"),
                                 revision=old["revision"] + 1 if old else 1,
                                 refs=[*(old["refs"] if old else []), str(row["sequence"])])

        def previous_failures():
            return [evidence[k] for k in attempts if k != aid and k in evidence and not evidence[k]["success"]]

        if kind == "FAILED":
            code = o["result"]
            pattern = {"VEHICLE_DIAGNOSTIC": "VEHICLE_SPECIFIC_PATTERN", "PAYMENT_DENIED": "PAYMENT_ROUTE_SPECIFIC_PATTERN",
                       "NEGOTIATION_INCOMPATIBLE": "COMPATIBILITY_PATTERN", "OPERATOR_CLOSED": "OPERATOR_ONLY"}.get(code, "P2")
            persist(False, INFRA_FAILURES.get(code, 0), [pattern])
        elif kind == "APPROACHED" and self.sequences and o.get("previousPortId") is not None:
            previous = [e for e in previous_failures() if e["port"] == o["previousPortId"] and e["weight"] > 0]
            if previous:
                e = previous[-1]
                same = o["previousPortId"] == port
                self.revise(e, e["weight"] * (1.05 if same else 1.15), "P3" if same else "P4", row)
            else:
                persist(False, 0, ["P10"])
        elif kind == "ENERGY_CONFIRMED":
            visit["success"].append(port)
            persist(True, 1, [])
            if self.sequences:
                for e in previous_failures():
                    if e["port"] != port and e["weight"] > 0:
                        self.revise(e, INFRA_FAILURES[e["result"]] * 1.7, "P5", row)
        elif kind == "VISIT_COMPLETED":
            if self.sequences and o.get("result") in {"FAILED_VISIT", "STRANDED"} and not visit["success"]:
                negative = [evidence[k] for k in attempts if k in evidence and evidence[k]["weight"] > 0]
                if len({e["port"] for e in negative}) >= 2:
                    for e in negative:
                        self.revise(e, e["weight"] * .65, "P6", row)
            if self.sequences and aid and aid not in evidence and o.get("result") in {"LEFT_WITHOUT_ATTEMPT", "MOVED_ON"}:
                persist(False, .08, ["P1"])
            visits.pop(vid, None)

    def prune(self, state, at):
        cutoff = at - self.settings["evidenceTtlSeconds"] * 1000
        state["evidence"] = {k: v for k, v in state["evidence"].items() if v["time"] >= cutoff}
        state["visits"] = {k: v for k, v in state["visits"].items() if v["last"] >= cutoff}
        if len(state["visits"]) > 11000 or len(state["evidence"]) > 44000:
            raise ValueError("Reliability state exceeds the qualified bounds")

    def frame(self, state, at, watermark):
        self.prune(state, at)
        by_port = defaultdict(list)
        for e in state["evidence"].values():
            by_port[e["park"], e["port"]].append(e)
        figures, exceptions, connectors = [], [], {}
        for asset in self.assets:
            rows = [e for port in asset.ports for e in by_port[asset.park, port]]
            key = self.asset_key(asset.park, asset.level, asset.id)
            prior = state["lifecycle"].get(key, {})
            approved = [e for e in rows if e["success"] or e["result"] in INFRA_FAILURES]
            if asset.level == "CONNECTOR":
                figures.append(self.connector(asset, rows, approved, prior, at, watermark))
                connectors[asset.park, asset.id] = figures[-1]
            else:
                children = [connectors[asset.park, id_] for id_ in asset.ports]
                figures.append(self.aggregate(asset, rows, children, prior, at, watermark))
            figure = figures[-1]
            reports = [state["reports"].get(self.asset_key(asset.park, "CONNECTOR", p), "AVAILABLE") for p in asset.ports]
            figure["reportedState"] = reports[0] if len(set(reports)) == 1 else "PARTIALLY_REPORTED_UNAVAILABLE"
            exception, next_state = self.transition(asset, figure, prior, at)
            if next_state:
                state["lifecycle"][key] = next_state
            if exception:
                exceptions.append(exception)
        return dict(version=f"{VERSION}/{self.mode}/S{int(self.sequences)}", timeMs=at, watermark=watermark,
                    modelRevision=watermark, entities=figures, exceptions=exceptions)

    def connector(self, asset, rows, qualified, prior, now, wm):
        # Use the latest qualified result per vehicle and connector. Repeated
        # trips/retries by one vehicle cannot meet the independent-vehicle gate.
        latest = {e["vehicle"]: e for e in sorted(qualified, key=lambda e: (e["time"], e["available"], e["refs"][-1]))}
        evidence = list(latest.values())
        positive = [e for e in evidence if e["success"]]
        negative = [e for e in evidence if not e["success"]]
        threshold = self.settings["failureWindowSeconds"] * 1000
        current_failures = [e for e in negative if e["time"] >= now - threshold]
        post = max((e["time"] for e in negative), default=None)
        last_bad = max((x for x in (post, prior.get("lastBad")) if x is not None), default=None)
        recovered = [e for e in positive if last_bad is None or e["time"] > last_bad]
        decay = lambda e: e["weight"] * 2 ** (-(now - e["time"]) / (self.settings["halfLifeSeconds"] * 1000))
        p, n = sum(map(decay, positive)), sum(map(decay, negative))
        # A movement-only visit can nudge the score, while confirmed,
        # independent failures still determine whether an alert can open.
        n += sum(map(decay, (e for e in rows if "P1" in e["patterns"])))
        a, b = 2 + p, 1 + n
        score = a / (a + b)
        inferred = "UNKNOWN"
        if self.mode == "RULE":
            neg = len(current_failures)
            localized = len([e for e in current_failures if "P5" in e["patterns"]])
            if neg >= self.settings["ruleDistinctVehicles"] or self.sequences and localized >= 2:
                inferred = "LIKELY_UNUSABLE" if neg >= self.settings["ruleDistinctVehicles"] + 1 else "SUSPECTED_FAILURE"
            score = (len(positive) + 2) / (len(positive) + neg + 3)
        elif len(current_failures) >= 2 and n >= 1.3 and score < .64:
            inferred = "LIKELY_UNUSABLE" if len(current_failures) >= 3 and score < .48 else "SUSPECTED_FAILURE"
        if prior.get("open"):
            if len(recovered) >= self.settings["recoveryDistinctVehicles"]:
                inferred = "HEALTHY"
            elif recovered:
                inferred = "RECOVERY_PENDING"
            elif inferred == "UNKNOWN" and current_failures and prior.get("state") in POSITIVE_STATES:
                inferred = prior["state"]
        elif inferred == "UNKNOWN" and len(recovered) >= 2:
            inferred = "HEALTHY"
        patterns = {kind for e in rows for kind in e["patterns"]}
        if len({e["vehicle"] for e in current_failures if "P5" in e["patterns"]}) >= 2:
            patterns.add("P7")
        if recovered and prior.get("open"):
            patterns.add("P9")
        category = ("CONNECTOR_SPECIFIC_SUSPICION" if inferred in POSITIVE_STATES or inferred == "RECOVERY_PENDING" else
                    "PAYMENT_ROUTE_SPECIFIC_PATTERN" if "PAYMENT_ROUTE_SPECIFIC_PATTERN" in patterns else
                    "VEHICLE_SPECIFIC_PATTERN" if "VEHICLE_SPECIFIC_PATTERN" in patterns else "INSUFFICIENT_EVIDENCE")
        return self.describe(asset, rows, evidence, now, wm, inferred, score, p+n,
                             math.sqrt(a*b / ((a+b)**2 * (a+b+1))), category, patterns,
                             [asset.id] if inferred in POSITIVE_STATES else [])

    def aggregate(self, asset, rows, children, prior, now, wm):
        suspect = [c["entityId"] for c in children if c["inferredState"] in POSITIVE_STATES]
        bad = [e for e in rows if e["port"] in suspect and not e["success"] and e["weight"] > 0 and
               e["time"] >= now - self.settings["failureWindowSeconds"] * 1000]
        # Aggregate only actually corroborated siblings. A shared component needs
        # evidence from different units; a single failed unit stays localized.
        diverse = len({e["vehicle"] for e in bad}) >= 2 and len({e["port"] for e in bad}) >= 2
        if asset.level == "COMPONENT":
            diverse &= len({self.ports[asset.park, p]["unitId"] for p in suspect}) >= 2
        if asset.level == "PARK":
            diverse &= len(suspect) == len(children)
        affected = list(suspect) if diverse else []
        formerly_affected = [c for c in children if c["entityId"] in prior.get("affected", [])]
        healthy = formerly_affected and all(c["inferredState"] == "HEALTHY" for c in formerly_affected)
        result = "SUSPECTED_FAILURE" if diverse else (
            "HEALTHY" if healthy or all(c["inferredState"] == "HEALTHY" for c in children) else
            "RECOVERY_PENDING" if formerly_affected and any(c["inferredState"] in {"RECOVERY_PENDING", "HEALTHY"} for c in formerly_affected)
            else "UNKNOWN")
        categories = {"UNIT": "CHARGING_UNIT_SUSPICION", "COMPONENT": "SHARED_INFRASTRUCTURE_SUSPICION",
                      "PARK": "PARK_WIDE_SUSPICION"}
        # The worst child remains informative even when the scope is uncertain.
        # No probability multiplication across shared assets is performed.
        return self.describe(asset, rows, [e for e in rows if e["weight"] > 0], now, wm, result,
                             min(c["reliabilityScore"] for c in children), sum(c["evidenceStrength"] for c in children),
                             max(c["uncertainty"] for c in children), categories[asset.level] if diverse else "INSUFFICIENT_EVIDENCE",
                             {"P8"} if diverse else {"P9"} if healthy else set(), affected)

    @staticmethod
    def describe(asset, rows, qualified, now, wm, inferred, score, strength, uncertainty, category, patterns, affected):
        return dict(parkId=asset.park, entityId=asset.id, level=asset.level, inferredState=inferred,
                    reliabilityScore=round(score, 8), evidenceStrength=round(strength, 8), uncertainty=round(uncertainty, 8),
                    localizationCategory=category, successfulObservations=sum(e["success"] for e in qualified),
                    failedObservations=sum(not e["success"] for e in qualified),
                    distinctVehicleCount=len({e["vehicle"] for e in qualified}),
                    behavioralSequenceObservations=sum(bool(set(e["patterns"]) & {"P3", "P4", "P5", "P6"}) for e in rows),
                    lastSuccessfulCharge=max((e["time"] for e in qualified if e["success"]), default=None),
                    lastQualifiedFailure=max((e["time"] for e in qualified if not e["success"]), default=None),
                    lastEvidenceAvailableAt=max((e["available"] for e in rows), default=None), modelRevision=wm, evidenceCutoff=now,
                    patterns=sorted(patterns), relevantVehicleClasses=sorted({e["vehicleClass"] for e in rows}),
                    vehicleProfiles=sorted({e["profile"] for e in rows if e["profile"]}),
                    sourceReferences=[str(r) for r in sorted({int(ref) for e in rows for ref in e["refs"]}, reverse=True)[:12]],
                    affectedPorts=affected)

    def transition(self, asset, figure, prior, time):
        inferred, was_open = figure["inferredState"], prior.get("open", False)
        event = None
        first = prior.get("first")
        if inferred in POSITIVE_STATES and not was_open:
            event = "InfrastructureExceptionDetected"
            first = time
        elif was_open and inferred == "HEALTHY":
            event = "InfrastructureExceptionRecovered"
        elif was_open and inferred == "UNKNOWN" and prior["state"] != "UNKNOWN":
            event = "InfrastructureExceptionStale"
        elif was_open and (inferred != prior["state"] or prior["affected"] != figure["affectedPorts"] and figure["affectedPorts"]):
            event = "InfrastructureExceptionUpdated"
        if not was_open and event is None:
            return None, {}
        bad = max((t for t in (prior.get("lastBad"), figure["lastQualifiedFailure"]) if t is not None), default=None)
        last_observed = max(figure["lastEvidenceAvailableAt"] or 0, prior.get("lastObserved", 0), first)
        lifecycle = dict(open=event != "InfrastructureExceptionRecovered", first=first, state=inferred, lastBad=bad, lastObserved=last_observed,
                         affected=figure["affectedPorts"] or prior.get("affected", []))
        if not event:
            return None, lifecycle
        eid = self.asset_key(asset.park, asset.level, asset.id) + f"/{first}"
        port = self.ports.get((asset.park, asset.id)) if asset.level == "CONNECTOR" else None
        result = dict(version="CFIL08-INFRASTRUCTURE-EXCEPTION-V1", eventType=event, exceptionId=eid, parkId=asset.park,
                      entityId=asset.id, chargingUnitId=port["unitId"] if port else asset.id if asset.level == "UNIT" else None,
                      connectorId=asset.id if port else None, suspectedFailureScope=asset.level,
                      reportedState=figure["reportedState"], inferredState=inferred,
                      behavioralEvidenceSummary=figure["patterns"], distinctVehicleCount=figure["distinctVehicleCount"],
                      relevantVehicleProfiles=figure["vehicleProfiles"], firstDetectedAt=first,
                      lastObservedAt=last_observed,
                      evidenceRevision=figure["modelRevision"], reliabilityModelVersion=f"{VERSION}/{self.mode}",
                      sourceReferences=figure["sourceReferences"])
        return result, lifecycle
