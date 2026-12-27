"""SafarBus - offline passenger-comfort replay (prototype).

Reads safarbus_telemetry.csv recorded by the plugin and replays a simple
passenger-satisfaction model, so thresholds can be tuned without the game.
All thresholds below are initial design guesses, meant to be tuned.
"""
import csv
import sys

# ---- tunable constants (m/s^2 and points) ----
SMOOTH_N = 5        # moving average window in samples (0.1 s each)
ACCEL_OK = 1.8      # forward acceleration above this annoys passengers
BRAKE_OK = 2.0      # braking above this annoys passengers
LAT_OK = 2.0        # sideways acceleration above this annoys passengers
PEN_RATE = 4.0      # points lost per second per (m/s^2 over the limit)
RECOVER = 1.5       # points regained per second while driving smoothly
MIN_SPEED = 1.0     # m/s, ignore standing still

path = sys.argv[1]
rows = []
with open(path, newline="") as f:
    for r in csv.DictReader(f):
        rows.append({k: float(v) for k, v in r.items()})
if len(rows) < SMOOTH_N + 2:
    print("Not enough data")
    sys.exit()

def smooth(vals, n):
    out = []
    for i in range(len(vals)):
        lo = max(0, i - n + 1)
        w = vals[lo:i + 1]
        out.append(sum(w) / len(w))
    return out

# vehicle space: forward is negative z, so forward acceleration = -lin_z
along = smooth([-r["lin_z"] for r in rows], SMOOTH_N)
lat = smooth([abs(r["lin_x"]) for r in rows], SMOOTH_N)

score = 100.0
t0 = rows[0]["t_ms"]
events = []
open_ev = {}
timeline = {}

for i in range(1, len(rows)):
    dt = (rows[i]["t_ms"] - rows[i - 1]["t_ms"]) / 1000.0
    if dt <= 0 or dt > 1.0:
        continue
    t = (rows[i]["t_ms"] - t0) / 1000.0
    moving = abs(rows[i]["speed_mps"]) > MIN_SPEED
    pen = 0.0
    kinds = {
        "HARD BRAKE": (-along[i]) - BRAKE_OK,
        "HARD ACCEL": along[i] - ACCEL_OK,
        "SHARP TURN": lat[i] - LAT_OK,
    }
    if moving:
        for name, over in kinds.items():
            if over > 0:
                pen += over * PEN_RATE * dt
                if name not in open_ev:
                    open_ev[name] = [t, over]
                else:
                    open_ev[name][1] = max(open_ev[name][1], over)
            elif name in open_ev:
                events.append((open_ev[name][0], name, open_ev[name][1]))
                del open_ev[name]
        if pen > 0:
            score -= pen
        else:
            score += RECOVER * dt
        score = max(0.0, min(100.0, score))
    b = int(t // 5)
    g = timeline.setdefault(b, {"sp": [], "a": [], "l": [], "s": 0.0})
    g["sp"].append(rows[i]["speed_mps"] * 3.6)
    g["a"].append(along[i])
    g["l"].append(lat[i])
    g["s"] = score

for name, (st, over) in open_ev.items():
    events.append((st, name, over))

print("t_s | speed_kmh | accel(+)/brake(-) min..max | lateral max | satisfaction")
for b in sorted(timeline):
    g = timeline[b]
    sp = sum(g["sp"]) / len(g["sp"])
    print(f"{b*5:3d} | {sp:8.1f}  | {min(g['a']):6.2f}..{max(g['a']):6.2f}            | {max(g['l']):6.2f}      | {g['s']:5.1f}")

print()
print("Events (time_s, type, how far over the limit in m/s^2):")
for st, name, over in sorted(events):
    print(f"{st:6.1f}  {name:11s}  +{over:.2f}")
print()
print(f"Final satisfaction: {score:.1f} / 100")
