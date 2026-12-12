# ChargeFlow Intelligence Lab

ChargeFlow Intelligence Lab is a hands-on project for exploring online machine learning in electric-fleet operations. It forecasts charging queues before trucks arrive and learns from measured waiting times as those outcomes become available. Its traffic and charging digital twin uses Eclipse SUMO and TraCI to simulate motorway traffic, charging queues, and constrained truck movements. The explorer replays the observations, decisions, and outcomes recorded along the way.

![Digital Twin map showing traffic, charging parks, and a selected electric truck](docs/screenshots/01-digital-twin.png)

## The recovery decision in CFIL-08R.1

When a charger fails and the only usable bay is occupied, should an electric truck wait or drive on? The answer depends on how soon the bay may clear, whether the truck still has its trailer attached, and whether it can safely reach another park. The explorer shows the occupancy, trailer position, and estimated remaining costs known when the truck made its choice.

![Digital Twin screenshot of the B1 recovery decision, showing bay occupancy and the estimated cost of waiting or driving on](docs/screenshots/cfil08r1-b1-recovery.png)

The recorded B1 research case compares two runs of the same synthetic scenario. An earlier car failed at PORT-01, moved to PORT-02, and was still charging in the truck-compatible bay.

- **R3** tried PORT-01 and then waited 48 seconds for PORT-02. The trailer stayed on the shared drop area during the local transfer.
- **R3-BAY** used the earlier vehicle's observations before starting preparation. It evaluated the longer remaining occupancy at that point and continued to the next park with its trailer attached.

| Measured B1 outcome | R3-BAY compared with R3 |
| --- | ---: |
| First confirmed charging energy | 2 min 20 sec earlier |
| Destination arrival | 7 min 52 sec earlier |
| Charging bill | €8.69 higher |
| Evaluated total journey cost | €3.83 lower |

Both trucks reached the destination after the scheduled delivery time. The differences above come from this paired case. CFIL-08R.1 verified the recovery behavior in six targeted synthetic scenarios across 12 SUMO/TraCI runs.

### B1 infographic

![CFIL-08R.1 infographic comparing the observed decisions to wait or continue in the B1 scenario](docs/screenshots/cfil-08r1-wait-or-drive-on-en.png)

## Learning and research scope

- **Online ML.** The multi-day view tracks forecast errors, model revisions, and alternative model performance in shadow mode.
- **CFIL-08** introduced local infrastructure reliability estimates based on prior charging observations. **CFIL-08R** used this evidence to test proactive bay selection and event-driven replanning subject to an exit commitment limit.
- The separate preregistered CFIL-08R evaluation covered 36 runs across 12 new seeds. Both proactive interventions fell short of the registered benefit threshold. Fleet-wide benefits remain unproven.

![Multi-day learning view showing recorded forecast errors and model revisions by day](docs/screenshots/03-multiday-learning.png)

The screenshots show recorded research runs. The two examples below generate fresh synthetic runs for local replay.

## Run the demo on Windows

Install Python 3.12 and the [.NET 10 SDK version specified in `global.json`](global.json). From the repository root, run these commands in PowerShell. The pinned adapter requirements install SUMO and TraCI.

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r adapters/sumo-bridge/requirements.txt
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet src/CFIL.Runner/bin/Release/net10.0/CFIL.Runner.dll run scenarios/smoke-v1.json --output runs/demo-smoke --planning scenarios/demo-replay-p0.json --python .venv/Scripts/python.exe
dotnet run --project src/CFIL.Web -c Release --no-build --no-launch-profile -- --urls http://127.0.0.1:5186
```

Open the [local explorer](http://127.0.0.1:5186). In **Runs**, find **Demo · SUMO smoke scenario** and select **Open**. Move the timeline to inspect the recorded traffic and charging activity.

### Generate a local recovery run

The [synthetic B1 scenario](scenarios/demo-recovery-b1.json) uses baseline routing and cost accounting to demonstrate reactive recovery from the failed connector. With the explorer running, use a second PowerShell window at the repository root.

```powershell
dotnet src/CFIL.Runner/bin/Release/net10.0/CFIL.Runner.dll run scenarios/demo-recovery-b1.json --output runs/demo-recovery --planning scenarios/demo-replay-p0.json --economics scenarios/demo-recovery-accounting.json --python .venv/Scripts/python.exe
```

In **Runs**, refresh the catalog and open **Demo · B1 local charging recovery**. Go to **Infrastructure Intelligence** and seek to `00:44:13` for `TRUCK-0001` at `PARK-01`. The truck waits with its trailer parked until the occupied bay clears.

Each run needs a fresh output directory. To repeat a run, select a new directory and update its path in the [run catalog](observation/catalog.json).

## CFIL-07 closeout

The first full-size CFIL-07 run reached all 120 simulated hours, as recorded in the 18 November 2026 closeout. A memory error during finalization left the economic report and final validation incomplete. The full comparison matrix and formal CFIL-07 acceptance remain open. Traffic demand and tariffs are synthetic.
