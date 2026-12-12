"""CFIL-08 extension of the *observation* adapter, not the frozen wait model."""
import hashlib
from pathlib import Path

from cfil_stream import contracts, ingestion
from cfil_stream.contracts import require
from cfil_stream.projection import Projector


class ConnectorVisitProjection(Projector):
    def apply(self, event):
        p, kind, v = event["payload"], event["eventType"], event["entityId"]
        if kind == "ChargingBayTransferred":
            require(p["bayId"] in self.profile(v)["compatibleBays"][p["parkId"]], "Incompatible transfer reservation")
            require(self.db.execute("DELETE FROM occupants WHERE park=? AND bay=? AND vehicle=?",
                                    (p["parkId"], p["previousBayId"], v)).rowcount == 1, "Transfer source occupancy mismatch")
            self.db.execute("INSERT INTO occupants VALUES(?,?,?)", (p["parkId"], p["bayId"], v))
        elif kind == "ChargingInterrupted":
            require(self.db.execute("DELETE FROM sessions WHERE id=? AND park=?", (p["id"], p["parkId"])).rowcount == 1,
                    "Interruption without an active session")
        elif kind == "ChargingStarted" and p.get("additionalSession"):
            # The original park decision contributed its actual wait only on
            # the first session. A recovery session records power/history but
            # cannot relabel that immutable queue-time training example.
            a = self.db.execute("SELECT * FROM attempts WHERE id=?", (p["chargingAttemptId"],)).fetchone()
            require(a is not None and a["vehicle"] == v and a["park"] == p["parkId"] and a["outcome"] == "observed",
                    "Recovery session without an earlier observed start")
            require(self.db.execute("SELECT 1 FROM occupants WHERE park=? AND bay=? AND vehicle=?",
                                    (p["parkId"], p["bayId"], v)).fetchone() is not None, "Recovery charge without reservation")
            self.db.execute("INSERT INTO sessions VALUES(?,?,?)", (p["id"], p["parkId"], event["simulationTimeMs"]))
        else:
            super().apply(event)


def install_for_provider_process():
    # Each forecast-provider process serves exactly one experiment. Extend its
    # ingestion boundary before opening SQLite, retaining the archived
    # pre-arrival code, weight authentication and features unchanged.
    contracts.EVENT_TYPES.update({
        "InfrastructureOperatorReport", "ChargingVisitStarted", "ChargingConnectorApproached",
        "ConnectorAttemptStarted", "TrailerUncoupled", "TrailerRecoupled", "ChargingInterrupted",
        "ConnectorEnergyConfirmed", "ConnectorAttemptFailed", "ChargingConnectorTransferStarted",
        "ChargingBayTransferred", "ChargingVisitCompleted",
    })
    ingestion.Projector = ConnectorVisitProjection
    return hashlib.sha256(Path(__file__).read_bytes()).hexdigest()


def bind_projection(runtime, identity):
    store = runtime.consumer.store
    with store.db:
        existing = store.get("connectorVisitProjectionHash")
        require(existing == identity or existing is None and store.get("checkpoint")["sequence"] == 0,
                "Changed connector visit projection")
        store.put("connectorVisitProjectionHash", identity)
