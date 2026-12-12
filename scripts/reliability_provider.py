"""Private lockstep reliability protocol; never opens the scenario or run archive."""
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "learning" / "src"))
from cfil_reliability.runtime import main

if __name__ == "__main__":
    raise SystemExit(main())
